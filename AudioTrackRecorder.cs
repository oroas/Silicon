using System.Diagnostics;
using NAudio.Wave;

namespace Silicon;

/// <summary>
/// Records ONE audio source (microphone or system loopback) to its own WAV file.
///
/// Pause support: while paused nothing is written and the "active" stopwatch is stopped.
/// Sync support: WASAPI loopback delivers NO data while the system is silent, so before every
/// write we pad with digital silence until the file length matches the active recording time.
/// This keeps the audio files exactly as long as the video.
/// </summary>
public sealed class AudioTrackRecorder : IDisposable
{
    readonly IWaveIn _capture;
    readonly WaveFileWriter _writer;
    readonly object _gate = new();
    readonly Stopwatch _active = new();
    readonly byte[] _silence = new byte[16384];

    long _written;
    bool _paused = true;
    bool _closed;
    float _peak;

    public string FilePath { get; }
    public float PeakLevel => _peak;

    public AudioTrackRecorder(IWaveIn capture, string filePath)
    {
        _capture = capture;
        FilePath = filePath;
        _writer = new WaveFileWriter(filePath, capture.WaveFormat);
        _capture.DataAvailable += OnData;
    }

    WaveFormat Format => _capture.WaveFormat;

    long ExpectedBytes()
    {
        long bytes = (long)(_active.Elapsed.TotalSeconds * Format.AverageBytesPerSecond);
        return bytes - bytes % Format.BlockAlign;
    }

    public void Start()
    {
        lock (_gate) { _paused = false; _active.Start(); }
        _capture.StartRecording();
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_paused || _closed) return;
            PadToNowLocked();
            _paused = true;
            _active.Stop();
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (!_paused || _closed) return;
            _paused = false;
            _active.Start();
        }
    }

    void OnData(object? sender, WaveInEventArgs e)
    {
        lock (_gate)
        {
            if (_paused || _closed) return;

            // Fill gaps (silent loopback, scheduling hiccups) when larger than 100 ms.
            long gap = ExpectedBytes() - (_written + e.BytesRecorded);
            if (gap > Format.AverageBytesPerSecond / 10) WriteSilenceLocked(gap);

            _writer.Write(e.Buffer, 0, e.BytesRecorded);
            _written += e.BytesRecorded;
            _peak = ComputePeak(e.Buffer, e.BytesRecorded, Format);
        }
    }

    static float ComputePeak(byte[] buf, int count, WaveFormat fmt)
    {
        float max = 0f;
        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
        {
            for (int i = 0; i + 3 < count; i += 4)
            {
                float s = Math.Abs(BitConverter.ToSingle(buf, i));
                if (s > max) max = s;
            }
        }
        else if (fmt.BitsPerSample == 16)
        {
            for (int i = 0; i + 1 < count; i += 2)
            {
                float s = Math.Abs(BitConverter.ToInt16(buf, i) / 32768f);
                if (s > max) max = s;
            }
        }
        return Math.Clamp(max, 0f, 1f);
    }

    void PadToNowLocked()
    {
        long gap = ExpectedBytes() - _written;
        if (gap > Format.BlockAlign) WriteSilenceLocked(gap);
    }

    void WriteSilenceLocked(long bytes)
    {
        int align = Format.BlockAlign;
        while (bytes > 0)
        {
            int n = (int)Math.Min(bytes, _silence.Length);
            n -= n % align;
            if (n <= 0) break;
            _writer.Write(_silence, 0, n);
            _written += n;
            bytes -= n;
        }
    }

    public async Task StopAsync()
    {
        lock (_gate)
        {
            if (_closed) return;
            if (!_paused) { PadToNowLocked(); _paused = true; _active.Stop(); }
        }

        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _capture.RecordingStopped += (_, _) => stopped.TrySetResult();
        try
        {
            _capture.StopRecording();
            await Task.WhenAny(stopped.Task, Task.Delay(3000));
        }
        catch { /* device removed etc. - still finalize the file */ }

        lock (_gate)
        {
            _closed = true;
            _writer.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_closed) { _closed = true; _writer.Dispose(); }
        }
        _capture.Dispose();
    }
}
