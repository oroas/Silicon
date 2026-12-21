using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Silicon;

/// <summary>Encoder settings: one set tuned for live recording (fast), one for export (quality).</summary>
public sealed record EncoderProfile(string Name, string[] RecordArgs, string[] ExportArgs);

public static class Encoders
{
    public static readonly EncoderProfile Software = new("x264 (CPU)",
        new[] { "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-crf", "23", "-pix_fmt", "yuv420p" },
        new[] { "-c:v", "libx264", "-preset", "medium", "-crf", "20", "-pix_fmt", "yuv420p" });

    static readonly EncoderProfile Nvenc = new("NVIDIA NVENC (GPU)",
        new[] { "-c:v", "h264_nvenc", "-preset", "p3", "-tune", "ll", "-rc", "vbr", "-cq", "23", "-b:v", "0", "-pix_fmt", "yuv420p" },
        new[] { "-c:v", "h264_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", "21", "-b:v", "0", "-pix_fmt", "yuv420p" });

    static readonly EncoderProfile Qsv = new("Intel Quick Sync (GPU)",
        new[] { "-c:v", "h264_qsv", "-preset", "veryfast", "-global_quality", "23", "-pix_fmt", "nv12" },
        new[] { "-c:v", "h264_qsv", "-preset", "medium", "-global_quality", "21", "-pix_fmt", "nv12" });

    static readonly EncoderProfile Amf = new("AMD AMF (GPU)",
        new[] { "-c:v", "h264_amf", "-quality", "speed", "-rc", "cqp", "-qp_i", "22", "-qp_p", "24", "-pix_fmt", "yuv420p" },
        new[] { "-c:v", "h264_amf", "-quality", "quality", "-rc", "cqp", "-qp_i", "20", "-qp_p", "22", "-pix_fmt", "yuv420p" });

    /// <summary>Tries each hardware encoder with a tiny test encode and falls back to x264 ultrafast.</summary>
    public static async Task<EncoderProfile> DetectAsync()
    {
        foreach (var e in new[] { Nvenc, Qsv, Amf })
            if (await TestAsync(e)) return e;
        return Software;
    }

    static async Task<bool> TestAsync(EncoderProfile e)
    {
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=c=black:s=640x360:r=30:d=0.3"
        };
        args.AddRange(e.RecordArgs);
        args.AddRange(new[] { "-f", "null", "-" });
        try
        {
            using var cts = new CancellationTokenSource(8000);
            var (code, _) = await FFmpeg.RunAsync(args, null, cts.Token);
            return code == 0;
        }
        catch { return false; }
    }
}

public static class FFmpeg
{
    public static string FfmpegPath => Find("ffmpeg.exe");
    public static string FfprobePath => Find("ffprobe.exe");

    // Prefer binaries sitting next to Silicon.exe, otherwise rely on PATH.
    static string Find(string exe)
    {
        var local = Path.Combine(AppContext.BaseDirectory, exe);
        return File.Exists(local) ? local : exe;
    }

    public static ProcessStartInfo CreateStartInfo(string exe, IEnumerable<string> args, bool redirectInput = false)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectInput
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    public static async Task<bool> IsAvailableAsync()
    {
        try
        {
            var (code, _) = await RunAsync(new[] { "-version" });
            if (code != 0) return false;
            var probe = await ProbeAsync("-version");
            return !string.IsNullOrEmpty(probe);
        }
        catch { return false; }
    }

    public static async Task<(int Code, string Log)> RunAsync(
        IEnumerable<string> args, Action<string>? onStdout = null, CancellationToken ct = default)
    {
        using var p = new Process { StartInfo = CreateStartInfo(FfmpegPath, args) };
        var log = new StringBuilder();

        p.OutputDataReceived += (_, e) => { if (e.Data != null) onStdout?.Invoke(e.Data); };
        p.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (log)
            {
                log.AppendLine(e.Data);
                if (log.Length > 8000) log.Remove(0, log.Length - 6000);
            }
        };

        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        using var reg = ct.Register(() =>
        {
            try { if (!p.HasExited) p.Kill(true); } catch { }
        });

        await p.WaitForExitAsync(CancellationToken.None);
        p.WaitForExit(); // flush async stdout/stderr
        ct.ThrowIfCancellationRequested();
        return (p.ExitCode, log.ToString());
    }

    static async Task<string> ProbeAsync(params string[] args)
    {
        using var p = new Process { StartInfo = CreateStartInfo(FfprobePath, args) };
        p.Start();
        var output = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        return output.Trim();
    }

    public static async Task<double> ProbeDurationAsync(string path)
    {
        try
        {
            var s = await ProbeAsync("-v", "error", "-show_entries", "format=duration",
                                     "-of", "default=noprint_wrappers=1:nokey=1", path);
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
        }
        catch { return 0; }
    }

    public static async Task<(int W, int H)> ProbeSizeAsync(string path)
    {
        try
        {
            var s = await ProbeAsync("-v", "error", "-select_streams", "v:0",
                                     "-show_entries", "stream=width,height", "-of", "csv=s=x:p=0", path);
            var parts = s.Split('x');
            if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
                return (w, h);
        }
        catch { }
        return (1920, 1080);
    }
}
