using System.Diagnostics;
using System.Text;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Silicon;

public enum RecordingState { Idle, Recording, Paused, Stopping }

public sealed class RecordingOptions
{
    public int Fps { get; set; } = 30;
    public bool RecordMic { get; set; } = true;
    public bool RecordSystemAudio { get; set; } = true;
    public string? MicDeviceId { get; set; }
    public string OutputRoot { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Silicon");
    public EncoderProfile Encoder { get; set; } = Encoders.Software;
}

/// <summary>
/// Captures the screen with FFmpeg (GDI grab + hardware H.264 when available) and records the
/// microphone and system audio into separate WAV files through WASAPI.
/// Pausing stops the current video segment; resuming starts a new one. On stop the segments are
/// joined losslessly (stream copy) so there is no re-encoding cost.
/// </summary>
public sealed class RecordingSession
{
    // Time FFmpeg needs to produce its first frame; audio resumes after this delay to stay in sync.
    const int VideoStartupLatencyMs = 300;

    readonly RecordingOptions _o;
    readonly Stopwatch _active = new();
    readonly List<string> _segments = new();
    readonly VideoSegmentRecorder _video = new();

    AudioTrackRecorder? _mic;
    AudioTrackRecorder? _sys;

    public string Folder { get; }
    public RecordingState State { get; private set; } = RecordingState.Idle;
    public TimeSpan Elapsed => _active.Elapsed;
    public float MicLevel => _mic?.PeakLevel ?? 0f;
    public float SystemLevel => _sys?.PeakLevel ?? 0f;

    public RecordingSession(RecordingOptions options)
    {
        _o = options;
        Folder = Path.Combine(_o.OutputRoot, $"Silicon_{DateTime.Now:yyyyMMdd_HHmmss}");
    }

    string NewSegmentPath()
    {
        var path = Path.Combine(Folder, $"segment_{_segments.Count:000}.mp4");
        _segments.Add(path);
        return path;
    }

    public async Task StartAsync()
    {
        Directory.CreateDirectory(Folder);
        try
        {
            using var enumerator = new MMDeviceEnumerator();

            if (_o.RecordMic)
            {
                var dev = _o.MicDeviceId is null
                    ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console)
                    : enumerator.GetDevice(_o.MicDeviceId);
                _mic = new AudioTrackRecorder(new WasapiCapture(dev), Path.Combine(Folder, "microphone.wav"));
            }

            if (_o.RecordSystemAudio)
                _sys = new AudioTrackRecorder(new WasapiLoopbackCapture(), Path.Combine(Folder, "system_audio.wav"));

            _video.Start(NewSegmentPath(), _o.Fps, _o.Encoder);
            await Task.Delay(VideoStartupLatencyMs);

            if (_video.HasExited)
                throw new InvalidOperationException(
                    "FFmpeg stopped immediately. Is ffmpeg.exe installed?\n\n" + _video.ErrorLog);

            _mic?.Start();
            _sys?.Start();
            _active.Start();
            State = RecordingState.Recording;
        }
        catch
        {
            await _video.StopAsync();
            _mic?.Dispose();
            _sys?.Dispose();
            State = RecordingState.Idle;
            throw;
        }
    }

    public async Task PauseAsync()
    {
        if (State != RecordingState.Recording) return;
        State = RecordingState.Paused;
        _mic?.Pause();
        _sys?.Pause();
        _active.Stop();
        await _video.StopAsync();          // closes the current segment
    }

    public async Task ResumeAsync()
    {
        if (State != RecordingState.Paused) return;
        _video.Start(NewSegmentPath(), _o.Fps, _o.Encoder);   // new segment
        await Task.Delay(VideoStartupLatencyMs);
        _mic?.Resume();
        _sys?.Resume();
        _active.Start();
        State = RecordingState.Recording;
    }

