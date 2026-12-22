using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Silicon;

/// <summary>
/// Lightweight timeline preview: one MediaElement per track, driven by the playhead.
/// Put <see cref="Host"/> inside a Viewbox. Animated GIFs show their first frame in the preview
/// (they animate correctly in the exported file).
/// </summary>
public sealed class PreviewPlayer
{
    public Grid Host { get; } = new() { Background = Brushes.Black, ClipToBounds = true };

    readonly List<TrackPlayer> _players = new();

    public void Bind(Project project)
    {
        foreach (var p in _players) p.Dispose();
        _players.Clear();
        Host.Children.Clear();

        Host.Width = project.Width;
        Host.Height = project.Height;

        foreach (var track in project.Tracks)
        {
            var player = new TrackPlayer(project, track);
            _players.Add(player);
            Host.Children.Add(player.View);
        }
    }

    public void Sync(double time, bool playing)
    {
        foreach (var p in _players) p.Sync(time, playing);
    }

    public void PauseAll()
    {
        foreach (var p in _players) p.Pause();
    }

    sealed class TrackPlayer : IDisposable
    {
        readonly Project _project;
        readonly Track _track;
        readonly MediaElement _media;
        readonly Image _image;
        MediaClip? _current;
        string? _loadedPath;
        TimeSpan? _pendingSeek;

        public Grid View { get; } = new();

        public TrackPlayer(Project project, Track track)
        {
            _project = project;
            _track = track;

            _media = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Manual,
                ScrubbingEnabled = true,
                Stretch = Stretch.Uniform
            };
            _media.MediaOpened += (_, _) =>
            {
                if (_pendingSeek is { } pos)
                {
                    _media.Position = pos;
                    _pendingSeek = null;
                }
            };
            _image = new Image { Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };

            View.Children.Add(_media);
            View.Children.Add(_image);
            View.Visibility = Visibility.Collapsed;

            if (track.Kind == TrackKind.Audio)
            {
                // Audio needs to live in the visual tree but must not be visible.
                View.Width = 1; View.Height = 1; View.Opacity = 0;
                View.HorizontalAlignment = HorizontalAlignment.Left;
                View.VerticalAlignment = VerticalAlignment.Top;
            }
        }

        public void Sync(double t, bool playing)
        {
            var clip = _track.Clips.LastOrDefault(c => t >= c.Start && t < c.End - 0.001);

            if (clip == null || _track.Muted)
            {
                Unload();
                return;
            }

            bool changed = clip != _current;
            if (changed) Load(clip);
            if (_track.Kind == TrackKind.Video) ApplyLayout(clip);
            View.Visibility = Visibility.Visible;

            if (clip.Type is ClipType.Image or ClipType.Gif) return;

            // Video tracks are silent in the preview; audio tracks use the clip volume.
            _media.Volume = _track.Kind == TrackKind.Audio ? Math.Clamp(clip.Volume, 0, 1) : 0;

            double local = clip.SourceIn + (t - clip.Start);
            var pos = TimeSpan.FromSeconds(Math.Max(0, local));

            if (!playing)
            {
                _pendingSeek = pos;
                _media.Position = pos;
                _media.Pause();
            }
            else
            {
                if (changed || Math.Abs(_media.Position.TotalSeconds - local) > 0.35)
                {
                    _pendingSeek = pos;
                    _media.Position = pos;
                }
                _media.Play();
            }
        }

        void Load(MediaClip clip)
        {
            _current = clip;

            try
            {
                if (clip.Type is ClipType.Image or ClipType.Gif)
                {
                    _media.Stop();
                    _media.Source = null;
                    _loadedPath = null;
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.UriSource = new Uri(clip.FilePath);
                    bmp.EndInit();
                    bmp.Freeze();
                    _image.Source = bmp;
                    _image.Visibility = Visibility.Visible;
                    _media.Visibility = Visibility.Collapsed;
                }
                else
                {
                    _image.Source = null;
                    if (!string.Equals(_loadedPath, clip.FilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        _media.Stop();
                        _media.Source = new Uri(clip.FilePath);
                        _loadedPath = clip.FilePath;
                    }
                    _media.Visibility = Visibility.Visible;
                    _image.Visibility = Visibility.Collapsed;
                }
            }
            catch { }
        }

        void ApplyLayout(MediaClip clip)
        {
            if (clip.FullFrame)
            {
                View.Width = double.NaN;
                View.Height = double.NaN;
                View.HorizontalAlignment = HorizontalAlignment.Stretch;
                View.VerticalAlignment = VerticalAlignment.Stretch;
                View.Margin = new Thickness(0);
            }
            else
            {
                double w = _project.Width * clip.Scale, h = _project.Height * clip.Scale;
                View.Width = w;
                View.Height = h;
                View.HorizontalAlignment = HorizontalAlignment.Left;
                View.VerticalAlignment = VerticalAlignment.Top;
                View.Margin = new Thickness((_project.Width - w) * clip.PosX, (_project.Height - h) * clip.PosY, 0, 0);
            }
        }

        void Unload()
        {
            if (_current == null && View.Visibility == Visibility.Collapsed) return;
            _current = null;
            _loadedPath = null;
            _pendingSeek = null;
            _media.Pause();
            _media.Source = null;
            _image.Source = null;
            View.Visibility = Visibility.Collapsed;
        }

        public void Pause()
        {
            if (_current != null && _current.Type is ClipType.Video or ClipType.Audio) _media.Pause();
        }

        public void Dispose()
        {
            _media.Stop();
            _media.Source = null;
        }
    }
}
