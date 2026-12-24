using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Silicon;

/// <summary>
/// Canvas-based multi-track timeline. Supports: click/drag playhead on the ruler, select, move
/// (also between tracks of the same kind), trim by dragging clip edges, snapping.
/// Track names/mute buttons are drawn into a separate header canvas so they stay visible while scrolling.
/// </summary>
public sealed class TimelineView : Canvas
{
    public const double RulerH = 28, TrackH = 58, Gap = 6;

    public Project? Project { get; set; }
    public double Zoom { get; set; } = 80;               // pixels per second
    public double ViewportWidth { get; set; } = 1000;
    public double Playhead { get; private set; }
    public MediaClip? SelectedClip { get; private set; }
    public Track? SelectedTrack { get; private set; }

    public event Action? SelectionChanged;
    public event Action<double>? PlayheadMoved;   // raised only when the USER moves the playhead
    public event Action? EditStarting;            // before the first change of an edit (for undo)
    public event Action? Edited;                  // after an edit finished

    readonly Canvas _headers;
    Rectangle? _playheadLine;
    Polygon? _playheadCap;

    enum Mode { None, Playhead, Move, TrimLeft, TrimRight }
    Mode _mode;
    double _downX, _downY, _origStart, _origIn, _origDur;
    bool _changed;

    public TimelineView(Canvas headers)
    {
        _headers = headers;
        Background = Brushes.Transparent;   // needed so empty areas receive mouse events
        Focusable = true;
        SnapsToDevicePixels = true;
    }