    /// <summary>Stops everything and returns a ready-to-edit project with the three default tracks filled.</summary>
    public async Task<Project> StopAsync()
    {
        State = RecordingState.Stopping;
        _active.Stop();

        await Task.WhenAll(
            _video.StopAsync(),
            _mic?.StopAsync() ?? Task.CompletedTask,
            _sys?.StopAsync() ?? Task.CompletedTask);

        _mic?.Dispose();
        _sys?.Dispose();

        var screenPath = await JoinSegmentsAsync();
        var project = Project.CreateDefault(Path.GetFileName(Folder));

        double videoLen = await FFmpeg.ProbeDurationAsync(screenPath);
        var (w, h) = await FFmpeg.ProbeSizeAsync(screenPath);
        project.Width = w;
        project.Height = h;
        project.Fps = _o.Fps;

        project.Tracks[0].Clips.Add(new MediaClip
        {
            FilePath = screenPath, Type = ClipType.Video,
            Start = 0, Duration = videoLen, MediaDuration = videoLen, FullFrame = true
        });

        if (_mic != null) await AddAudioClipAsync(project.Tracks[1], _mic.FilePath);
        if (_sys != null) await AddAudioClipAsync(project.Tracks[2], _sys.FilePath);

        project.Save(Path.Combine(Folder, "project.silicon"));
        State = RecordingState.Idle;
        return project;
    }

    static async Task AddAudioClipAsync(Track track, string path)
    {
        double len = await FFmpeg.ProbeDurationAsync(path);
        if (len <= 0) return;
        track.Clips.Add(new MediaClip
        {
            FilePath = path, Type = ClipType.Audio,
            Start = 0, Duration = len, MediaDuration = len
        });
    }

    async Task<string> JoinSegmentsAsync()
    {
        var screen = Path.Combine(Folder, "screen.mp4");
        var valid = _segments.Where(s => File.Exists(s) && new FileInfo(s).Length > 2048).ToList();
        if (valid.Count == 0) throw new InvalidOperationException("No video was captured.");

        if (valid.Count == 1)
        {
            File.Move(valid[0], screen, true);
            return screen;
        }

        var list = Path.Combine(Folder, "segments.txt");
        File.WriteAllLines(list, valid.Select(s => $"file '{Path.GetFileName(s)}'"));

        var (code, log) = await FFmpeg.RunAsync(new[]
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "concat", "-safe", "0", "-i", list,
            "-c", "copy", "-movflags", "+faststart", screen
        });
        if (code != 0) throw new InvalidOperationException("Could not join segments:\n" + log);

        foreach (var s in valid) File.Delete(s);
        File.Delete(list);
        return screen;
    }
}

/// <summary>One FFmpeg process capturing the desktop into one MP4 segment (video only).</summary>
public sealed class VideoSegmentRecorder
{
    Process? _p;
    readonly StringBuilder _err = new();

    public bool HasExited => _p == null || _p.HasExited;
    public string ErrorLog { get { lock (_err) return _err.ToString(); } }

    public void Start(string outputPath, int fps, EncoderProfile encoder)
    {
        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "gdigrab", "-framerate", fps.ToString(), "-draw_mouse", "1", "-i", "desktop",
            // even dimensions are required by H.264 4:2:0; fps filter gives constant frame rate
            "-vf", $"scale=trunc(iw/2)*2:trunc(ih/2)*2,fps={fps}",
        };
        args.AddRange(encoder.RecordArgs);
        args.AddRange(new[] { "-g", (fps * 2).ToString(), "-an", outputPath });

        lock (_err) _err.Clear();
        _p = new Process { StartInfo = FFmpeg.CreateStartInfo(FFmpeg.FfmpegPath, args, redirectInput: true) };
        _p.OutputDataReceived += (_, _) => { };
        _p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (_err) _err.AppendLine(e.Data); };
        _p.Start();
        _p.BeginOutputReadLine();
        _p.BeginErrorReadLine();
    }

    public async Task StopAsync()
    {
        var p = _p;
        _p = null;
        if (p == null) return;

        try
        {
            if (!p.HasExited)
            {
                // "q" makes FFmpeg flush the encoder and write a valid MP4 trailer.
                p.StandardInput.Write("q");
                p.StandardInput.Flush();
                p.StandardInput.Close();
            }
        }
        catch { /* process already exited */ }

        using var cts = new CancellationTokenSource(10_000);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } }
        p.Dispose();
    }
}
