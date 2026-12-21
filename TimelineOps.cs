namespace Silicon;

/// <summary>Pure editing operations on the project model (no UI).</summary>
public static class TimelineOps
{
    const double MinLen = 0.05;
    const double Eps = 1e-6;

    /// <summary>Splits one clip in two at <paramref name="time"/>. Returns the new right-hand clip.</summary>
    public static MediaClip? SplitClip(Track track, MediaClip clip, double time)
    {
        if (time <= clip.Start + MinLen || time >= clip.End - MinLen) return null;

        var right = clip.Clone();
        right.Start = time;
        right.SourceIn = clip.SourceIn + (time - clip.Start);
        right.Duration = clip.End - time;

        clip.Duration = time - clip.Start;
        track.Clips.Insert(track.Clips.IndexOf(clip) + 1, right);
        return right;
    }

    public static void SplitTrackAt(Track track, double time)
    {
        var clip = track.Clips.FirstOrDefault(c => time > c.Start + MinLen && time < c.End - MinLen);
        if (clip != null) SplitClip(track, clip, time);
    }

    /// <summary>Splits every track at the playhead so tracks stay in sync.</summary>
    public static void SplitAll(Project p, double time)
    {
        foreach (var t in p.Tracks) SplitTrackAt(t, time);
    }

    /// <summary>
    /// Removes the range [from, to] from ALL tracks and closes the gap,
    /// so video, microphone and screen audio stay perfectly in sync.
    /// </summary>
    public static void RippleCut(Project p, double from, double to)
    {
        double len = to - from;
        if (len <= 0) return;

        foreach (var t in p.Tracks)
        {
            SplitTrackAt(t, from);
            SplitTrackAt(t, to);
            t.Clips.RemoveAll(c => c.Start >= from - Eps && c.End <= to + Eps);
            foreach (var c in t.Clips.Where(c => c.Start >= to - Eps))
                c.Start -= len;
        }
    }

    /// <summary>Opens an empty gap of <paramref name="len"/> seconds at <paramref name="at"/> on all tracks.</summary>
    public static void InsertGap(Project p, double at, double len)
    {
        foreach (var t in p.Tracks)
        {
            SplitTrackAt(t, at);
            foreach (var c in t.Clips.Where(c => c.Start >= at - Eps))
                c.Start += len;
        }
    }
}