    static Brush Hex(string hex, double opacity = 1)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        var c = b.Color;
        var nb = new SolidColorBrush(Color.FromArgb((byte)(255 * opacity), c.R, c.G, c.B));
        nb.Freeze();
        return nb;
    }

    public void SetPlayhead(double t, bool notify = false)
    {
        Playhead = Math.Max(0, t);
        if (_playheadLine != null) SetLeft(_playheadLine, Playhead * Zoom - 1);
        if (_playheadCap != null) SetLeft(_playheadCap, Playhead * Zoom - 6);
        if (notify) PlayheadMoved?.Invoke(Playhead);
    }

    public void ClearSelection()
    {
        SelectedClip = null;
        SelectedTrack = null;
        SelectionChanged?.Invoke();
    }

    // ------------------------------------------------------------------ drawing

    void Place(UIElement e, double x, double y)
    {
        SetLeft(e, x);
        SetTop(e, y);
        Children.Add(e);
    }

    public void Rebuild()
    {
        Children.Clear();
        _headers.Children.Clear();
        if (Project == null) return;

        int n = Project.Tracks.Count;
        double total = Math.Max(Project.Duration + 20, ViewportWidth / Zoom);
        Width = total * Zoom;
        Height = RulerH + n * (TrackH + Gap) + 8;
        _headers.Height = Height;

        // ruler
        Place(new Rectangle { Width = Width, Height = RulerH, Fill = Hex("#14161D"), IsHitTestVisible = false }, 0, 0);
        double step = Zoom >= 120 ? 1 : Zoom >= 60 ? 2 : Zoom >= 30 ? 5 : 10;
        for (double t = 0; t <= total; t += step)
        {
            double x = t * Zoom;
            Place(new Rectangle { Width = 1, Height = 8, Fill = Hex("#3A4050"), IsHitTestVisible = false }, x, RulerH - 8);
            Place(new TextBlock
            {
                Text = TimeSpan.FromSeconds(t).ToString(@"m\:ss"),
                Foreground = Hex("#8E94A5"), FontSize = 11, IsHitTestVisible = false
            }, x + 4, 5);
        }

        // track rows + headers
        for (int i = 0; i < n; i++)
        {
            var track = Project.Tracks[i];
            double y = RulerH + i * (TrackH + Gap);

            Place(new Rectangle
            {
                Width = Width, Height = TrackH, RadiusX = 6, RadiusY = 6, IsHitTestVisible = false,
                Fill = Hex(track == SelectedTrack ? "#222633" : "#181B24")
            }, 0, y);

            var header = BuildHeader(track);
            SetTop(header, y);
            _headers.Children.Add(header);

            foreach (var clip in track.Clips) DrawClip(track, clip, y);
        }

        // playhead
        _playheadLine = new Rectangle { Width = 2, Height = Height, Fill = Hex("#EF4444"), IsHitTestVisible = false };
        Place(_playheadLine, Playhead * Zoom - 1, 0);
        _playheadCap = new Polygon
        {
            Points = new PointCollection { new(0, 0), new(12, 0), new(6, 9) },
            Fill = Hex("#EF4444"),
            IsHitTestVisible = false
        };
        Place(_playheadCap, Playhead * Zoom - 6, 0);
    }

    Border BuildHeader(Track track)
    {
        var name = new TextBlock
        {
            Text = track.Name, FontWeight = FontWeights.SemiBold, FontSize = 12,
            Foreground = Hex("#E8EAF0"), TextTrimming = TextTrimming.CharacterEllipsis
        };
        var kind = new TextBlock { Text = track.Kind == TrackKind.Video ? "visual" : "audio", FontSize = 10, Foreground = Hex("#8E94A5") };

        string label = track.Kind == TrackKind.Video ? (track.Muted ? "Show" : "Hide") : (track.Muted ? "Unmute" : "Mute");
        var mute = new Button { Content = label, FontSize = 10, Padding = new Thickness(7, 1, 7, 1), Margin = new Thickness(0, 3, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        mute.Click += (_, _) =>
        {
            EditStarting?.Invoke();
            track.Muted = !track.Muted;
            Rebuild();
            Edited?.Invoke();
        };

        var panel = new StackPanel { Margin = new Thickness(10, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(name);
        panel.Children.Add(kind);
        panel.Children.Add(mute);

        return new Border
        {
            Width = 124, Height = TrackH, CornerRadius = new CornerRadius(6),
            Background = Hex("#181B24"),
            BorderBrush = Hex(track.Color), BorderThickness = new Thickness(3, 0, 0, 0),
            Child = panel
        };
    }

    void DrawClip(Track track, MediaClip clip, double y)
    {
        bool selected = clip == SelectedClip;
        string icon = clip.Type switch { ClipType.Video => "▶", ClipType.Image => "▣", ClipType.Gif => "GIF", _ => "♪" };

        var box = new Border
        {
            Width = Math.Max(3, clip.Duration * Zoom),
            Height = TrackH - 6,
            CornerRadius = new CornerRadius(6),
            Background = Hex(track.Color, track.Muted ? 0.25 : 0.85),
            BorderBrush = selected ? Brushes.White : Hex(track.Color),
            BorderThickness = new Thickness(selected ? 2 : 1),
            ClipToBounds = true,
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = $"{icon}  {clip.DisplayName}",
                Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(8, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            }
        };
        Place(box, clip.Start * Zoom, y + 3);
    }

    // ------------------------------------------------------------------ interaction

    int RowAt(double y)
    {
        if (Project == null || y < RulerH) return -1;
        int i = (int)((y - RulerH) / (TrackH + Gap));
        return i >= 0 && i < Project.Tracks.Count ? i : -1;
    }

    MediaClip? ClipAt(Track track, double x) =>
        track.Clips.LastOrDefault(c => x >= c.Start * Zoom && x <= c.End * Zoom);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (Project == null) return;
        Focus();

        var p = e.GetPosition(this);
        if (p.Y < RulerH)
        {
            _mode = Mode.Playhead;
            CaptureMouse();
            SetPlayhead(p.X / Zoom, true);
            return;
        }

        int row = RowAt(p.Y);
        if (row < 0) return;

        var track = Project.Tracks[row];
        var clip = ClipAt(track, p.X);
        SelectedTrack = track;
        SelectedClip = clip;
        SelectionChanged?.Invoke();

        if (clip == null)
        {
            // click on empty space: scrub the playhead
            _mode = Mode.Playhead;
            CaptureMouse();
            Rebuild();
            SetPlayhead(p.X / Zoom, true);
            return;
        }

        double edge = Math.Min(8, clip.Duration * Zoom / 3);
        _mode = p.X - clip.Start * Zoom < edge ? Mode.TrimLeft
              : clip.End * Zoom - p.X < edge ? Mode.TrimRight
              : Mode.Move;

        _downX = p.X; _downY = p.Y;
        _origStart = clip.Start; _origIn = clip.SourceIn; _origDur = clip.Duration;
        _changed = false;
        CaptureMouse();
        Rebuild();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Project == null) return;
        var p = e.GetPosition(this);

        if (_mode == Mode.None)
        {
            int r = RowAt(p.Y);
            var c = r >= 0 ? ClipAt(Project.Tracks[r], p.X) : null;
            bool onEdge = c != null && (p.X - c.Start * Zoom < 8 || c.End * Zoom - p.X < 8);
            Cursor = onEdge ? Cursors.SizeWE : c != null ? Cursors.SizeAll : Cursors.Arrow;
            return;
        }

        if (_mode == Mode.Playhead)
        {
            SetPlayhead(Math.Max(0, p.X) / Zoom, true);
            return;
        }

        var clip = SelectedClip;
        var track = SelectedTrack;
        if (clip == null || track == null) return;

        if (!_changed)
        {
            if (Math.Abs(p.X - _downX) < 3 && Math.Abs(p.Y - _downY) < 3) return;
            _changed = true;
            EditStarting?.Invoke();
        }

        double dt = (p.X - _downX) / Zoom;

        switch (_mode)
        {
            case Mode.Move:
            {
                clip.Start = Math.Max(0, Snap(Math.Max(0, _origStart + dt), clip));

                int row = RowAt(p.Y);
                if (row >= 0 && Project.Tracks[row] != track && Project.Tracks[row].Kind == track.Kind)
                {
                    track.Clips.Remove(clip);
                    Project.Tracks[row].Clips.Add(clip);
                    SelectedTrack = Project.Tracks[row];
                }
                break;
            }
            case Mode.TrimLeft:
            {
                double minDt = -_origStart;
                if (clip.IsSourceBound) minDt = Math.Max(minDt, -_origIn);
                double maxDt = _origDur - 0.1;
                dt = Math.Max(minDt, Math.Min(dt, maxDt));

                double targetStart = Snap(_origStart + dt, clip);
                dt = targetStart - _origStart;
                dt = Math.Max(minDt, Math.Min(dt, maxDt));

                clip.Start = _origStart + dt;
                clip.SourceIn = Math.Max(0, _origIn + dt);
                clip.Duration = _origDur - dt;
                break;
            }
            case Mode.TrimRight:
            {
                double nd = Math.Max(0.1, _origDur + dt);
                if (clip.IsSourceBound) nd = Math.Min(nd, clip.MediaDuration - _origIn);
                double targetEnd = Snap(clip.Start + nd, clip);
                nd = Math.Max(0.1, targetEnd - clip.Start);
                if (clip.IsSourceBound) nd = Math.Min(nd, clip.MediaDuration - _origIn);
                clip.Duration = nd;
                break;
            }
        }

        Rebuild();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_mode == Mode.None) return;

        bool changed = _changed;
        _mode = Mode.None;
        _changed = false;
        ReleaseMouseCapture();
        if (changed) Edited?.Invoke();
    }

    /// <summary>Snaps a clip start (or end) to the playhead, time zero and other clip edges.</summary>
    double Snap(double start, MediaClip clip)
    {
        double tol = 8 / Zoom;
        var points = new List<double> { 0, Playhead };
        foreach (var t in Project!.Tracks)
            foreach (var c in t.Clips)
                if (c != clip) { points.Add(c.Start); points.Add(c.End); }

        foreach (var pt in points)
        {
            if (Math.Abs(start - pt) < tol) return pt;
            if (Math.Abs(start + clip.Duration - pt) < tol) return pt - clip.Duration;
        }
        return start;
    }
}
