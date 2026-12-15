using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.Windows.Shapes.Path;

namespace LiquidBar;

/// <summary>
/// A liquid-glass "music island" that oozes out of the taskbar while something plays.
/// It rests as a thin glowing nub on the taskbar edge, swells into a pill, and morphs
/// into a full player (with volume) on hover. Drag it away and a gooey neck stretches
/// until it snaps, leaving a floating mini player; drop it near the taskbar and it
/// merges back in. All motion is spring physics, so it wobbles like liquid.
/// </summary>
internal sealed class MusicIsland : Window
{
    private enum State { Hidden, Nub, Compact, Expanded }

    private sealed class Spring
    {
        public double X, V, Target;
        private readonly double _k, _c;
        public Spring(double x, double k, double c) { X = Target = x; _k = k; _c = c; }
        public void Snap(double x) { X = Target = x; V = 0; }
        public bool Step(double dt)
        {
            double a = (Target - X) * _k - V * _c;
            V += a * dt;
            X += V * dt;
            if (Math.Abs(Target - X) < 0.01 && Math.Abs(V) < 0.01) { X = Target; V = 0; return false; }
            return true;
        }
    }

    // Canvas size in DIPs. Transparent pixels are click-through, so the big canvas is harmless.
    private const double CanvasW = 520, CanvasH = 360;
    private const double DetachDistance = 120;
    private static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    // Shape springs: width and height use different stiffness so the morph "blobs".
    private readonly Spring _w = new(60, 260, 20), _h = new(6, 170, 15), _r = new(3, 220, 22);
    private readonly Spring _tx = new(0, 240, 14), _ty = new(0, 240, 14), _gap = new(0, 200, 20);
    private readonly Spring _sx = new(1, 300, 12), _sy = new(1, 300, 12);
    private readonly Spring _neck = new(0, 160, 18), _alpha = new(0, 140, 22);
    private readonly Spring _compactOpacity = new(0, 400, 40), _expandedOpacity = new(0, 300, 34);

    private readonly Canvas _root = new() { Width = CanvasW, Height = CanvasH };
    private readonly Path _neckPath = new();
    private readonly Grid _card = new();
    private readonly ScaleTransform _cardScale = new(1, 1);
    private readonly RectangleGeometry _clip = new();
    private readonly Image _artBlur = new() { Stretch = Stretch.UniformToFill, Opacity = 0.5 };
    private readonly RadialGradientBrush _spec = new();
    private readonly Grid _compact = new();
    private readonly Grid _expanded = new();
    private readonly Border _compactArt = new();
    private readonly Border _expandedArt = new();
    private readonly TextBlock _compactTitle = new();
    private readonly TextBlock _title = new();
    private readonly TextBlock _artist = new();
    private readonly Border _progressFill = new();
    private readonly Border _progressTrack = new();
    private readonly Button _play, _prev, _next, _mute;
    private readonly Slider _volume = new();
    private readonly Rectangle[] _eq = new Rectangle[4];

    private State _state = State.Hidden;
    private bool _detached;
    private bool _dragging, _pressed, _syncingVolume;
    private Point _pressCursor;           // physical px
    private Point _pressWindow;           // physical px
    private Point _pressOffset;           // DIP (tx, ty at press)
    private Point _baseScreen;            // physical px: where the neck is rooted on the taskbar
    private double _winX, _winY, _scale = 1;
    private IntPtr _hwnd;
    private TimeSpan _lastRender;
    private bool _animating;
    private readonly DispatcherTimer _collapseTimer = new();
    private int _collapseStep;
    private string _trackKey = "";
    private DateTime _lastPlaying = DateTime.MinValue;
    private bool _wasPlaying;

    public MusicIsland()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        Width = CanvasW;
        Height = CanvasH;
        Left = -32000;
        Top = -32000;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        Foreground = Brushes.White;

        _play = IconButton("", 34, 18);
        _prev = IconButton("", 30, 14);
        _next = IconButton("", 30, 14);
        _mute = IconButton("", 26, 13);
        _play.Click += (_, _) => Command("playpause");
        _prev.Click += (_, _) => Command("previous");
        _next.Click += (_, _) => Command("next");
        _mute.Click += (_, _) => { AudioVolume.SetMute(!AudioVolume.GetMute()); SyncVolume(); };

        BuildVisuals();
        Content = _root;

        _collapseTimer.Tick += (_, _) => CollapseStep();

