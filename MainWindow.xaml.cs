using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace Silicon;

public partial class MainWindow : Window
{
    sealed record MicItem(string? Id, string Name);
    sealed record MediaItem(string FilePath, string Name, string DurationText);

    // ---- project / editor state
    Project _project = Project.CreateDefault("Untitled");
    string? _projectPath;
    readonly TimelineView _timeline;
    readonly PreviewPlayer _preview = new();
    readonly List<string> _undo = new();
    readonly List<string> _redo = new();
    bool _dirty;

    // ---- playback
    readonly DispatcherTimer _playTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    readonly Stopwatch _playClock = new();
    double _playFrom;
    bool _playing;

    // ---- recording
    readonly DispatcherTimer _recTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    RecordingSession? _session;
    EncoderProfile _encoder = Encoders.Software;
    GlobalHotkeys? _hotkeys;
    bool _busy;

    CancellationTokenSource? _exportCts;
    bool _syncingUi;

    public MainWindow()
    {
        InitializeComponent();

        _timeline = new TimelineView(HeaderCanvas);
        TimelineHost.Children.Add(_timeline);
        PreviewBox.Child = _preview.Host;

        _timeline.SelectionChanged += OnTimelineSelectionChanged;
        _timeline.PlayheadMoved += t =>
        {
            if (_playing) { _playFrom = t; _playClock.Restart(); }
            SetPlayhead(t);
        };
        _timeline.EditStarting += PushUndo;
        _timeline.Edited += AfterEdit;

        _playTimer.Tick += OnPlayTick;
        _recTimer.Tick += (_, _) => UpdateRecordUi();

        OutputBox.Text = new RecordingOptions().OutputRoot;
        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += OnLoaded;
        Closing += OnClosing;

        LoadProject(_project, null);
        ShowTab(record: true);
    }

    // =====================================================================================
    //  Startup
    // =====================================================================================

