using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using UCut.Desktop.ViewModels;

namespace UCut.Desktop.Views;

public partial class CutRoomView : UserControl
{
    private const double FrameStep = 1.0 / 30;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private CutRoomViewModel? _vm;
    private bool _playing;
    private bool _dragging;
    private DateTime _seekedAt;

    public CutRoomView()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Tick();
        DataContextChanged += (_, _) => Attach(DataContext as CutRoomViewModel);
        Loaded += (_, _) => Focus();
        Unloaded += (_, _) => Pause();
    }

    private void Attach(CutRoomViewModel? vm)
    {
        if (_vm is not null)
        {
            _vm.SeekRequested -= OnSeekRequested;
            _vm.MusicChanged -= SyncMusic;
            _vm.PropertyChanged -= OnVmChanged;
            _vm.TransformChanged -= ApplyTransform;
        }

        _vm = vm;
        if (_vm is not null)
        {
            _vm.SeekRequested += OnSeekRequested;
            _vm.MusicChanged += SyncMusic;
            _vm.PropertyChanged += OnVmChanged;
            _vm.TransformChanged += ApplyTransform;
        }
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CutRoomViewModel.SourceUri) && _vm is { PreviewJustSwapped: true } && _playing)
        {
            // the light copy is ready: carry on playing from the same spot
            _seekedAt = DateTime.UtcNow;
            Dispatcher.BeginInvoke(() => Player.Play(), DispatcherPriority.Background);
            return;
        }

        if (e.PropertyName == nameof(CutRoomViewModel.SourceUri))
        {
            // A new video: show its first frame (MediaElement only opens the file on Play/Pause).
            Pause();
            Dispatcher.BeginInvoke(() => Player.Pause(), DispatcherPriority.Background);
        }
    }

    /// <summary>The frame keeps the video's shape inside the black stage, so zoom and position look like the export.</summary>
    private void OnStageSize(object sender, SizeChangedEventArgs e) => FitFrame();

    private void FitFrame()
    {
        var w = Player.NaturalVideoWidth;
        var h = Player.NaturalVideoHeight;
        if (w <= 0 || h <= 0 || Stage.ActualWidth <= 0 || Stage.ActualHeight <= 0)
        {
            Frame.Width = double.NaN;
            Frame.Height = double.NaN;
            return;
        }

        var k = Math.Min(Stage.ActualWidth / w, Stage.ActualHeight / h);
        Frame.Width = w * k;
        Frame.Height = h * k;
        ApplyTransform();
    }

    private void ApplyTransform()
    {
        var seg = _vm?.TransformAtPlayhead;
        var fw = double.IsNaN(Frame.Width) ? Frame.ActualWidth : Frame.Width;
        var fh = double.IsNaN(Frame.Height) ? Frame.ActualHeight : Frame.Height;
        if (seg is null || !seg.HasTransform)
        {
            Player.RenderTransform = Transform.Identity;
            return;
        }

        var g = new TransformGroup();
        g.Children.Add(new ScaleTransform(seg.Scale, seg.Scale));
        g.Children.Add(new RotateTransform(seg.Rotation));
        g.Children.Add(new TranslateTransform(seg.X * fw, seg.Y * fh));
        Player.RenderTransform = g;
    }

    private Point? _dragFrom;

    private void OnStageDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is not { HasProject: true })
        {
            return;
        }

        _dragFrom = e.GetPosition(Stage);
        Stage.CaptureMouse();
        e.Handled = true;
    }

    private void OnStageMove(object sender, MouseEventArgs e)
    {
        if (_dragFrom is not { } from || _vm is null || Frame.ActualWidth <= 0)
        {
            return;
        }

        var now = e.GetPosition(Stage);
        _vm.DragTransform((now.X - from.X) / Frame.ActualWidth, (now.Y - from.Y) / Frame.ActualHeight);
        _dragFrom = now;
    }

    private void OnStageUp(object sender, MouseButtonEventArgs e)
    {
        _dragFrom = null;
        Stage.ReleaseMouseCapture();
    }

    private void OnStageWheel(object sender, MouseWheelEventArgs e)
    {
        if (_vm is not { HasProject: true })
        {
            return;
        }

        _vm.WheelTransform(e.Delta > 0 ? 1.05 : 1 / 1.05);
        e.Handled = true;
    }

    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        FitFrame();
        if (_vm is not null)
        {
            Player.Position = TimeSpan.FromSeconds(_vm.PlayheadSourceTime);
        }
    }

    private void OnSeekRequested(double sourceSeconds)
    {
        Player.Position = TimeSpan.FromSeconds(sourceSeconds);
        _seekedAt = DateTime.UtcNow;
        SyncMusic();
    }

    private void Tick()
    {
        if (_vm is null || !_playing)
        {
            return;
        }

        // Right after a jump the player still reports the old position for a moment; asking then made it jump again and again (stutter).
        if (DateTime.UtcNow - _seekedAt < TimeSpan.FromMilliseconds(300))
        {
            return;
        }

        var jump = _vm.OnPlayback(Player.Position.TotalSeconds);
        if (jump is < 0)
        {
            Pause();
        }
        else if (jump is { } src)
        {
            Player.Position = TimeSpan.FromSeconds(src);
            _seekedAt = DateTime.UtcNow;
        }

        SyncMusic();
        KeepPlayheadVisible();
        ApplyTransform();
    }

    /// <summary>The music file plays alongside the video, from the music start on the timeline.</summary>
    private void SyncMusic()
    {
        if (_vm is null || _vm.MusicUri is null)
        {
            MusicPlayer.Stop();
            return;
        }

        MusicPlayer.Volume = _vm.MusicVolume * Sound.Current.Volume;
        var musicPos = _vm.Playhead - _vm.MusicStart;
        if (!_playing || musicPos < 0)
        {
            MusicPlayer.Pause();
            return;
        }

        if (Math.Abs(MusicPlayer.Position.TotalSeconds - musicPos) > 0.25)
        {
            MusicPlayer.Position = TimeSpan.FromSeconds(musicPos);
        }

        MusicPlayer.Play();
    }

    private void KeepPlayheadVisible()
    {
        if (_vm is null)
        {
            return;
        }

        var x = _vm.PlayheadX;
        if (x < LaneScroll.HorizontalOffset || x > LaneScroll.HorizontalOffset + LaneScroll.ViewportWidth - 40)
        {
            LaneScroll.ScrollToHorizontalOffset(Math.Max(0, x - 80));
        }
    }

    private void Play()
    {
        if (_vm is not { HasProject: true })
        {
            return;
        }

        if (_vm.Playhead >= _vm.Duration - 0.05)
        {
            _vm.ClickTimeline(0, false);
        }

        Player.Position = TimeSpan.FromSeconds(_vm.PlayheadSourceTime);
        _seekedAt = DateTime.UtcNow;
        Player.Play();
        _playing = true;
        PlayButton.Content = "";
        _timer.Start();
        SyncMusic();
    }

    private void Pause()
    {
        Player.Pause();
        MusicPlayer.Pause();
        _playing = false;
        PlayButton.Content = "";
        _timer.Stop();
    }

    private void OnPlayPause(object sender, RoutedEventArgs e)
    {
        if (_playing)
        {
            Pause();
        }
        else
        {
            Play();
        }

        Focus();
    }

    private void OnToStart(object sender, RoutedEventArgs e) => _vm?.ClickTimeline(0, false);

    private void OnToEnd(object sender, RoutedEventArgs e) => _vm?.ClickTimeline(_vm.Duration * _vm.PixelsPerSecond, false);

    private void Step(double seconds)
    {
        if (_vm is null)
        {
            return;
        }

        Pause();
        _vm.ClickTimeline((_vm.Playhead + seconds) * _vm.PixelsPerSecond, false);
    }

    private void OnLaneDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindParent<System.Windows.Controls.Primitives.ScrollBar>(d) is not null)
        {
            return;
        }

        // Click on a meme bar: select it (and still move the playhead there).
        if (e.OriginalSource is FrameworkElement { DataContext: EffectRow row })
        {
            _vm?.SelectEffect(row);
        }

        _dragging = true;
        Lanes.CaptureMouse();
        var wasPlaying = _playing;
        Pause();
        _vm?.ClickTimeline(e.GetPosition(Lanes).X, true);
        if (wasPlaying)
        {
            Play();
        }

        Focus();
        e.Handled = true;
    }

    private void OnLaneMove(object sender, MouseEventArgs e)
    {
        if (_dragging && e.LeftButton == MouseButtonState.Pressed)
        {
            _vm?.ClickTimeline(Math.Max(0, e.GetPosition(Lanes).X), false);
        }
    }

    private void OnLaneUp(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        Lanes.ReleaseMouseCapture();
    }

    private void OnLaneScroll(object sender, ScrollChangedEventArgs e) => HeaderScroll.ScrollToVerticalOffset(e.VerticalOffset);

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (_vm is not { HasProject: true } || e.OriginalSource is TextBox or ComboBox)
        {
            return;
        }

        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        RelayCommand? cmd = e.Key switch
        {
            Key.S when !ctrl => _vm.SplitCommand,
            Key.Delete or Key.Back => _vm.DeleteCommand,
            Key.Q => _vm.TrimStartCommand,
            Key.W => _vm.TrimEndCommand,
            Key.Z when ctrl && shift => _vm.RedoCommand,
            Key.Z when ctrl => _vm.UndoCommand,
            Key.Y when ctrl => _vm.RedoCommand,
            Key.OemPlus or Key.Add => _vm.ZoomInCommand,
            Key.OemMinus or Key.Subtract => _vm.ZoomOutCommand,
            _ => null,
        };
        if (cmd is not null)
        {
            if (cmd.CanExecute(null))
            {
                cmd.Execute(null);
                OnSeekRequested(_vm.PlayheadSourceTime);
            }

            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.Space:
                OnPlayPause(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.Left:
                Step(shift ? -1 : -FrameStep);
                e.Handled = true;
                break;
            case Key.Right:
                Step(shift ? 1 : FrameStep);
                e.Handled = true;
                break;
            case Key.Home:
                OnToStart(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.End:
                OnToEnd(this, new RoutedEventArgs());
                e.Handled = true;
                break;
        }
    }

    private static T? FindParent<T>(DependencyObject d) where T : DependencyObject
    {
        while (d is not null and not T)
        {
            d = d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
        }

        return d as T;
    }
}