        _card.MouseEnter += (_, _) => { if (!_detached && !_dragging) { _collapseTimer.Stop(); SetState(State.Expanded); } };
        _card.MouseLeave += (_, _) => { if (!_detached && !_dragging) ScheduleCollapse(900); };
        _card.MouseMove += OnCardMouseMove;
        _card.PreviewMouseLeftButtonDown += OnPress;
        _card.PreviewMouseLeftButtonUp += OnRelease;
        _card.LostMouseCapture += (_, _) => { if (_pressed) EndDrag(); };
    }

    // ---------------------------------------------------------------- visuals

    private void BuildVisuals()
    {
        var neckBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        neckBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0xD8, 0x3A, 0x3C, 0x4A), 0));
        neckBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0xA0, 0x52, 0x56, 0x68), 0.6));
        neckBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x70, 0x9C, 0xC3, 0xFF), 1));
        _neckPath.Fill = neckBrush;
        _neckPath.IsHitTestVisible = false;
        _root.Children.Add(_neckPath);

        _card.RenderTransform = _cardScale;
        _card.Clip = _clip;
        // Glass body: dark base + white gradient + blurred album art tint.
        var body = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xA8, 0x16, 0x18, 0x22)),
        };
        _card.Children.Add(body);

        _artBlur.Effect = new BlurEffect { Radius = 34, KernelType = KernelType.Gaussian };
        _artBlur.Margin = new Thickness(-40);
        _card.Children.Add(_artBlur);

        var sheen = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x48, 255, 255, 255), 0));
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x10, 255, 255, 255), 0.4));
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x06, 255, 255, 255), 0.7));
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x18, 255, 255, 255), 1));
        _card.Children.Add(new Rectangle { Fill = sheen, IsHitTestVisible = false });

        _spec.RadiusX = 0.45;
        _spec.RadiusY = 0.9;
        _spec.Center = _spec.GradientOrigin = new Point(0.5, -0.2);
        _spec.GradientStops.Add(new GradientStop(Color.FromArgb(0x38, 255, 255, 255), 0));
        _spec.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 255, 255, 255), 1));
        _card.Children.Add(new Rectangle { Fill = _spec, IsHitTestVisible = false });

        BuildCompact();
        BuildExpanded();
        _card.Children.Add(_compact);
        _card.Children.Add(_expanded);

        // Specular rim on top of everything.
        var rim = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(0xC0, 255, 255, 255), 0));
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(0x20, 255, 255, 255), 0.5));
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(0x50, 255, 255, 255), 1));
        _rim = new Border { BorderBrush = rim, BorderThickness = new Thickness(1), IsHitTestVisible = false };
        _card.Children.Add(_rim);

        // Hit area so the thin nub is easy to hover. Alpha 1 counts as a hit.
        _card.Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        _root.Children.Add(_card);
    }

    private Border _rim = null!;

    private void BuildCompact()
    {
        _compact.Margin = new Thickness(7, 6, 12, 6);
        _compact.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _compact.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _compact.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _compactArt.Width = _compactArt.Height = 30;
        _compactArt.CornerRadius = new CornerRadius(9);
        _compactArt.Background = new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255));
        _compact.Children.Add(_compactArt);

        _compactTitle.FontSize = 13;
        _compactTitle.FontWeight = FontWeights.SemiBold;
        _compactTitle.VerticalAlignment = VerticalAlignment.Center;
        _compactTitle.Margin = new Thickness(10, 0, 10, 0);
        _compactTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(_compactTitle, 1);
        _compact.Children.Add(_compactTitle);

        var eq = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Height = 16 };
        for (int i = 0; i < _eq.Length; i++)
        {
            _eq[i] = new Rectangle
            {
                Width = 3, Height = 16, RadiusX = 1.5, RadiusY = 1.5, Margin = new Thickness(1.5, 0, 1.5, 0),
                Fill = new LinearGradientBrush(Color.FromRgb(0x9C, 0xC3, 0xFF), Color.FromRgb(0xC3, 0x9C, 0xFF), 90),
                RenderTransformOrigin = new Point(0.5, 1), RenderTransform = new ScaleTransform(1, 0.3),
            };
            eq.Children.Add(_eq[i]);
        }
        Grid.SetColumn(eq, 2);
        _compact.Children.Add(eq);
    }

    private void BuildExpanded()
    {
        _expanded.Margin = new Thickness(14);
        _expanded.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
        _expanded.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _expandedArt.Width = _expandedArt.Height = 100;
        _expandedArt.CornerRadius = new CornerRadius(16);
        _expandedArt.Background = new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255));
        _expandedArt.VerticalAlignment = VerticalAlignment.Top;
        _expandedArt.Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 3, Opacity = 0.4 };
        _expanded.Children.Add(_expandedArt);

        var right = new StackPanel { Margin = new Thickness(14, 0, 0, 0) };
        Grid.SetColumn(right, 1);
        _expanded.Children.Add(right);

        _title.FontSize = 15;
        _title.FontWeight = FontWeights.SemiBold;
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        right.Children.Add(_title);

        _artist.FontSize = 12;
        _artist.Foreground = new SolidColorBrush(Color.FromArgb(0xB8, 255, 255, 255));
        _artist.TextTrimming = TextTrimming.CharacterEllipsis;
        _artist.Margin = new Thickness(0, 1, 0, 8);
        right.Children.Add(_artist);

        _progressTrack.Height = 3;
        _progressTrack.CornerRadius = new CornerRadius(1.5);
        _progressTrack.Background = new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255));
        _progressFill.HorizontalAlignment = HorizontalAlignment.Left;
        _progressFill.CornerRadius = new CornerRadius(1.5);
        _progressFill.Background = Brushes.White;
        _progressFill.Width = 0;
        _progressTrack.Child = _progressFill;
        _progressTrack.SizeChanged += (_, e) =>
        {
            _progressFill.BeginAnimation(WidthProperty, null);
            _progressFill.Width = e.NewSize.Width * _progress;
        };
        right.Children.Add(_progressTrack);

        var controls = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(-6, 6, 0, 2) };
        controls.Children.Add(_prev);
        controls.Children.Add(_play);
        controls.Children.Add(_next);
        right.Children.Add(controls);

        var volumeRow = new DockPanel { LastChildFill = true, Margin = new Thickness(-4, 0, 0, 0) };
        DockPanel.SetDock(_mute, Dock.Left);
        volumeRow.Children.Add(_mute);
        _volume.Minimum = 0;
        _volume.Maximum = 100;
        _volume.VerticalAlignment = VerticalAlignment.Center;
        _volume.Margin = new Thickness(4, 0, 2, 0);
        _volume.Template = SliderTemplate();
        _volume.IsMoveToPointEnabled = true;
        _volume.ValueChanged += (_, e) =>
        {
            if (_syncingVolume) return;
            AudioVolume.Set((float)(e.NewValue / 100));
            UpdateMuteGlyph();
        };
        volumeRow.Children.Add(_volume);
        right.Children.Add(volumeRow);
    }

    private static Button IconButton(string glyph, double size, double fontSize)
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border), "b");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(size / 2));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(UIElement.RenderTransformOriginProperty, new Point(0.5, 0.5));
        border.SetValue(UIElement.RenderTransformProperty, new ScaleTransform(1, 1));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        template.VisualTree = border;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x26, 255, 255, 255)), "b"));
        var press = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        press.Setters.Add(new Setter(UIElement.RenderTransformProperty, new ScaleTransform(0.9, 0.9), "b"));
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.35));
        template.Triggers.Add(hover);
        template.Triggers.Add(press);
        template.Triggers.Add(disabled);

        return new Button
        {
            Template = template,
            Width = size,
            Height = size,
            Content = new TextBlock { Text = glyph, FontFamily = Icons, FontSize = fontSize, Foreground = Brushes.White },
            Cursor = Cursors.Hand,
            Focusable = false,
        };
    }

    private static ControlTemplate SliderTemplate()
    {
        // Thin liquid track with a filled part and a glassy round thumb.
        const string xaml = @"
<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                 xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Slider'>
  <Grid Height='20' Background='#01000000'>
    <Border Height='4' CornerRadius='2' Background='#33FFFFFF' VerticalAlignment='Center'/>
    <Track x:Name='PART_Track' VerticalAlignment='Center'>
      <Track.DecreaseRepeatButton>
        <RepeatButton Command='Slider.DecreaseLarge' Focusable='False'>
          <RepeatButton.Template>
            <ControlTemplate TargetType='RepeatButton'>
              <Border Height='4' CornerRadius='2'>
                <Border.Background>
                  <LinearGradientBrush StartPoint='0,0' EndPoint='1,0'>
                    <GradientStop Color='#9CC3FF' Offset='0'/>
                    <GradientStop Color='#FFFFFF' Offset='1'/>
                  </LinearGradientBrush>
                </Border.Background>
              </Border>
            </ControlTemplate>
          </RepeatButton.Template>
        </RepeatButton>
      </Track.DecreaseRepeatButton>
      <Track.IncreaseRepeatButton>
        <RepeatButton Command='Slider.IncreaseLarge' Focusable='False'>
          <RepeatButton.Template>
            <ControlTemplate TargetType='RepeatButton'><Border Background='Transparent'/></ControlTemplate>
          </RepeatButton.Template>
        </RepeatButton>
      </Track.IncreaseRepeatButton>
      <Track.Thumb>
        <Thumb Focusable='False'>
          <Thumb.Template>
            <ControlTemplate TargetType='Thumb'>
              <Ellipse x:Name='e' Width='14' Height='14' Fill='#F2FFFFFF' Stroke='#80FFFFFF' StrokeThickness='1'>
                <Ellipse.Effect><DropShadowEffect BlurRadius='6' ShadowDepth='1' Opacity='0.4'/></Ellipse.Effect>
              </Ellipse>
              <ControlTemplate.Triggers>
                <Trigger Property='IsDragging' Value='True'>
                  <Setter TargetName='e' Property='Width' Value='18'/>
                  <Setter TargetName='e' Property='Height' Value='18'/>
                </Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
          </Thumb.Template>
        </Thumb>
      </Track.Thumb>
    </Track>
  </Grid>
</ControlTemplate>";
        return (ControlTemplate)System.Windows.Markup.XamlReader.Parse(xaml);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        var ex = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE));
    }

    // ---------------------------------------------------------------- data

    public void Update(MediaInfo m)
    {
        var now = DateTime.UtcNow;
        if (m.Playing) _lastPlaying = now;
        bool recent = m.Active && (m.Playing || (now - _lastPlaying).TotalSeconds < 15);
        bool show = m.Active && (recent || _detached);

        if (!show)
        {
            if (_state != State.Hidden) SetState(State.Hidden);
            _wasPlaying = false;
            return;
        }

        _title.Text = string.IsNullOrEmpty(m.Title) ? "Unknown title" : m.Title;
        _compactTitle.Text = _title.Text;
        _artist.Text = string.Join(" — ", new[] { m.Artist, m.Album }.Where(s => !string.IsNullOrEmpty(s)));
        ((TextBlock)_play.Content).Text = m.Playing ? "" : "";
        _next.IsEnabled = m.CanNext;
        _prev.IsEnabled = m.CanPrevious;
        SetProgress(m.Duration > 0 ? m.Position / m.Duration : 0);
        SetEqualizer(m.Playing);
        if (!_volume.IsMouseCaptureWithin) SyncVolume();

        if (m.TrackKey != _trackKey)
        {
            _trackKey = m.TrackKey;
            SetArt(m.Thumbnail);
            if (_state == State.Nub) Pop(); // new song: swell up for a moment
        }

        if (_state == State.Hidden || (!_wasPlaying && m.Playing && _state == State.Nub))
        {
            Appear();
        }
        _wasPlaying = m.Playing;

        if (!_detached && !_dragging) PlaceDocked();
    }

    private void SetArt(byte[]? bytes)
    {
        ImageSource? img = null;
        if (bytes != null)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 220;
                bmp.StreamSource = new MemoryStream(bytes);
                bmp.EndInit();
                bmp.Freeze();
                img = bmp;
            }
            catch { }
        }
        var brush = img == null ? (Brush)new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255)) : new ImageBrush(img) { Stretch = Stretch.UniformToFill };
        _compactArt.Background = brush;
        _expandedArt.Background = brush;
        _artBlur.Source = img;
    }

    private double _progress;

    private void SetProgress(double fraction)
    {
        _progress = Math.Clamp(fraction, 0, 1);
        double width = Math.Max(0, _progressTrack.ActualWidth) * _progress;
        _progressFill.BeginAnimation(WidthProperty, new DoubleAnimation(width, TimeSpan.FromSeconds(1.4)));
    }

    private void SetEqualizer(bool playing)
    {
        double[] durations = { 0.42, 0.31, 0.53, 0.37 };
        for (int i = 0; i < _eq.Length; i++)
        {
            var scale = (ScaleTransform)_eq[i].RenderTransform;
            if (playing)
            {
                if (scale.HasAnimatedProperties) continue;
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.25, 1, TimeSpan.FromSeconds(durations[i]))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                });
            }
            else
            {
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleY = 0.3;
            }
        }
    }

    private void SyncVolume()
    {
        float v = AudioVolume.Get();
        _syncingVolume = true;
        _volume.IsEnabled = v >= 0;
        if (v >= 0) _volume.Value = Math.Round(v * 100);
        _syncingVolume = false;
        UpdateMuteGlyph();
    }

    private void UpdateMuteGlyph()
    {
        bool muted = AudioVolume.GetMute() || _volume.Value <= 0;
        ((TextBlock)_mute.Content).Text = muted ? "" : _volume.Value < 34 ? "" : _volume.Value < 67 ? "" : "";
    }

    private void Command(string action)
    {
        _ = App.Media.CommandAsync(action).ContinueWith(_ => Dispatcher.InvokeAsync(App.PushMediaSoon));
    }

    // ---------------------------------------------------------------- states

    private void Appear()
    {
        if (!IsVisible)
        {
            _w.Snap(20); _h.Snap(4); _r.Snap(2); _gap.Snap(0); _alpha.Snap(0); _neck.Snap(0);
            _tx.Snap(0); _ty.Snap(0);
            PlaceDocked();
            Show();
        }
        Pop();
    }

    /// <summary>Swell to the pill for a few seconds, then sink back to the nub.</summary>
    private void Pop()
    {
        if (_detached) { SetState(State.Expanded); return; }
        if (_card.IsMouseOver) { SetState(State.Expanded); return; }
        SetState(State.Compact);
        _sy.V += 2.5; // a little jiggle
        _collapseStep = 1;
        _collapseTimer.Interval = TimeSpan.FromSeconds(4);
        _collapseTimer.Start();
    }

    private void ScheduleCollapse(int ms)
    {
        _collapseStep = 0;
        _collapseTimer.Interval = TimeSpan.FromMilliseconds(ms);
        _collapseTimer.Start();
    }

    private void CollapseStep()
    {
        _collapseTimer.Stop();
        if (_detached || _dragging || _card.IsMouseOver || _state == State.Hidden) return;
        if (_collapseStep == 0)
        {
            SetState(State.Compact);
            _collapseStep = 1;
            _collapseTimer.Interval = TimeSpan.FromSeconds(3);
            _collapseTimer.Start();
        }
        else
        {
            SetState(State.Nub);
        }
    }

    private void SetState(State state)
    {
        if (state == _state && state != State.Hidden) return;
        _state = state;
        switch (state)
        {
            case State.Hidden:
                _w.Target = 20; _h.Target = 4; _r.Target = 2; _gap.Target = 0; _alpha.Target = 0; _neck.Target = 0;
                _compactOpacity.Target = 0; _expandedOpacity.Target = 0;
                _detached = false;
                break;
            case State.Nub:
                _w.Target = 96; _h.Target = 7; _r.Target = 3.5; _gap.Target = 1; _alpha.Target = 1; _neck.Target = 0;
                _compactOpacity.Target = 0; _expandedOpacity.Target = 0;
                break;
            case State.Compact:
                _w.Target = 260; _h.Target = 44; _r.Target = 22; _gap.Target = 12; _alpha.Target = 1; _neck.Target = _detached ? 0 : 1;
                _compactOpacity.Target = 1; _expandedOpacity.Target = 0;
                break;
            case State.Expanded:
                _w.Target = 372; _h.Target = 160; _r.Target = 28; _gap.Target = 14; _alpha.Target = 1; _neck.Target = _detached ? 0 : 1;
                _compactOpacity.Target = 0; _expandedOpacity.Target = 1;
                SyncVolume();
                break;
        }
        Kick();
    }

    // ---------------------------------------------------------------- placement

    private bool DockPosition(out double x, out double y, out double scale)
    {
        x = y = 0;
        scale = 1;
        var tray = Native.FindWindow("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero || !Native.GetWindowRect(tray, out var r)) return false;
        scale = TaskbarShapes.Scale(tray);
        x = r.Left + (r.Width - CanvasW * scale) / 2;
        y = r.Top - CanvasH * scale;
        return true;
    }

    private void PlaceDocked()
    {
        if (!DockPosition(out var x, out var y, out var scale)) return;
        _scale = scale;
        _baseScreen = new Point(x + CanvasW / 2 * scale, y + CanvasH * scale);
        MoveWindow(x, y);
        bool fullscreen = TaskbarEngine.FullscreenMonitor() != IntPtr.Zero &&
                          TaskbarEngine.FullscreenMonitor() == Native.MonitorFromWindow(Native.FindWindow("Shell_TrayWnd", null), Native.MONITOR_DEFAULTTONEAREST);
        Visibility = fullscreen ? Visibility.Hidden : Visibility.Visible;
    }

    private void MoveWindow(double x, double y)
    {
        _winX = x;
        _winY = y;
        if (_hwnd == IntPtr.Zero) return;
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, (int)Math.Round(x), (int)Math.Round(y),
            (int)Math.Round(CanvasW * _scale), (int)Math.Round(CanvasH * _scale), Native.SWP_NOACTIVATE);
    }

    // ---------------------------------------------------------------- dragging

    private static bool IsInteractive(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is ButtonBase || d is Slider || d is Thumb) return true;
            d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    private static Point CursorPhysical()
    {
        var p = System.Windows.Forms.Cursor.Position;
        return new Point(p.X, p.Y);
    }

    private void OnPress(object sender, MouseButtonEventArgs e)
    {
        if (IsInteractive(e.OriginalSource as DependencyObject)) return;
        _pressed = true;
        _dragging = false;
        _pressCursor = CursorPhysical();
        _pressWindow = new Point(_winX, _winY);
        _pressOffset = new Point(_tx.X, _ty.X);
        _card.CaptureMouse();
        e.Handled = true;
    }

    private void OnCardMouseMove(object sender, MouseEventArgs e)
    {
        // Specular highlight follows the pointer across the glass.
        var pos = e.GetPosition(_card);
        if (_card.ActualWidth > 0 && _card.ActualHeight > 0)
        {
            var c = new Point(pos.X / _card.ActualWidth, pos.Y / _card.ActualHeight - 0.35);
            _spec.Center = _spec.GradientOrigin = c;
        }

        if (!_pressed) return;
        var cursor = CursorPhysical();
        double dx = (cursor.X - _pressCursor.X) / _scale, dy = (cursor.Y - _pressCursor.Y) / _scale;
        if (!_dragging)
        {
            if (Math.Abs(dx) + Math.Abs(dy) < 5) return;
            _dragging = true;
            _collapseTimer.Stop();
            if (_state != State.Expanded && _state != State.Compact) SetState(State.Compact);
        }

        if (_detached)
        {
            MoveWindow(_pressWindow.X + (cursor.X - _pressCursor.X), _pressWindow.Y + (cursor.Y - _pressCursor.Y));
            Kick();
            return;
        }

        // Docked: rubber-band away from the taskbar while the goo neck stretches.
        double rx = _pressOffset.X + dx, ry = _pressOffset.Y + dy;
        double d = Math.Sqrt(rx * rx + ry * ry);
        double resist = 1 / (1 + d / 260);
        _tx.Snap(rx * resist);
        _ty.Snap(Math.Min(ry * resist, 6));
        _sx.Target = 1 - Math.Min(0.12, d / 1100);
        _sy.Target = 1 + Math.Min(0.14, d / 900);
        Kick();

        if (d * resist > DetachDistance * 0.62 || d > DetachDistance * 1.6) Detach(cursor);
    }

    private void OnRelease(object sender, MouseButtonEventArgs e)
    {
        if (!_pressed) return;
        bool wasDrag = _dragging;
        EndDrag();
        if (!wasDrag && _state is State.Nub or State.Compact) SetState(State.Expanded);
        e.Handled = true;
    }

    private void EndDrag()
    {
        bool wasDrag = _dragging;
        _pressed = false;
        _dragging = false;
        if (_card.IsMouseCaptured) _card.ReleaseMouseCapture();
        if (!wasDrag) return;

        _sx.Target = 1;
        _sy.Target = 1;
        if (_detached)
        {
            if (NearDock()) Redock();
        }
        else
        {
            // Spring back into the taskbar with a wobble.
            _tx.Target = 0;
            _ty.Target = 0;
            if (!_card.IsMouseOver) ScheduleCollapse(900);
        }
        Kick();
    }

    /// <summary>The neck snaps: the island becomes a floating mini player.</summary>
    private void Detach(Point cursor)
    {
        _detached = true;
        _collapseTimer.Stop();
        // Move the window under the card so the card does not jump, and keep dragging the window.
        MoveWindow(_winX + _tx.X * _scale, _winY + _ty.X * _scale);
        _tx.Snap(0);
        _ty.Snap(0);
        _pressWindow = new Point(_winX, _winY);
        _pressCursor = cursor;
        _neck.Target = 0;
        _neck.V = -8; // snap back fast
        _sx.Target = 1;
        _sy.Target = 1;
        _sx.V = 3.5;  // wobble from the release of tension
        _sy.V = -3.5;
        SetState(State.Expanded);
        Kick();
    }

    private bool NearDock()
    {
        if (!DockPosition(out var x, out var y, out _)) return false;
        double ddx = (_winX - x) / _scale, ddy = (_winY - y) / _scale;
        return Math.Abs(ddx) < 140 && ddy > -110;
    }

    private void Redock()
    {
        if (!DockPosition(out var x, out var y, out var scale)) return;
        _detached = false;
        // Keep the card where it is visually, then let the springs pull it home.
        _tx.Snap((_winX - x) / scale);
        _ty.Snap((_winY - y) / scale);
        _tx.Target = 0;
        _ty.Target = 0;
        _scale = scale;
        _baseScreen = new Point(x + CanvasW / 2 * scale, y + CanvasH * scale);
        MoveWindow(x, y);
        _neck.Target = 1;
        _sy.V = 3;
        SetState(_card.IsMouseOver ? State.Expanded : State.Compact);
        if (!_card.IsMouseOver) ScheduleCollapse(1500);
        Kick();
    }

    // ---------------------------------------------------------------- render loop

    private void Kick()
    {
        if (_animating) return;
        _animating = true;
        _lastRender = TimeSpan.Zero;
        CompositionTarget.Rendering += OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var t = ((RenderingEventArgs)e).RenderingTime;
        double dt = _lastRender == TimeSpan.Zero ? 1 / 60.0 : Math.Clamp((t - _lastRender).TotalSeconds, 0, 1 / 30.0);
        if (t == _lastRender) return;
        _lastRender = t;

        bool moving = false;
        foreach (var s in new[] { _w, _h, _r, _tx, _ty, _gap, _sx, _sy, _neck, _alpha, _compactOpacity, _expandedOpacity })
            moving |= s.Step(dt);

        Layout();

        if (!moving && !_dragging)
        {
            CompositionTarget.Rendering -= OnRendering;
            _animating = false;
            if (_state == State.Hidden && IsVisible) Hide();
        }
    }

    private void Layout()
    {
        double w = Math.Max(4, _w.X), h = Math.Max(2, _h.X), r = Math.Clamp(_r.X, 0, Math.Min(w, h) / 2);
        double left = (CanvasW - w) / 2 + _tx.X;
        double top = CanvasH - Math.Max(0, _gap.X) - h + _ty.X;

        _card.Width = w;
        _card.Height = h;
        Canvas.SetLeft(_card, left);
        Canvas.SetTop(_card, top);
        _clip.Rect = new Rect(0, 0, w, h);
        _clip.RadiusX = _clip.RadiusY = r;
        _rim.CornerRadius = new CornerRadius(r);
        _cardScale.ScaleX = _sx.X;
        _cardScale.ScaleY = _sy.X;
        _cardScale.CenterX = w / 2;
        _cardScale.CenterY = _detached ? h / 2 : h;
        _card.Opacity = Math.Clamp(_alpha.X, 0, 1);

        // Nub glows like a light strip on the taskbar edge.
        var effect = h < 12 ? _nubGlow : _cardShadow;
        if (!ReferenceEquals(_card.Effect, effect)) _card.Effect = effect;

        SetPanelOpacity(_compact, _compactOpacity.X);
        SetPanelOpacity(_expanded, _expandedOpacity.X);

        UpdateNeck(left, top, w, h);
    }

    private readonly DropShadowEffect _cardShadow = new() { BlurRadius = 22, ShadowDepth = 4, Opacity = 0.35, Color = Colors.Black, Direction = 270 };
    private readonly DropShadowEffect _nubGlow = new() { BlurRadius = 14, ShadowDepth = 0, Opacity = 0.9, Color = Color.FromRgb(0x9C, 0xC3, 0xFF) };

    private static void SetPanelOpacity(FrameworkElement panel, double opacity)
    {
        panel.Opacity = Math.Clamp(opacity, 0, 1);
        panel.IsHitTestVisible = opacity > 0.5;
        panel.Visibility = opacity < 0.02 ? Visibility.Hidden : Visibility.Visible;
    }

    /// <summary>Gooey hourglass between the taskbar and the card. Pinches thinner as it stretches.</summary>
    private void UpdateNeck(double left, double top, double w, double h)
    {
        double k = Math.Clamp(_neck.X, 0, 1.2);
        if (k < 0.02 || h < 12)
        {
            _neckPath.Data = null;
            return;
        }

        // Base point on the taskbar edge, in canvas DIPs (fixed on screen even while detaching).
        double bx = (_baseScreen.X - _winX) / _scale, by = (_baseScreen.Y - _winY) / _scale;
        // Tip: bottom centre of the card (account for its stretch scale).
        double cx = left + w / 2, cy = top + h - Math.Min(_r.X, 10) * 0.3; // just inside the bottom edge

        // While retracting, the tip slides back down toward the base.
        cx = bx + (cx - bx) * Math.Min(1, k);
        cy = by + (cy - by) * Math.Min(1, k);

        double dist = Math.Sqrt((cx - bx) * (cx - bx) + (cy - by) * (cy - by));
        // A thin liquid bridge: wide where it meets each surface, pinched in the middle.
        double baseHalf = 30 * k, tipHalf = Math.Min(w * 0.14, 34) * k;
        double pinch = Math.Max(1.2, (9 - dist * 0.07) * k);
        double mx = (bx + cx) / 2, my = (by + cy) / 2;

        var fig = new PathFigure { StartPoint = new Point(bx - baseHalf, by + 2), IsClosed = true };
        fig.Segments.Add(new QuadraticBezierSegment(new Point(mx - pinch, my), new Point(cx - tipHalf, cy), true));
        fig.Segments.Add(new LineSegment(new Point(cx + tipHalf, cy), true));
        fig.Segments.Add(new QuadraticBezierSegment(new Point(mx + pinch, my), new Point(bx + baseHalf, by + 2), true));
        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        _neckPath.Data = geo;
        _neckPath.Opacity = Math.Clamp(_alpha.X * k, 0, 1);
    }

    /// <summary>Show the island with a fake track (Settings → Preview).</summary>
    public void Preview()
    {
        Update(new MediaInfo(true, "Liquid Dreams", "LiquidBar", "Preview", true, true, true, 74, 212, null, null, "preview"));
        SetState(State.Expanded);
    }

    /// <summary>Debug only: render poses to PNG files so the look can be checked headlessly.</summary>
    public async System.Threading.Tasks.Task DebugSnapshotsAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        async System.Threading.Tasks.Task Shot(string name)
        {
            await System.Threading.Tasks.Task.Delay(1600);
            var bmp = new RenderTargetBitmap((int)CanvasW * 2, (int)CanvasH * 2, 192, 192, PixelFormats.Pbgra32);
            var bg = new DrawingVisual();
            using (var dc = bg.RenderOpen())
            {
                var wall = new LinearGradientBrush(Color.FromRgb(0x3A, 0x2A, 0x6E), Color.FromRgb(0xE0, 0x6A, 0x5A), 30);
                dc.DrawRectangle(wall, null, new Rect(0, 0, CanvasW, CanvasH));
            }
            bmp.Render(bg);
            bmp.Render(_root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(System.IO.Path.Combine(folder, name + ".png"));
            enc.Save(fs);
        }

        Update(new MediaInfo(true, "Liquid Dreams", "LiquidBar", "Preview", true, true, true, 74, 212, null, null, "preview"));
        _collapseTimer.Stop();
        await Shot("1-compact");
        SetState(State.Nub);
        await Shot("2-nub");
        _collapseTimer.Stop();
        SetState(State.Expanded);
        await Shot("3-expanded");
        _collapseTimer.Stop();
        // Mid-pull: stretched neck.
        _tx.Snap(30); _ty.Snap(-70); _sx.Target = 0.94; _sy.Target = 1.08; Kick();
        await Shot("4-pulling");
        _tx.Target = 0; _ty.Target = 0; _sx.Target = 1; _sy.Target = 1; Kick();
    }

    public void Shutdown()
    {
        _collapseTimer.Stop();
        if (_animating) CompositionTarget.Rendering -= OnRendering;
        Close();
    }
}
