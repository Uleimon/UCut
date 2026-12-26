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
        var fw = FrameW;
        var fh = FrameH;
        var t = _vm?.CurrentTransform ?? UCut.CutRoom.TransformState.Identity;
        if (t.IsIdentity)
        {
            Player.RenderTransform = Transform.Identity;
        }
        else
        {
            var g = new TransformGroup();
            g.Children.Add(new ScaleTransform(t.Scale, t.Scale));
            g.Children.Add(new RotateTransform(t.Rotation));
            g.Children.Add(new TranslateTransform(t.X * fw, t.Y * fh));
            Player.RenderTransform = g;
        }

        DrawBox(t);
    }

    private double FrameW => double.IsNaN(Frame.Width) ? Frame.ActualWidth : Frame.Width;
    private double FrameH => double.IsNaN(Frame.Height) ? Frame.ActualHeight : Frame.Height;

    // ----- free transform (Strg+T like Photoshop / Premiere): box with handles over the picture -----

    private bool _free;

    /// <summary>Centre of the transformed picture in stage pixels.</summary>
    private Point BoxCentre(UCut.CutRoom.TransformState t) => new((Stage.ActualWidth / 2) + (t.X * FrameW), (Stage.ActualHeight / 2) + (t.Y * FrameH));

    /// <summary>The four corners of the transformed picture in stage pixels (top left, top right, bottom right, bottom left).</summary>
    private Point[] BoxCorners(UCut.CutRoom.TransformState t)
    {
        var c = BoxCentre(t);
        var a = t.Rotation * Math.PI / 180;
        var (cos, sin) = (Math.Cos(a), Math.Sin(a));
        var hw = FrameW / 2 * t.Scale;
        var hh = FrameH / 2 * t.Scale;
        return new[] { (-hw, -hh), (hw, -hh), (hw, hh), (-hw, hh) }
            .Select(p => new Point(c.X + (cos * p.Item1) - (sin * p.Item2), c.Y + (sin * p.Item1) + (cos * p.Item2))).ToArray();
    }

    private void DrawBox(UCut.CutRoom.TransformState t)
    {
        BoxCanvas.Visibility = _free && _vm is { HasProject: true } ? Visibility.Visible : Visibility.Collapsed;
        if (!_free || FrameW <= 0)
        {
            return;
        }

        var corners = BoxCorners(t);
        BoxOutline.Points = new PointCollection(corners);
        System.Windows.Shapes.Ellipse[] handles = [H0, H1, H2, H3];
        for (var i = 0; i < 4; i++)
        {
            Canvas.SetLeft(handles[i], corners[i].X - (handles[i].Width / 2));
            Canvas.SetTop(handles[i], corners[i].Y - (handles[i].Height / 2));
        }

        var c = BoxCentre(t);
        Canvas.SetLeft(HCentre, c.X - (HCentre.Width / 2));
        Canvas.SetTop(HCentre, c.Y - (HCentre.Height / 2));
    }

    private void ToggleFree()
    {
        _free = !_free;
        FreeButton.IsChecked = _free;
        ApplyTransform();
    }

    private void OnFreeClick(object sender, RoutedEventArgs e)
    {
        _free = FreeButton.IsChecked == true;
        ApplyTransform();
        Focus();
    }

    private enum DragKind { None, Move, Scale, Rotate }

    private DragKind _drag;
    private Point _dragStart;
    private UCut.CutRoom.TransformState _startState;

    private DragKind HitTest(Point m, UCut.CutRoom.TransformState t)
    {
        if (!_free)
        {
            return DragKind.Move;
        }

        var corners = BoxCorners(t);
        var nearest = corners.Min(c => (c - m).Length);
        if (nearest <= 14)
        {
            return DragKind.Scale;
        }

        if (Inside(m, corners))
        {
            return DragKind.Move;
        }

        return nearest <= 60 ? DragKind.Rotate : DragKind.Move;
    }

    private static bool Inside(Point p, Point[] poly)
    {
        var inside = false;
        for (int i = 0, j = poly.Length - 1; i < poly.Length; j = i++)
        {
            if ((poly[i].Y > p.Y) != (poly[j].Y > p.Y) && p.X < ((poly[j].X - poly[i].X) * (p.Y - poly[i].Y) / (poly[j].Y - poly[i].Y)) + poly[i].X)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    private void OnStageDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is not { HasProject: true })
        {
            return;
        }

        _dragStart = e.GetPosition(Stage);
        _startState = _vm.CurrentTransform;
        _drag = HitTest(_dragStart, _startState);
        Stage.CaptureMouse();
        Focus();
        e.Handled = true;
    }

    private void OnStageMove(object sender, MouseEventArgs e)
    {
        if (_vm is null || FrameW <= 0)
        {
            return;
        }

        var m = e.GetPosition(Stage);
        if (_drag == DragKind.None)
        {
            Stage.Cursor = HitTest(m, _vm.CurrentTransform) switch
            {
                DragKind.Scale => Cursors.SizeNWSE,
                DragKind.Rotate => Cursors.Hand,
                _ => Cursors.SizeAll,
            };
            return;
        }

        var s0 = _startState;
        var c = BoxCentre(s0);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        switch (_drag)
        {
            case DragKind.Move:
                _vm.SetTransform(s0 with { X = s0.X + ((m.X - _dragStart.X) / FrameW), Y = s0.Y + ((m.Y - _dragStart.Y) / FrameH) });
                break;
            case DragKind.Scale:
                var d0 = (_dragStart - c).Length;
                if (d0 > 1)
                {
                    _vm.SetTransform(s0 with { Scale = s0.Scale * (m - c).Length / d0 });
                }

                break;
            case DragKind.Rotate:
                var delta = (Math.Atan2(m.Y - c.Y, m.X - c.X) - Math.Atan2(_dragStart.Y - c.Y, _dragStart.X - c.X)) * 180 / Math.PI;
                var r = s0.Rotation + delta;
                r = ((r + 540) % 360) - 180;
                _vm.SetTransform(s0 with { Rotation = shift ? Math.Round(r / 15) * 15 : r });
                break;
        }
    }

    private void OnStageUp(object sender, MouseButtonEventArgs e)
    {
        _drag = DragKind.None;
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
        _vm.RefreshTransform();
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
        if (ctrl && e.Key == Key.T)
        {
            ToggleFree();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && _free)
        {
            ToggleFree();
            e.Handled = true;
            return;
        }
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
