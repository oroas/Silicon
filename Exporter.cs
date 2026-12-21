using System.Globalization;

namespace Silicon;

/// <summary>
/// Renders the whole timeline in a single FFmpeg pass:
/// black canvas + every visual clip overlaid in track order + every audio clip delayed and mixed.
/// </summary>
public static class Exporter
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static string F(double d) => d.ToString("0.###", Inv);

    public static async Task ExportAsync(
        Project p, string output, EncoderProfile encoder,
        IProgress<double>? progress, CancellationToken ct)
    {
        double total = p.Duration;
        if (total < 0.1) throw new InvalidOperationException("The timeline is empty.");

        var args = new List<string> { "-y", "-hide_banner", "-nostats", "-progress", "pipe:1" };
        var filters = new List<string>();
        int input = 0;

        // Input 0: black canvas that defines the output size / frame rate / length
        args.AddRange(new[] { "-f", "lavfi", "-t", F(total), "-i", $"color=c=black:s={p.Width}x{p.Height}:r={p.Fps}" });
        input++;

        // ---------- Video / image / GIF tracks (bottom track first = drawn first) ----------
        string last = "[0:v]";
        int v = 0;
        foreach (var track in p.Tracks.Where(t => t.Kind == TrackKind.Video && !t.Muted))
        {
            foreach (var c in track.Clips.OrderBy(c => c.Start))
            {
                switch (c.Type)
                {
                    case ClipType.Image:
                        args.AddRange(new[] { "-loop", "1", "-framerate", p.Fps.ToString(), "-t", F(c.Duration), "-i", c.FilePath });
                        break;
                    case ClipType.Gif:
                        args.AddRange(new[] { "-stream_loop", "-1", "-t", F(c.Duration), "-i", c.FilePath });
                        break;
                    default:
                        args.AddRange(new[] { "-ss", F(c.SourceIn), "-t", F(c.Duration), "-i", c.FilePath });
                        break;
                }

                string prep = $"[{input}:v]setpts=PTS-STARTPTS,fps={p.Fps},";
                string overlay;

                if (c.FullFrame)
                {
                    prep += $"scale={p.Width}:{p.Height}:force_original_aspect_ratio=decrease," +
                            $"pad={p.Width}:{p.Height}:(ow-iw)/2:(oh-ih)/2:color=black,setsar=1,format=yuv420p";
                    overlay = "overlay=0:0";
                }
                else
                {
                    int w = Math.Max(16, (int)(p.Width * c.Scale) / 2 * 2);
                    prep += $"scale={w}:-2,setsar=1,format=rgba";
                    overlay = $"overlay=x='(W-w)*{F(c.PosX)}':y='(H-h)*{F(c.PosY)}':format=auto";
                }

                // Shift the clip to its place on the timeline
                prep += $",setpts=PTS+{F(c.Start)}/TB[v{v}]";
                filters.Add(prep);

                filters.Add($"{last}[v{v}]{overlay}:eof_action=pass:enable='between(t,{F(c.Start)},{F(c.End)})'[o{v}]");
                last = $"[o{v}]";
                v++;
                input++;
            }
        }
        filters.Add($"{last}format=yuv420p[vout]");

        // ---------- Audio tracks (microphone, screen audio, any extra) ----------
        var audioLabels = new List<string>();
        foreach (var track in p.Tracks.Where(t => t.Kind == TrackKind.Audio && !t.Muted))
        {
            foreach (var c in track.Clips.OrderBy(c => c.Start))
            {
                args.AddRange(new[] { "-ss", F(c.SourceIn), "-t", F(c.Duration), "-i", c.FilePath });
                int ms = (int)Math.Round(c.Start * 1000);
                int a = audioLabels.Count;
                filters.Add($"[{input}:a]asetpts=PTS-STARTPTS," +
                            "aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo," +
                            $"volume={F(c.Volume)},adelay={ms}|{ms}[a{a}]");
                audioLabels.Add($"[a{a}]");
                input++;
            }
        }
        if (audioLabels.Count > 0)
        {
            filters.Add(string.Concat(audioLabels) +
                        $"amix=inputs={audioLabels.Count}:normalize=0:duration=longest,alimiter=limit=0.97[aout]");
        }

        // ---------- Output ----------
        args.AddRange(new[] { "-filter_complex", string.Join(";", filters), "-map", "[vout]" });
        if (audioLabels.Count > 0)
            args.AddRange(new[] { "-map", "[aout]", "-c:a", "aac", "-b:a", "192k" });

        args.AddRange(encoder.ExportArgs);
        args.AddRange(new[] { "-r", p.Fps.ToString(), "-movflags", "+faststart", "-t", F(total), output });

        var (code, log) = await FFmpeg.RunAsync(args, line =>
        {
            // -progress prints "out_time_us=<microseconds>" regularly
            if (line.StartsWith("out_time_us=") &&
                long.TryParse(line.AsSpan(12), NumberStyles.Integer, Inv, out var us))
                progress?.Report(Math.Clamp(us / 1_000_000.0 / total, 0, 1));
        }, ct);

        if (code != 0) throw new InvalidOperationException("FFmpeg export failed:\n\n" + log);
        progress?.Report(1);
    }
}