    async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // microphones
        MicCombo.Items.Add(new MicItem(null, "Default microphone"));
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                MicCombo.Items.Add(new MicItem(d.ID, d.FriendlyName));
        }
        catch { /* no audio devices */ }
        MicCombo.SelectedIndex = 0;

        // hotkeys
        _hotkeys = new GlobalHotkeys(this);
        bool rOk = _hotkeys.Register(1, Key.R, () => _ = ToggleRecordAsync());
        bool pOk = _hotkeys.Register(2, Key.P, () => _ = TogglePauseAsync());
        if (!rOk || !pOk)
            FfmpegWarning.Text = "Global hotkeys (Ctrl+Shift+R / P) could not be registered (another app may be using them).";

        // FFmpeg + encoder
        if (!await FFmpeg.IsAvailableAsync())
        {
            FfmpegWarning.Text = "ffmpeg.exe or ffprobe.exe not found. Put them next to Silicon.exe or add them to PATH " +
                                 "(https://www.gyan.dev/ffmpeg/builds/).";
            EncoderText.Text = "Encoder: unavailable";
            return;
        }
        _encoder = await Encoders.DetectAsync();
        EncoderText.Text = $"Encoder: {_encoder.Name}";
    }

    void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_session != null)
        {
            e.Cancel = true;
            MessageBox.Show("Stop the recording before closing Silicon.", "Silicon");
            return;
        }
        if (_dirty)
        {
            var res = MessageBox.Show("You have unsaved changes. Save project before closing?", "Silicon",
                                      MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (res == MessageBoxResult.Cancel) { e.Cancel = true; return; }
            if (res == MessageBoxResult.Yes) OnSaveProject(this, new RoutedEventArgs());
        }
        _hotkeys?.Dispose();
    }

    void OnShowRecord(object sender, RoutedEventArgs e) => ShowTab(true);
    void OnShowEdit(object sender, RoutedEventArgs e) => ShowTab(false);
    void OnExitClick(object sender, RoutedEventArgs e) => Close();

    void OnBrowseOutput(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { InitialDirectory = OutputBox.Text };
        if (dlg.ShowDialog(this) == true) OutputBox.Text = dlg.FolderName;
    }

    void ShowTab(bool record)
    {
        RecordView.Visibility = record ? Visibility.Visible : Visibility.Collapsed;
        EditView.Visibility = record ? Visibility.Collapsed : Visibility.Visible;
        if (record && _playing) StopPlay();
    }

    // =====================================================================================
    //  Recording
    // =====================================================================================

    async void OnRecordClick(object sender, RoutedEventArgs e)
    {
        if (_session == null) await ToggleRecordAsync();
    }
    async void OnStopClick(object sender, RoutedEventArgs e)
    {
        if (_session != null) await ToggleRecordAsync();
    }
    async void OnPauseClick(object sender, RoutedEventArgs e) => await TogglePauseAsync();

    async Task ToggleRecordAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if (_session == null) await StartRecordingAsync();
            else await StopRecordingAsync();
        }
        catch (Exception ex)
        {
            _session = null;
            _recTimer.Stop();
            WindowState = WindowState.Normal;
            MessageBox.Show(ex.Message, "Silicon", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _busy = false;
            UpdateRecordUi();
        }
    }

    async Task TogglePauseAsync()
    {
        if (_busy || _session == null) return;
        _busy = true;
        try
        {
            if (_session.State == RecordingState.Recording) await _session.PauseAsync();
            else if (_session.State == RecordingState.Paused) await _session.ResumeAsync();
        }
        finally
        {
            _busy = false;
            UpdateRecordUi();
        }
    }

    async Task StartRecordingAsync()
    {
        if (_playing) StopPlay();

        var opts = new RecordingOptions
        {
            Fps = FpsCombo.SelectedIndex == 1 ? 60 : 30,
            RecordMic = MicCheck.IsChecked == true,
            MicDeviceId = (MicCombo.SelectedItem as MicItem)?.Id,
            RecordSystemAudio = SysCheck.IsChecked == true,
            OutputRoot = string.IsNullOrWhiteSpace(OutputBox.Text) ? new RecordingOptions().OutputRoot : OutputBox.Text,
            Encoder = _encoder
        };

        var session = new RecordingSession(opts);
        await session.StartAsync();
        _session = session;
        _recTimer.Start();

        if (MinimizeCheck.IsChecked == true) WindowState = WindowState.Minimized;
    }

    async Task StopRecordingAsync()
    {
        var session = _session!;
        _recTimer.Stop();
        RecState.Text = "Finalizing…";

        var project = await session.StopAsync();
        _session = null;

        WindowState = WindowState.Normal;
        Activate();

        _undo.Clear();
        LoadProject(project, System.IO.Path.Combine(session.Folder, "project.silicon"));
        StatusText.Text = $"Saved to {session.Folder}";
        ShowTab(record: false);
    }

    void UpdateRecordUi()
    {
        var s = _session;
        bool active = s != null;

        RecordButton.IsEnabled = !active && !_busy;
        StopButton.IsEnabled = active && !_busy;
        PauseButton.IsEnabled = active && !_busy;
        PauseButton.Content = s?.State == RecordingState.Paused ? "▶  Resume" : "❚❚  Pause";
        RecTimer.Text = (s?.Elapsed ?? TimeSpan.Zero).ToString(@"hh\:mm\:ss");
        string fpsText = FpsCombo.SelectedIndex == 1 ? "60fps" : "30fps";
        RecState.Text = s?.State switch
        {
            RecordingState.Recording => "●  Recording",
            RecordingState.Paused => "❚❚  Paused",
            RecordingState.Stopping => "Finalizing…",
            _ => $"Ready to Record  •  1080p {fpsText}"
        };
        MicCheck.IsEnabled = SysCheck.IsEnabled = FpsCombo.IsEnabled = MicCombo.IsEnabled = !active;
        MicMeterBar.Width = active ? Math.Clamp(s!.MicLevel * 120, 0, 120) : 0;
        SysMeterBar.Width = active ? Math.Clamp(s!.SystemLevel * 120, 0, 120) : 0;
    }

    // =====================================================================================
    //  Project handling
    // =====================================================================================

    void LoadProject(Project p, string? path)
    {
        StopPlayIfNeeded();
        _project = p;
        _projectPath = path;
        _timeline.Project = p;
        _timeline.ClearSelection();
        _preview.Bind(p);
        _timeline.Rebuild();
        SetPlayhead(0);
        _timeline.SetPlayhead(0);
        RefreshMediaLibrary();
    }

    void RefreshMediaLibrary()
    {
        var items = _project.Tracks
            .SelectMany(t => t.Clips)
            .GroupBy(c => c.FilePath, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var c = g.First();
                string dur = c.MediaDuration > 0
                    ? TimeSpan.FromSeconds(c.MediaDuration).ToString(@"m\:ss")
                    : c.Type.ToString();
                return new MediaItem(c.FilePath, c.DisplayName, dur);
            })
            .ToList();
        MediaLibraryList.ItemsSource = items;
    }

    void OnOpenProject(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Silicon project|*.silicon|All files|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            _undo.Clear();
            LoadProject(Project.Load(dlg.FileName), dlg.FileName);
            StatusText.Text = "Opened " + dlg.FileName;
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Silicon"); }
    }

    void OnSaveProject(object sender, RoutedEventArgs e)
    {
        if (_projectPath == null)
        {
            var dlg = new SaveFileDialog { Filter = "Silicon project|*.silicon", FileName = _project.Name };
            if (dlg.ShowDialog(this) != true) return;
            _projectPath = dlg.FileName;
        }
        _project.Save(_projectPath);
        _dirty = false;
        StatusText.Text = "Saved " + _projectPath;
    }

    void PushUndo()
    {
        _undo.Add(_project.ToJson());
        if (_undo.Count > 60) _undo.RemoveAt(0);
        _redo.Clear();
        _lastPropUndoClip = Guid.Empty;
        _dirty = true;
    }

    void OnUndo(object sender, RoutedEventArgs e) => Undo();

    void Undo()
    {
        if (_undo.Count == 0) return;
        _redo.Add(_project.ToJson());
        var json = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        RestoreSnapshot(json);
    }

    void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Add(_project.ToJson());
        var json = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        RestoreSnapshot(json);
    }

    void RestoreSnapshot(string json)
    {
        double t = _timeline.Playhead;
        StopPlayIfNeeded();
        _project = Project.FromJson(json);
        _timeline.Project = _project;
        _timeline.ClearSelection();
        _preview.Bind(_project);
        _timeline.Rebuild();
        SetPlayhead(Math.Min(t, _project.Duration));
        _timeline.SetPlayhead(_timeline.Playhead);
        _lastPropUndoClip = Guid.Empty;
        _dirty = true;
    }

    void AfterEdit()
    {
        _timeline.Rebuild();
        _preview.Sync(_timeline.Playhead, _playing);
        UpdateTimeText();
        SyncClipProps();
        RefreshMediaLibrary();
    }

    // =====================================================================================
    //  Editing commands
    // =====================================================================================

    void OnSplit(object sender, RoutedEventArgs e)
    {
        PushUndo();
        TimelineOps.SplitAll(_project, _timeline.Playhead);
        AfterEdit();
    }

    void OnDelete(object sender, RoutedEventArgs e)
    {
        if (_timeline.SelectedClip is not { } clip || _timeline.SelectedTrack is not { } track) return;
        PushUndo();
        track.Clips.Remove(clip);
        _timeline.ClearSelection();
        AfterEdit();
    }

    void OnRippleCut(object sender, RoutedEventArgs e)
    {
        if (_timeline.SelectedClip is not { } clip) return;
        PushUndo();
        TimelineOps.RippleCut(_project, clip.Start, clip.End);
        _timeline.ClearSelection();
        AfterEdit();
    }

    void OnAddOverlayTrack(object sender, RoutedEventArgs e)
    {
        PushUndo();
        int n = _project.Tracks.Count(t => !t.IsDefault && t.Kind == TrackKind.Video) + 1;
        // overlay tracks go right after the last visual track so they draw on top of the main video
        int index = _project.Tracks.FindLastIndex(t => t.Kind == TrackKind.Video) + 1;
        _project.Tracks.Insert(index, new Track { Name = $"Overlay {n}", Kind = TrackKind.Video, Color = "#B06BFF" });
        _preview.Bind(_project);
        AfterEdit();
    }

    async void OnImport(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Multiselect = true,
            Filter = "Media|*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.gif;*.mp4;*.mov;*.mkv;*.webm;*.avi;*.wav;*.mp3;*.m4a;*.aac;*.flac;*.ogg|All files|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;

        StatusText.Text = "Importing…";
        PushUndo();
        double cursor = _timeline.Playhead;

        foreach (var file in dlg.FileNames)
        {
            var type = Classify(file);
            if (type == null) continue;

            double dur = await FFmpeg.ProbeDurationAsync(file);
            var clip = new MediaClip { FilePath = file, Type = type.Value, Start = cursor };

            switch (type.Value)
            {
                case ClipType.Image: clip.Duration = 5; break;
                case ClipType.Gif: clip.Duration = dur > 0 ? dur : 3; break;
                default:
                    clip.Duration = dur > 0 ? dur : 5;
                    clip.MediaDuration = dur;
                    break;
            }

            var track = PickTrack(type.Value);
            bool mainTrack = track == _project.Tracks.First(t => t.Kind == TrackKind.Video);
            clip.FullFrame = mainTrack;

            // On the main video track the clip is INSERTED (everything after it moves right, on all tracks).
            if (mainTrack && track.Clips.Any(c => c.End > cursor + 0.001))
                TimelineOps.InsertGap(_project, cursor, clip.Duration);

            track.Clips.Add(clip);
            cursor += clip.Duration;
        }

        AfterEdit();
        StatusText.Text = "Imported";
    }

    static ClipType? Classify(string file) =>
        System.IO.Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" => ClipType.Image,
            ".gif" => ClipType.Gif,
            ".mp4" or ".mov" or ".mkv" or ".webm" or ".avi" => ClipType.Video,
            ".wav" or ".mp3" or ".m4a" or ".aac" or ".flac" or ".ogg" => ClipType.Audio,
            _ => null
        };

    Track PickTrack(ClipType type)
    {
        bool wantVideo = type != ClipType.Audio;
        var sel = _timeline.SelectedTrack;
        if (sel != null && (sel.Kind == TrackKind.Video) == wantVideo) return sel;

        if (wantVideo) return _project.Tracks.First(t => t.Kind == TrackKind.Video);
        var audio = _project.Tracks.Where(t => t.Kind == TrackKind.Audio).ToList();
        return audio.Count > 1 ? audio[1] : audio[0];
    }

    // ---- selected clip properties

    void OnTimelineSelectionChanged() => SyncClipProps();

    void SyncClipProps()
    {
        var clip = _timeline.SelectedClip;
        var track = _timeline.SelectedTrack;
        _syncingUi = true;

        ClipProps.IsEnabled = clip != null;
        if (clip != null && track != null)
        {
            bool visual = track.Kind == TrackKind.Video;
            VolumeSlider.IsEnabled = !visual;
            FullFrameCheck.IsEnabled = ScaleSlider.IsEnabled = PosXSlider.IsEnabled = PosYSlider.IsEnabled = visual;
            VolumeSlider.Value = clip.Volume;
            FullFrameCheck.IsChecked = clip.FullFrame;
            ScaleSlider.Value = clip.Scale;
            PosXSlider.Value = clip.PosX;
            PosYSlider.Value = clip.PosY;
        }
        _syncingUi = false;
    }

    void OnClipPropChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _timeline == null || _timeline.SelectedClip is not { } clip) return;

        if (_undo.Count == 0 || _lastPropUndoClip != clip.Id)
        {
            PushUndo();
            _lastPropUndoClip = clip.Id;
        }

        clip.Volume = VolumeSlider.Value;
        clip.FullFrame = FullFrameCheck.IsChecked == true;
        clip.Scale = ScaleSlider.Value;
        clip.PosX = PosXSlider.Value;
        clip.PosY = PosYSlider.Value;
        _preview.Sync(_timeline.Playhead, _playing);
    }
    Guid _lastPropUndoClip;

    // =====================================================================================
    //  Playback
    // =====================================================================================

    void OnPlayPause(object sender, RoutedEventArgs e) => TogglePlay();
    void OnToStart(object sender, RoutedEventArgs e) { SetPlayhead(0); _timeline.SetPlayhead(0); if (_playing) { _playFrom = 0; _playClock.Restart(); } }

    void TogglePlay()
    {
        if (_playing) StopPlay(); else StartPlay();
    }

    void StartPlay()
    {
        if (_project.Duration <= 0) return;
        if (_timeline.Playhead >= _project.Duration - 0.05) { SetPlayhead(0); _timeline.SetPlayhead(0); }
        _playFrom = _timeline.Playhead;
        _playClock.Restart();
        _playing = true;
        _playTimer.Start();
        PlayButton.Content = "❚❚";
    }

    void StopPlay()
    {
        _playing = false;
        _playTimer.Stop();
        _preview.PauseAll();
        PlayButton.Content = "▶";
    }

    void StopPlayIfNeeded() { if (_playing) StopPlay(); }

    void OnPlayTick(object? sender, EventArgs e)
    {
        double t = _playFrom + _playClock.Elapsed.TotalSeconds;
        if (t >= _project.Duration)
        {
            _timeline.SetPlayhead(_project.Duration);
            SetPlayhead(_project.Duration);
            StopPlay();
            return;
        }

        _timeline.SetPlayhead(t);
        SetPlayhead(t);

        // keep the playhead in view
        double x = t * _timeline.Zoom;
        var sv = TimelineScroll;
        if (x > sv.HorizontalOffset + sv.ViewportWidth - 40 || x < sv.HorizontalOffset)
            sv.ScrollToHorizontalOffset(Math.Max(0, x - 80));
    }

    void SetPlayhead(double t)
    {
        _preview.Sync(t, _playing);
        UpdateTimeText();
    }

    void UpdateTimeText()
    {
        static string Fmt(double s) => TimeSpan.FromSeconds(s).ToString(@"m\:ss\.f");
        TimeText.Text = $"{Fmt(_timeline.Playhead)} / {Fmt(_project.Duration)}";
    }

    void OnZoomChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_timeline == null) return;
        _timeline.Zoom = ZoomSlider.Value;
        _timeline.Rebuild();
    }

    void OnTimelineScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_timeline == null) return;
        _timeline.ViewportWidth = TimelineScroll.ViewportWidth;
    }

    void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (EditView.Visibility != Visibility.Visible || Keyboard.FocusedElement is TextBox) return;

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        switch (e.Key)
        {
            case Key.Space: TogglePlay(); break;
            case Key.S when ctrl: OnSaveProject(this, e); break;
            case Key.S when !ctrl: OnSplit(this, e); break;
            case Key.Delete when shift: OnRippleCut(this, e); break;
            case Key.Delete: OnDelete(this, e); break;
            case Key.Z when ctrl && shift: Redo(); break;
            case Key.Z when ctrl: Undo(); break;
            case Key.Y when ctrl: Redo(); break;
            case Key.Left: StepPlayhead(-1); break;
            case Key.Right: StepPlayhead(1); break;
            default: return;
        }
        e.Handled = true;
    }

    void StepPlayhead(int dir)
    {
        double t = Math.Clamp(_timeline.Playhead + dir * (1.0 / _project.Fps), 0, _project.Duration);
        _timeline.SetPlayhead(t);
        SetPlayhead(t);
    }

    // =====================================================================================
    //  Export
    // =====================================================================================

    async void OnExport(object sender, RoutedEventArgs e)
    {
        if (_project.Duration < 0.1)
        {
            MessageBox.Show("The timeline is empty.", "Silicon");
            return;
        }

        var dlg = new SaveFileDialog { Filter = "MP4 video|*.mp4", FileName = _project.Name + ".mp4" };
        if (dlg.ShowDialog(this) != true) return;

        StopPlayIfNeeded();
        _exportCts = new CancellationTokenSource();
        ExportBar.Value = 0;
        ExportPercentText.Text = "0%";
        ExportPanel.Visibility = Visibility.Visible;
        StatusText.Text = "Exporting…";

        var progress = new Progress<double>(p =>
        {
            ExportBar.Value = p * 100;
            ExportPercentText.Text = $"{p * 100:0}%";
        });
        try
        {
            await Exporter.ExportAsync(_project, dlg.FileName, _encoder, progress, _exportCts.Token);
            StatusText.Text = "Exported " + dlg.FileName;
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{dlg.FileName}\"") { UseShellExecute = true });
        }
        catch (OperationCanceledException) { StatusText.Text = "Export cancelled"; }
        catch (Exception ex)
        {
            StatusText.Text = "Export failed";
            MessageBox.Show(ex.Message, "Silicon", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            ExportPanel.Visibility = Visibility.Collapsed;
            _exportCts?.Dispose();
            _exportCts = null;
        }
    }

    void OnCancelExport(object sender, RoutedEventArgs e) => _exportCts?.Cancel();
}
