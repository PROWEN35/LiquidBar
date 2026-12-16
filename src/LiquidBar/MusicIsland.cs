using System;
using System.Collections.Generic;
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
/// It rests as a glowing nub on the taskbar edge, swells into a pill, and morphs into a
/// full player (with volume) on hover. Drag it away and a sticky thread (StickyStrand) strings out until it
/// snaps, leaving a floating mini player; drop it near the taskbar and it merges back.
///
/// Look: real blur of whatever is behind (DWM blur clipped to the island shape every
/// frame), tinted with colours pulled from the album art, with a refraction rim that is
/// white on top and album-coloured underneath. All motion is spring physics.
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

    private const double CanvasW = 720, CanvasH = 560;   // room for the card to travel while the goo strings out
    private const double DetachDistance = 120;
    private const double RestNeck = 0.5; // subtle drip at rest; full neck only while pulling
    private static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly FontFamily Display = new("Segoe UI Variable Display, Segoe UI");
    private static readonly FontFamily Text = new("Segoe UI Variable Text, Segoe UI");
    private static readonly IEasingFunction EaseOut = new QuinticEase { EasingMode = EasingMode.EaseOut };

    // Expanded / compact / nub sizes.
    // The full player, drawn at 74% so it sits neatly on the taskbar.
    private const double ExpScale = 0.74;
    private const double ExpW = 392 * ExpScale, ExpH = 168 * ExpScale, ExpR = 30 * ExpScale;
    private const double CmpW = 290, CmpR = 20;
    private double _barH = 48;
    /// <summary>Compact (docked) height: fits inside the taskbar with a small margin.</summary>
    private double CmpH => Math.Clamp(_barH - 8, 30, 50);
    private const double NubW = 112, NubH = 7, NubR = 3.5;

    // Shape springs: width and height use different stiffness so the morph "blobs".
    private readonly Spring _w = new(60, 280, 22), _h = new(6, 180, 17), _r = new(3, 240, 24);
    private readonly Spring _tx = new(0, 240, 14), _ty = new(0, 240, 14), _gap = new(0, 200, 20);
    private readonly Spring _sx = new(1, 300, 12), _sy = new(1, 300, 12);
    private readonly Spring _neck = new(0, 160, 18), _alpha = new(0, 140, 22);
    private readonly Spring _lift = new(0, 200, 22);

    private IslandShadow? _shadow;
    private readonly Ellipse _seekKnob = new();
    private bool _scrubbing;

    // Audio-reactive state.
    private bool _metering, _meterOk;
    private TimeSpan _lastMeter;
    private readonly double[] _bars = new double[4];
    private readonly Queue<double> _history = new();
    private double _energyAvg, _glowLevel;
    private DateTime _lastBeat = DateTime.MinValue;
    private readonly Spring _compactOpacity = new(0, 420, 42), _expandedOpacity = new(0, 260, 30);

    private readonly Canvas _root = new() { Width = CanvasW, Height = CanvasH };
    private readonly Path _neckPath = new() { IsHitTestVisible = false };
    private readonly Path _shinePath = new() { IsHitTestVisible = false, Fill = new SolidColorBrush(Color.FromArgb(0xE6, 255, 255, 255)) };
    private readonly Path _outlinePath = new() { IsHitTestVisible = false };   // cartoon outline behind cloud puffs
    private Brush? _waterFill, _waterRim;

    // Liquid Glass: GPU shader lensing the real desktop behind the window.
    private Image? _glassImg;
    private GlassEffect? _glass;
    private BackdropCapture? _capture;
    private WriteableBitmap? _backdrop, _frost;
    private PullLook _glassLook = PullLook.Water;
    private double _lookOnCard;
    private bool _haveBackdrop;
    private readonly List<StickyStrand.GlassBlob> _blobs = new();
    private readonly List<StickyStrand.GlassCap> _caps = new();
    private PullLook? _look;
    private readonly Grid _card = new();
    private readonly ScaleTransform _cardScale = new(1, 1);
    private readonly RectangleGeometry _clip = new();
    private readonly Image _artBlur = new() { Stretch = Stretch.UniformToFill, Opacity = 0.28 };
    private readonly RadialGradientBrush _spec = new();
    private readonly Border _rim = new() { IsHitTestVisible = false };
    private readonly Border _innerRim = new() { IsHitTestVisible = false, Margin = new Thickness(1) };

    private readonly Grid _compact = new();
    private readonly Grid _expanded = new();
    private readonly TranslateTransform _compactShift = new();
    private readonly TranslateTransform _expandedShift = new();
    private readonly BlurEffect _compactBlur = new() { Radius = 0 };
    private readonly BlurEffect _expandedBlur = new() { Radius = 0 };
    private readonly Border _compactArt = new();
    private readonly Border _expandedArt = new();
    private readonly TextBlock _compactTitle = new();
    private readonly TextBlock _compactArtist = new();
    private readonly TextBlock _title = new();
    private readonly TextBlock _artist = new();
    private readonly Border _progressTrack = new();
    private readonly Border _progressFill = new();
    private readonly TextBlock _elapsed = new();
    private readonly TextBlock _total = new();
    private readonly Border _play, _prev, _next, _mute;
    private readonly Path _playIcon = new();
    private readonly TextBlock _muteGlyph = new();
    private readonly Slider _volume = new();
    private readonly Rectangle[] _eq = new Rectangle[4];

    // Theme (animated when the album changes).
    private Color _accent = AlbumColors.Fallback;
    private readonly SolidColorBrush _accentBrush = new(AlbumColors.Fallback);
    private readonly GradientStop _tintA = new(), _tintB = new(), _rimBottom = new(), _neckTop = new(), _neckBottom = new();
    private readonly GradientStop _artPhA = new(), _artPhB = new(), _fillA = new();
    private readonly DropShadowEffect _nubGlow = new() { BlurRadius = 16, ShadowDepth = 0, Opacity = 0.95, Color = AlbumColors.Fallback };

    private State _state = State.Hidden;
    private bool _detached;
    private bool _dragging, _pressed, _syncingVolume;
    private readonly StickyStrand _strand = new();
    private bool _rebasePending, _landArmed;
    private double _frameDt;
    private Point? _debugCursor;
    private Point _pressCursor, _pressWindow, _pressOffset, _baseScreen;
    private double _winX, _winY, _scale = 1;
    private IntPtr _hwnd;
    private TimeSpan _lastRender;
    private bool _animating;
    private readonly DispatcherTimer _collapseTimer = new();
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private int _collapseStep;
    private string _trackKey = "\0";
    private DateTime _lastPlaying = DateTime.MinValue;
    private bool _wasPlaying, _playing;
    private double _pos, _dur;
    private DateTime _posStamp = DateTime.UtcNow;
    private bool _blurOn;
    private string _regionKey = "";

    public MusicIsland()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = false;   // a normal window: apps you switch to go over it
        ResizeMode = ResizeMode.NoResize;
        Width = CanvasW;
        Height = CanvasH;
        Left = -32000;
        Top = -32000;
        FontFamily = Text;
        Foreground = Brushes.White;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);

        _prev = IconButton(Geometry.Parse("M 13.5,1 L 3.5,7 L 13.5,13 Z M 0,1 H 2.6 V 13 H 0 Z"), 36, () => Command("previous"));
        _next = IconButton(Geometry.Parse("M 0,1 L 10,7 L 0,13 Z M 10.9,1 H 13.5 V 13 H 10.9 Z"), 36, () => Command("next"));
        _play = PlayButton();
        _mute = GlyphButton(_muteGlyph, 28, () => { AudioVolume.SetMute(!AudioVolume.GetMute()); SyncVolume(); });

        ApplyTheme(AlbumColors.Fallback, animate: false);
        BuildVisuals();
        InitGlass();
        Content = _root;

        _collapseTimer.Tick += (_, _) => CollapseStep();
        _clock.Tick += (_, _) => TickProgress();

        _card.MouseEnter += (_, _) => { if (!_detached && !_dragging) { _collapseTimer.Stop(); SetState(State.Expanded); } };
        _card.MouseLeave += (_, _) => { if (!_detached && !_dragging) ScheduleCollapse(900); };
        _card.MouseMove += OnCardMouseMove;
        _card.PreviewMouseLeftButtonDown += OnPress;
        _card.PreviewMouseLeftButtonUp += OnRelease;
        _card.LostMouseCapture += (_, _) => { if (_pressed) EndDrag(); };
    }

    // ================================================================ visuals

    private void BuildVisuals()
    {
        var neckBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        neckBrush.GradientStops.Add(_neckTop);
        neckBrush.GradientStops.Add(_neckBottom);
        _neckPath.Fill = neckBrush;
        // Sticky water: a clear body whose edge catches the light (surface tension rim).
        var waterRim = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        waterRim.GradientStops.Add(new GradientStop(Color.FromArgb(0xC8, 255, 255, 255), 0));
        waterRim.GradientStops.Add(new GradientStop(Color.FromArgb(0x50, 0xD8, 0xEC, 0xFF), 0.55));
        waterRim.GradientStops.Add(new GradientStop(Color.FromArgb(0x90, 255, 255, 255), 1));
        _neckPath.StrokeLineJoin = PenLineJoin.Round;
        _waterFill = neckBrush;
        _waterRim = waterRim;
        _root.Children.Add(_outlinePath);
        _root.Children.Add(_neckPath);
        _root.Children.Add(_shinePath);

        _card.RenderTransform = _cardScale;
        _card.Clip = _clip;
        _card.Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)); // hit area for the thin nub

        // 1. A whisper of dark for legibility on bright backdrops.
        _card.Children.Add(new Rectangle { Fill = new SolidColorBrush(Color.FromArgb(0x30, 0x08, 0x0A, 0x10)) });

        // 2. Album-coloured tint: light accent top-left, deep accent bottom-right.
        var tint = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        tint.GradientStops.Add(_tintA);
        tint.GradientStops.Add(_tintB);
        _card.Children.Add(new Rectangle { Fill = tint });

        // 3. Blurred album art for texture.
        _artBlur.Effect = new BlurEffect { Radius = 40, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance };
        _artBlur.Margin = new Thickness(-50);
        _card.Children.Add(_artBlur);

        // 4. Liquid sheen: a bright cap on the top third.
        var sheen = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x3C, 255, 255, 255), 0));
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x12, 255, 255, 255), 0.32));
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 255, 255, 255), 0.55));
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x0C, 255, 255, 255), 1));
        _card.Children.Add(new Rectangle { Fill = sheen, IsHitTestVisible = false });

        // 5. Pointer-following specular light.
        _spec.RadiusX = 0.42;
        _spec.RadiusY = 0.95;
        _spec.Center = _spec.GradientOrigin = new Point(0.5, -0.3);
        _spec.GradientStops.Add(new GradientStop(Color.FromArgb(0x30, 255, 255, 255), 0));
        _spec.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 255, 255, 255), 1));
        _card.Children.Add(new Rectangle { Fill = _spec, IsHitTestVisible = false });

        BuildCompact();
        BuildExpanded();
        _card.Children.Add(_compact);
        _card.Children.Add(_expanded);

        // 6. Refraction rim: white on top, album colour underneath, plus an inner hairline.
        var rim = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(0xD8, 255, 255, 255), 0));
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(0x26, 255, 255, 255), 0.38));
        rim.GradientStops.Add(new GradientStop(Color.FromArgb(0x10, 255, 255, 255), 0.62));
        rim.GradientStops.Add(_rimBottom);
        _rim.BorderBrush = rim;
        _rim.BorderThickness = new Thickness(1.2);
        _card.Children.Add(_rim);

        var inner = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        inner.GradientStops.Add(new GradientStop(Color.FromArgb(0x38, 255, 255, 255), 0));
        inner.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 255, 255, 255), 0.25));
        _innerRim.BorderBrush = inner;
        _innerRim.BorderThickness = new Thickness(1);
        _card.Children.Add(_innerRim);

        _root.Children.Add(_card);
    }

    private void ArtPlaceholder(Border border, double size, double radius)
    {
        var ph = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        ph.GradientStops.Add(_artPhA);
        ph.GradientStops.Add(_artPhB);
        border.Width = size;
        border.Height = size;
        border.CornerRadius = new CornerRadius(radius);
        border.Background = ph;
        border.Tag = ph;
        border.BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255));
        border.BorderThickness = new Thickness(0.8);
        border.Child = new TextBlock
        {
            Text = "\uE8D6",
            FontFamily = Icons,
            FontSize = size * 0.36,
            Foreground = new SolidColorBrush(Color.FromArgb(0xD0, 255, 255, 255)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private void BuildCompact()
    {
        _compact.Margin = new Thickness(6, 5, 14, 5);
        _compact.RenderTransform = _compactShift;
        _compact.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _compact.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _compact.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        ArtPlaceholder(_compactArt, 30, 10);
        _compact.Children.Add(_compactArt);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(11, 0, 12, 0) };
        _compactTitle.FontFamily = Display;
        _compactTitle.FontSize = 13.5;
        _compactTitle.FontWeight = FontWeights.SemiBold;
        _compactTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        _compactArtist.FontSize = 11.5;
        _compactArtist.Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 255, 255, 255));
        _compactArtist.TextTrimming = TextTrimming.CharacterEllipsis;
        text.Children.Add(_compactTitle);
        text.Children.Add(_compactArtist);
        Grid.SetColumn(text, 1);
        _compact.Children.Add(text);

        var eq = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Height = 18 };
        for (int i = 0; i < _eq.Length; i++)
        {
            _eq[i] = new Rectangle
            {
                Width = 3.2, Height = 18, RadiusX = 1.6, RadiusY = 1.6, Margin = new Thickness(1.4, 0, 1.4, 0),
                Fill = _accentBrush,
                RenderTransformOrigin = new Point(0.5, 1), RenderTransform = new ScaleTransform(1, 0.3),
            };
            eq.Children.Add(_eq[i]);
        }
        Grid.SetColumn(eq, 2);
        _compact.Children.Add(eq);
    }

    private void BuildExpanded()
    {
        _expanded.Margin = new Thickness(16 * ExpScale);
        _expanded.RenderTransform = _expandedShift;
        _expanded.LayoutTransform = new ScaleTransform(ExpScale, ExpScale);
        _expanded.Width = 392 - 32;   // laid out at full size, then scaled down as a whole
        _expanded.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        _expanded.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        ArtPlaceholder(_expandedArt, 112, 20);
        _expandedArt.VerticalAlignment = VerticalAlignment.Center;
        _expandedArt.Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 5, Opacity = 0.45, Direction = 270 };
        _expanded.Children.Add(_expandedArt);

        var right = new Grid { Margin = new Thickness(16, 0, 0, 0) };
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumn(right, 1);
        _expanded.Children.Add(right);

        _title.FontFamily = Display;
        _title.FontSize = 17;
        _title.FontWeight = FontWeights.SemiBold;
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        right.Children.Add(_title);

        _artist.FontSize = 12.5;
        _artist.Foreground = new SolidColorBrush(Color.FromArgb(0xB8, 255, 255, 255));
        _artist.TextTrimming = TextTrimming.CharacterEllipsis;
        _artist.Margin = new Thickness(0, 1, 0, 0);
        Grid.SetRow(_artist, 1);
        right.Children.Add(_artist);

        // Progress with elapsed / total.
        var progress = new StackPanel();
        _progressTrack.Height = 4;
        _progressTrack.CornerRadius = new CornerRadius(2);
        _progressTrack.Background = new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255));
        var fill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        fill.GradientStops.Add(_fillA);
        fill.GradientStops.Add(new GradientStop(Colors.White, 1));
        _progressFill.Background = fill;
        _progressFill.CornerRadius = new CornerRadius(2);
        _progressFill.HorizontalAlignment = HorizontalAlignment.Left;
        _progressFill.Width = 0;
        _progressTrack.Child = _progressFill;
        _progressTrack.SizeChanged += (_, _) => TickProgress();
        _progressTrack.VerticalAlignment = VerticalAlignment.Center;

        // Seek: a taller invisible hit strip; the bar thickens and shows a knob on hover.
        var seek = new Grid { Height = 14, Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)), Tag = "interactive", Cursor = Cursors.Hand, Margin = new Thickness(0, -5, 0, -5) };
        _seekKnob.Width = _seekKnob.Height = 11;
        _seekKnob.Fill = Brushes.White;
        _seekKnob.HorizontalAlignment = HorizontalAlignment.Left;
        _seekKnob.VerticalAlignment = VerticalAlignment.Center;
        _seekKnob.Opacity = 0;
        _seekKnob.IsHitTestVisible = false;
        _seekKnob.Effect = new DropShadowEffect { BlurRadius = 5, ShadowDepth = 1, Opacity = 0.4, Direction = 270 };
        seek.Children.Add(_progressTrack);
        seek.Children.Add(_seekKnob);
        void Hover(bool on)
        {
            var ease = new DoubleAnimation(on ? 7 : 4, TimeSpan.FromMilliseconds(on ? 160 : 220)) { EasingFunction = EaseOut };
            _progressTrack.BeginAnimation(HeightProperty, ease);
            _seekKnob.BeginAnimation(OpacityProperty, new DoubleAnimation(on ? 1 : 0, TimeSpan.FromMilliseconds(160)));
        }
        double FractionAt(MouseEventArgs e) => Math.Clamp(e.GetPosition(_progressTrack).X / Math.Max(1, _progressTrack.ActualWidth), 0, 1);
        seek.MouseEnter += (_, _) => Hover(true);
        seek.MouseLeave += (_, _) => { if (!_scrubbing) Hover(false); };
        seek.MouseLeftButtonDown += (_, e) =>
        {
            if (_dur <= 0) return;
            _scrubbing = true;
            seek.CaptureMouse();
            ShowFraction(FractionAt(e));
            e.Handled = true;
        };
        seek.MouseMove += (_, e) => { if (_scrubbing) ShowFraction(FractionAt(e)); };
        seek.MouseLeftButtonUp += (_, e) =>
        {
            if (!_scrubbing) return;
            _scrubbing = false;
            seek.ReleaseMouseCapture();
            double f = FractionAt(e);
            _pos = f * _dur;
            _posStamp = DateTime.UtcNow;
            _ = App.Media.SeekAsync(_pos);
            if (!seek.IsMouseOver) Hover(false);
            e.Handled = true;
        };
        progress.Children.Add(seek);

        var times = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        foreach (var t in new[] { _elapsed, _total })
        {
            t.FontSize = 10.5;
            t.Foreground = new SolidColorBrush(Color.FromArgb(0x90, 255, 255, 255));
            System.Windows.Documents.Typography.SetNumeralAlignment(t, FontNumeralAlignment.Tabular);
        }
        DockPanel.SetDock(_total, Dock.Right);
        times.Children.Add(_total);
        times.Children.Add(_elapsed);
        progress.Children.Add(times);
        Grid.SetRow(progress, 3);
        right.Children.Add(progress);

        // Transport on the left, volume on the right.
        var bottom = new Grid { Margin = new Thickness(-6, 4, 0, 0) };
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var transport = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        transport.Children.Add(_prev);
        transport.Children.Add(_play);
        transport.Children.Add(_next);
        bottom.Children.Add(transport);

        var volume = new DockPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(_mute, Dock.Left);
        volume.Children.Add(_mute);
        _volume.Minimum = 0;
        _volume.Maximum = 100;
        _volume.Foreground = _accentBrush;
        _volume.Margin = new Thickness(2, 0, 0, 0);
        _volume.VerticalAlignment = VerticalAlignment.Center;
        _volume.Template = SliderTemplate();
        _volume.IsMoveToPointEnabled = true;
        _volume.Tag = "interactive";
        _volume.ValueChanged += (_, e) =>
        {
            if (_syncingVolume) return;
            AudioVolume.Set((float)(e.NewValue / 100));
            UpdateMuteGlyph();
        };
        volume.Children.Add(_volume);
        Grid.SetColumn(volume, 1);
        bottom.Children.Add(volume);
        Grid.SetRow(bottom, 4);
        right.Children.Add(bottom);
    }

    // ---------------------------------------------------------------- buttons

    /// <summary>Pressable element with spring-ish hover lift and press squash (ease-out, &lt;160ms).</summary>
    private static Border Pressable(UIElement content, double size, Brush hoverBg, Brush restBg, Action onClick, double hoverScale = 1.0)
    {
        var scale = new ScaleTransform(1, 1);
        var b = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = restBg,
            Child = content,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = scale,
            Cursor = Cursors.Hand,
            Tag = "interactive",
            Margin = new Thickness(1, 0, 1, 0),
        };
        void To(double s, int ms)
        {
            var a = new DoubleAnimation(s, TimeSpan.FromMilliseconds(ms)) { EasingFunction = EaseOut };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, a);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        }
        bool down = false;
        b.MouseEnter += (_, _) => { if (b.IsEnabled) { b.Background = hoverBg; To(hoverScale, 160); } };
        b.MouseLeave += (_, _) => { b.Background = restBg; down = false; To(1, 200); };
        b.MouseLeftButtonDown += (_, e) => { if (!b.IsEnabled) return; down = true; To(0.9, 100); e.Handled = true; };
        b.MouseLeftButtonUp += (_, e) =>
        {
            if (!down) return;
            down = false;
            To(hoverScale, 180);
            onClick();
            e.Handled = true;
        };
        b.IsEnabledChanged += (_, _) => b.Opacity = b.IsEnabled ? 1 : 0.35;
        return b;
    }

    private static Border IconButton(Geometry icon, double size, Action onClick)
    {
        var path = new Path
        {
            Data = icon,
            Fill = Brushes.White,
            Stroke = Brushes.White,
            StrokeThickness = 1.4,
            StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        return Pressable(path, size, new SolidColorBrush(Color.FromArgb(0x24, 255, 255, 255)), Brushes.Transparent, onClick);
    }

    private static Border GlyphButton(TextBlock glyph, double size, Action onClick)
    {
        glyph.FontFamily = Icons;
        glyph.FontSize = 14;
        glyph.Foreground = Brushes.White;
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        return Pressable(glyph, size, new SolidColorBrush(Color.FromArgb(0x24, 255, 255, 255)), Brushes.Transparent, onClick);
    }

    private Border PlayButton()
    {
        _playIcon.Fill = new SolidColorBrush(Color.FromRgb(0x12, 0x14, 0x1C));
        _playIcon.Stroke = _playIcon.Fill;
        _playIcon.StrokeThickness = 1.6;
        _playIcon.StrokeLineJoin = PenLineJoin.Round;
        _playIcon.HorizontalAlignment = HorizontalAlignment.Center;
        _playIcon.VerticalAlignment = VerticalAlignment.Center;
        SetPlayGlyph(false);
        var white = new SolidColorBrush(Color.FromArgb(0xF4, 255, 255, 255));
        var b = Pressable(_playIcon, 42, Brushes.White, white, () => Command("playpause"), hoverScale: 1.06);
        b.Margin = new Thickness(4, 0, 4, 0);
        b.Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 2, Opacity = 0.35, Direction = 270 };
        return b;
    }

    private void SetPlayGlyph(bool playing)
    {
        _playIcon.Data = Geometry.Parse(playing
            ? "M 0,0 H 4.2 V 15 H 0 Z M 8.6,0 H 12.8 V 15 H 8.6 Z"
            : "M 1.5,0 L 14,7.5 L 1.5,15 Z");
        _playIcon.Margin = new Thickness(playing ? 0 : 3, 0, 0, 0); // optical centring of the triangle
    }

    private static ControlTemplate SliderTemplate()
    {
        const string xaml = @"
<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                 xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Slider'>
  <Grid Height='22' Background='#01000000'>
    <Border Height='4' CornerRadius='2' Background='#30FFFFFF' VerticalAlignment='Center'/>
    <Track x:Name='PART_Track' VerticalAlignment='Center'>
      <Track.DecreaseRepeatButton>
        <RepeatButton Command='Slider.DecreaseLarge' Focusable='False'>
          <RepeatButton.Template>
            <ControlTemplate TargetType='RepeatButton'>
              <Border Height='4' CornerRadius='2'
                      Background='{Binding Foreground, RelativeSource={RelativeSource AncestorType=Slider}}'/>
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
              <Grid Width='20' Height='20' Background='Transparent'>
                <Ellipse x:Name='e' Width='13' Height='13' Fill='White'>
                  <Ellipse.Effect><DropShadowEffect BlurRadius='6' ShadowDepth='1' Opacity='0.45' Direction='270'/></Ellipse.Effect>
                </Ellipse>
              </Grid>
              <ControlTemplate.Triggers>
                <Trigger Property='IsMouseOver' Value='True'>
                  <Setter TargetName='e' Property='Width' Value='15'/>
                  <Setter TargetName='e' Property='Height' Value='15'/>
                </Trigger>
                <Trigger Property='IsDragging' Value='True'>
                  <Setter TargetName='e' Property='Width' Value='17'/>
                  <Setter TargetName='e' Property='Height' Value='17'/>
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

    // ---------------------------------------------------------------- theme

    private void ApplyTheme(Color accent, bool animate)
    {
        _accent = accent;
        var deep = AlbumColors.Deep(accent);
        void Set(GradientStop stop, Color c, double offset)
        {
            stop.Offset = offset;
            if (animate) stop.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(c, TimeSpan.FromMilliseconds(600)) { EasingFunction = EaseOut });
            else stop.Color = c;
        }
        // Neutral graphite glass; the album colour is only a faint wash (the art supplies the colour).
        var graphite = Color.FromRgb(0x1B, 0x1D, 0x23);
        Set(_tintA, AlbumColors.WithAlpha(accent, 0x1E), 0);
        Set(_tintB, AlbumColors.WithAlpha(graphite, 0xC0), 1);
        Set(_rimBottom, Color.FromArgb(0x48, 255, 255, 255), 1);
        // Clear water with a faint cool tint; the blur behind it does the refraction.
        Set(_neckTop, Color.FromArgb(0x30, 0xE6, 0xF2, 0xFF), 0);
        Set(_neckBottom, Color.FromArgb(0x46, 0xBF, 0xDD, 0xFF), 1);
        Set(_artPhA, AlbumColors.WithAlpha(accent, 0xE0), 0);
        Set(_artPhB, AlbumColors.WithAlpha(deep, 0xF0), 1);
        Set(_fillA, Color.FromArgb(0xF0, 255, 255, 255), 0);
        var ui = Color.FromArgb(0xF0, 255, 255, 255);              // controls stay white
        var glow = Color.FromRgb((byte)((accent.R + 255 * 2) / 3), (byte)((accent.G + 255 * 2) / 3), (byte)((accent.B + 255 * 2) / 3));
        if (animate)
        {
            _accentBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(ui, TimeSpan.FromMilliseconds(600)) { EasingFunction = EaseOut });
            _nubGlow.BeginAnimation(DropShadowEffect.ColorProperty, new ColorAnimation(glow, TimeSpan.FromMilliseconds(600)));
        }
        else
        {
            _accentBrush.Color = ui;
            _nubGlow.Color = glow;
        }
    }

    // ---------------------------------------------------------------- native

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        // Not hidden from capture (it shows in screenshots and screen sharing): the shader reads
        // the backdrop just outside its own shape, so it never sees its own pixels.
        var ex = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE));
    }

    private void SetBlur(bool on)
    {
        if (on == _blurOn || _hwnd == IntPtr.Zero) return;
        _blurOn = on;
        TaskbarEngine.Send(_hwnd, new Native.AccentPolicy
        {
            AccentState = on ? Native.AccentState.BlurBehind : Native.AccentState.Disabled,
        });
        if (!on)
        {
            Native.SetWindowRgn(_hwnd, IntPtr.Zero, true);
            _regionKey = "";
        }
    }

    /// <summary>Clip the window (and so the DWM blur) to the island + neck, in physical px.</summary>
    private void UpdateRegion(Rect card, double radius, IReadOnlyList<Point[]>? neck)
    {
        if (_hwnd == IntPtr.Zero) return;
        double s = _scale;
        var hash = new HashCode();
        if (neck != null) foreach (var poly in neck) foreach (var p in poly) { hash.Add((int)Math.Round(p.X * 2)); hash.Add((int)Math.Round(p.Y * 2)); }
        string key = $"{card.X:0.0},{card.Y:0.0},{card.Width:0.0},{card.Height:0.0},{radius:0.0},{hash.ToHashCode()}";
        if (key == _regionKey) return;
        _regionKey = key;

        int d = (int)Math.Round(radius * 2 * s);
        IntPtr region = Native.CreateRoundRectRgn(
            (int)Math.Round(card.Left * s), (int)Math.Round(card.Top * s),
            (int)Math.Round(card.Right * s) + 1, (int)Math.Round(card.Bottom * s) + 1, d, d);
        if (neck != null)
            foreach (var outline in neck)
            {
                if (outline.Length < 3) continue;
                var pts = outline.Select(p => new Native.POINT((int)Math.Round(p.X * s), (int)Math.Round(p.Y * s))).ToArray();
                var poly = Native.CreatePolygonRgn(pts, pts.Length, 2 /* WINDING */);
                Native.CombineRgn(region, region, poly, Native.RGN_OR);
                Native.DeleteObject(poly);
            }
        if (Native.SetWindowRgn(_hwnd, region, true) == 0) Native.DeleteObject(region);
    }

    // ================================================================ data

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
            _clock.Stop();
            return;
        }

        _title.Text = string.IsNullOrEmpty(m.Title) ? "Unknown title" : m.Title;
        _compactTitle.Text = _title.Text;
        _artist.Text = string.Join(" · ", new[] { m.Artist, m.Album }.Where(s => !string.IsNullOrEmpty(s)));
        _compactArtist.Text = string.IsNullOrEmpty(m.Artist) ? m.Album : m.Artist;
        SetPlayGlyph(m.Playing);
        _next.IsEnabled = m.CanNext;
        _prev.IsEnabled = m.CanPrevious;
        _pos = m.Position;
        _dur = m.Duration;
        _posStamp = now;
        _playing = m.Playing;
        TickProgress();
        if (m.Playing) _clock.Start(); else _clock.Stop();
        SetEqualizer(m.Playing);
        if (!_volume.IsMouseCaptureWithin) SyncVolume();

        if (m.TrackKey != _trackKey)
        {
            bool hadTrack = _trackKey != "\0";
            _trackKey = m.TrackKey;
            SetArt(m.Thumbnail);
            if (hadTrack && IsVisible) TrackTransition();
            if (_state == State.Nub) Pop();
        }

        if (_state == State.Hidden || (!_wasPlaying && m.Playing && _state == State.Nub)) Appear();
        _wasPlaying = m.Playing;

        if (!_detached && !_dragging) PlaceDocked();
    }

    private void SetArt(byte[]? bytes)
    {
        BitmapSource? img = null;
        if (bytes != null)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 240;
                bmp.StreamSource = new MemoryStream(bytes);
                bmp.EndInit();
                bmp.Freeze();
                img = bmp;
            }
            catch { }
        }

        foreach (var art in new[] { _compactArt, _expandedArt })
        {
            if (img != null)
            {
                art.Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
                if (art.Child != null) art.Child.Visibility = Visibility.Collapsed;
            }
            else
            {
                art.Background = (Brush)art.Tag;
                if (art.Child != null) art.Child.Visibility = Visibility.Visible;
            }
        }
        _artBlur.Source = img;
        ApplyTheme(AlbumColors.Vibrant(img), animate: IsVisible);
    }

    private void TickProgress()
    {
        if (_scrubbing) return;
        double pos = _pos + (_playing ? (DateTime.UtcNow - _posStamp).TotalSeconds : 0);
        if (_dur > 0) pos = Math.Min(pos, _dur);
        ShowFraction(_dur > 0 ? pos / _dur : 0);
    }

    private void ShowFraction(double fraction)
    {
        double width = Math.Max(0, _progressTrack.ActualWidth * fraction);
        _progressFill.Width = width;
        _seekKnob.Margin = new Thickness(Math.Max(0, width - _seekKnob.Width / 2), 0, 0, 0);
        _elapsed.Text = Fmt(fraction * _dur);
        _total.Text = _dur > 0 ? Fmt(_dur) : "";
    }

    /// <summary>New song: the art pops in and the text slides across, so the change reads.</summary>
    private void TrackTransition()
    {
        foreach (var art in new FrameworkElement[] { _expandedArt, _compactArt })
        {
            var s = new ScaleTransform(0.86, 0.86);
            art.RenderTransformOrigin = new Point(0.5, 0.5);
            art.RenderTransform = s;
            var grow = new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = new BackEase { Amplitude = 0.45, EasingMode = EasingMode.EaseOut } };
            s.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            s.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
            art.BeginAnimation(OpacityProperty, new DoubleAnimation(0.2, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = EaseOut });
        }
        int i = 0;
        foreach (var text in new FrameworkElement[] { _title, _artist, _compactTitle, _compactArtist })
        {
            var t = new TranslateTransform(14, 0);
            text.RenderTransform = t;
            var delay = TimeSpan.FromMilliseconds(i++ % 2 == 0 ? 40 : 90);
            t.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(320)) { BeginTime = delay, EasingFunction = EaseOut });
            text.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(280)) { BeginTime = delay, EasingFunction = EaseOut });
        }
    }

    // ---------------------------------------------------------------- audio-reactive

    private void StartMeter()
    {
        _meterOk = AudioVolume.TryGetPeaks(out _, out _);
        if (!_meterOk || _metering) return;
        _metering = true;
        _lastMeter = TimeSpan.Zero;
        foreach (var bar in _eq) ((ScaleTransform)bar.RenderTransform).BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _nubGlow.BeginAnimation(DropShadowEffect.OpacityProperty, null);
        CompositionTarget.Rendering += OnMeter;
    }

    private void StopMeter()
    {
        if (!_metering) return;
        _metering = false;
        CompositionTarget.Rendering -= OnMeter;
        for (int i = 0; i < _eq.Length; i++) ((ScaleTransform)_eq[i].RenderTransform).ScaleY = 0.25;
        _nubGlow.Opacity = 0.5;
        _nubGlow.BlurRadius = 16;
    }

    /// <summary>Per-frame: drive equalizer, nub glow and a beat wobble from the real output level.</summary>
    private void OnMeter(object? sender, EventArgs e)
    {
        var t = ((RenderingEventArgs)e).RenderingTime;
        if (t == _lastMeter) return;
        double dt = _lastMeter == TimeSpan.Zero ? 1 / 60.0 : Math.Clamp((t - _lastMeter).TotalSeconds, 0, 0.1);
        _lastMeter = t;
        if (!IsVisible || _state == State.Hidden) return;
        if (!AudioVolume.TryGetPeaks(out float l, out float r)) return;

        double level = Math.Pow(Math.Max(l, r), 0.6); // perceptual-ish
        _history.Enqueue(level);
        while (_history.Count > 12) _history.Dequeue();
        var hist = _history.ToArray();

        // Four bars: L, delayed mix, R, more-delayed mix; each with its own attack/decay.
        double[] targets =
        {
            Math.Pow(l, 0.6),
            hist.Length > 3 ? hist[^4] : level,
            Math.Pow(r, 0.6),
            hist.Length > 7 ? hist[^8] : level,
        };
        double[] attack = { 28, 22, 30, 18 }, decay = { 7, 5, 8, 4.5 };
        for (int i = 0; i < 4; i++)
        {
            double k = targets[i] > _bars[i] ? attack[i] : decay[i];
            _bars[i] += (targets[i] - _bars[i]) * Math.Min(1, k * dt);
            ((ScaleTransform)_eq[i].RenderTransform).ScaleY = 0.16 + 0.84 * Math.Clamp(_bars[i] * 1.15, 0, 1);
        }

        _glowLevel += (level - _glowLevel) * Math.Min(1, (level > _glowLevel ? 20 : 4) * dt);
        _nubGlow.Opacity = 0.35 + 0.65 * _glowLevel;
        _nubGlow.BlurRadius = 10 + 16 * _glowLevel;

    }

    private static string Fmt(double s)
    {
        int t = (int)Math.Max(0, s);
        return t >= 3600 ? $"{t / 3600}:{t / 60 % 60:00}:{t % 60:00}" : $"{t / 60}:{t % 60:00}";
    }

    private void SetEqualizer(bool playing)
    {
        if (playing) StartMeter(); else StopMeter();
        if (_metering) return; // the real audio level drives the visuals

        double[] durations = { 0.42, 0.31, 0.53, 0.37 };
        for (int i = 0; i < _eq.Length; i++)
        {
            var scale = (ScaleTransform)_eq[i].RenderTransform;
            if (playing)
            {
                if (scale.HasAnimatedProperties) continue;
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.22, 1, TimeSpan.FromSeconds(durations[i]))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                });
            }
            else
            {
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleY = 0.25;
            }
        }

        // The nub breathes while music plays.
        if (playing && !_nubGlow.HasAnimatedProperties)
        {
            _nubGlow.BeginAnimation(DropShadowEffect.OpacityProperty, new DoubleAnimation(0.45, 1, TimeSpan.FromSeconds(1.6))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            });
        }
        else if (!playing)
        {
            _nubGlow.BeginAnimation(DropShadowEffect.OpacityProperty, null);
            _nubGlow.Opacity = 0.5;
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
        _muteGlyph.Text = muted ? "" : _volume.Value < 34 ? "" : _volume.Value < 67 ? "" : "";
    }

    private void Command(string action)
    {
        if (action == "playpause") SetPlayGlyph(!_playing); // optimistic: feels instant
        _ = App.Media.CommandAsync(action).ContinueWith(_ => Dispatcher.InvokeAsync(App.PushMediaSoon));
    }

    // ================================================================ states

    private void Appear()
    {
        if (!IsVisible)
        {
            _w.Snap(24); _h.Snap(4); _r.Snap(2); _gap.Snap(0); _alpha.Snap(0); _neck.Snap(0);
            _tx.Snap(0); _ty.Snap(0);
            PlaceDocked();
            Show();
            MoveWindow(_winX, _winY);
        }
        Pop();
    }

    private void Pop()
    {
        if (_detached || _card.IsMouseOver) { SetState(State.Expanded); return; }
        SetState(State.Compact);
        _sy.V += 2.5;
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
        // Always the full player (the look it has while hovered); it never shrinks to the mini bar.
        if (state is State.Compact or State.Nub) state = State.Expanded;
        if (state == _state && state != State.Hidden) return;
        _state = state;
        switch (state)
        {
            case State.Hidden:
                _w.Target = 24; _h.Target = 4; _r.Target = 2; _gap.Target = 0; _alpha.Target = 0; _neck.Target = 0;
                _compactOpacity.Target = 0; _expandedOpacity.Target = 0;
                _detached = false;
                break;
            case State.Nub:
                _w.Target = NubW; _h.Target = NubH; _r.Target = NubR; _gap.Target = 1; _alpha.Target = 1; _neck.Target = 0;
                _compactOpacity.Target = 0; _expandedOpacity.Target = 0;
                break;
            case State.Compact:
                _w.Target = CmpW; _h.Target = CmpH; _r.Target = CmpR; _gap.Target = _detached ? 12 : 4; _alpha.Target = 1; _neck.Target = _detached ? 0 : RestNeck;
                _compactOpacity.Target = 1; _expandedOpacity.Target = 0;
                break;
            case State.Expanded:
                _w.Target = ExpW; _h.Target = ExpH; _r.Target = ExpR; _gap.Target = _detached ? 14 : 4; _alpha.Target = 1; _neck.Target = _detached ? 0 : RestNeck;
                _compactOpacity.Target = 0; _expandedOpacity.Target = 1;
                SyncVolume();
                // Squash & stretch: it bulges sideways first, then rises — like a droplet swelling.
                _sx.V += 0.45;
                _sy.V -= 0.35;
                break;
        }
        if (state == State.Compact) _sy.V += 0.25;
        Kick();
    }

    // ================================================================ placement

    private bool DockPosition(out double x, out double y, out double scale)
    {
        x = y = 0;
        scale = 1;
        var tray = Native.FindWindow("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero || !Native.GetWindowRect(tray, out var r)) return false;
        scale = TaskbarShapes.Scale(tray);
        // On the taskbar itself, in the empty stretch left of the centred app icons, like another
        // island. The canvas bottom sits on the bar's bottom edge.
        x = r.Left + r.Width * 0.26 - CanvasW * scale / 2;
        y = r.Bottom - CanvasH * scale;
        _barH = r.Height / scale;
        return true;
    }

    private bool _taskbarHidden;

    /// <summary>
    /// Auto-hide support: while the taskbar is tucked away, a docked island hides with it and
    /// comes back when the taskbar slides in. A pulled-off (floating) island stays put.
    /// </summary>
    public void SetTaskbarShown(bool shown)
    {
        _taskbarHidden = !shown;
        if (_detached || _dragging || _state == State.Hidden || !IsVisible) return;
        if (_taskbarHidden)
        {
            Visibility = Visibility.Hidden;
            _shadow?.Hide();
        }
        else
        {
            PlaceDocked();
            _alpha.X = 0; // fade back in rather than pop
            Kick();
        }
    }

    private void PlaceDocked()
    {
        if (_taskbarHidden)
        {
            // The taskbar rect is off-screen right now; don't follow it onto another monitor.
            Visibility = Visibility.Hidden;
            _shadow?.Hide();
            return;
        }
        if (!DockPosition(out var x, out var y, out var scale)) return;
        if (Math.Abs(scale - _scale) > 0.001) _regionKey = "";
        _scale = scale;
        _baseScreen = new Point(x + CanvasW / 2 * scale, y + CanvasH * scale);
        var tray = Native.FindWindow("Shell_TrayWnd", null);
        var fs = TaskbarEngine.FullscreenMonitor();
        bool fullscreen = fs != IntPtr.Zero && fs == Native.MonitorFromWindow(tray, Native.MONITOR_DEFAULTTONEAREST);
        Visibility = fullscreen ? Visibility.Hidden : Visibility.Visible;
        MoveWindow(x, y);
        if (fullscreen) _shadow?.Hide();
    }

    private void MoveWindow(double x, double y)
    {
        _winX = x;
        _winY = y;
        if (_hwnd == IntPtr.Zero) return;
        // Move without changing z-order, so it never jumps back in front of the app you are using.
        Native.SetWindowPos(_hwnd, IntPtr.Zero, (int)Math.Round(x), (int)Math.Round(y),
            (int)Math.Round(CanvasW * _scale), (int)Math.Round(CanvasH * _scale), Native.SWP_NOACTIVATE | 0x0004 /* NOZORDER */);
        if (_glass == null && IsVisible && Visibility == Visibility.Visible)
        {
            _shadow ??= new IslandShadow(CanvasW, CanvasH);
            _shadow.Follow(_hwnd, x, y, CanvasW * _scale, CanvasH * _scale);
        }
    }

    // ================================================================ dragging

    private static bool IsInteractive(DependencyObject? d)
    {
        while (d != null)
        {
            if (d is FrameworkElement { Tag: "interactive" } || d is Thumb || d is RepeatButton) return true;
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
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
        var pos = e.GetPosition(_card);
        if (_card.ActualWidth > 0 && _card.ActualHeight > 0)
            _spec.Center = _spec.GradientOrigin = new Point(pos.X / _card.ActualWidth, pos.Y / _card.ActualHeight - 0.4);

        if (!_pressed) return;
        DragTo(CursorPhysical());
    }

    /// <summary>Drag with the cursor at this physical-pixel position (also driven by the debug film strip).</summary>
    private void DragTo(Point cursor)
    {
        double dx = (cursor.X - _pressCursor.X) / _scale, dy = (cursor.Y - _pressCursor.Y) / _scale;
        if (!_dragging)
        {
            if (Math.Abs(dx) + Math.Abs(dy) < 5) return;
            _dragging = true;
            _collapseTimer.Stop();
            if (!_detached) _neck.Target = 1;
            if (_state != State.Expanded && _state != State.Compact) SetState(State.Compact);
        }

        double rx = _pressOffset.X + dx, ry = _pressOffset.Y + dy;
        if (_detached && !_rebasePending)
        {
            MoveWindow(_pressWindow.X + (cursor.X - _pressCursor.X), _pressWindow.Y + (cursor.Y - _pressCursor.Y));
            Kick();
            return;
        }
        if (_detached)
        {
            // Just snapped: the card is free and flies after the cursor while the goo recoils.
            SetCardTarget(rx, ry);
            Kick();
            return;
        }

        // Docked: tack first (it holds for a few pixels), then it yields and follows through a
        // spring, so the card lags like it is dragging something heavy and sticky behind it.
        double len = Math.Sqrt(rx * rx + ry * ry);
        double eff = len < 16 ? len * 0.35 : 5.6 + (len - 16) * 0.92;
        eff = Math.Max(0, eff - _strand.Tension * 46);   // the thread pulls back until it snaps
        double ux = len > 0 ? rx / len : 0, uy = len > 0 ? ry / len : 0;
        SetCardTarget(ux * eff, Math.Min(uy * eff, 6));
        double st = Math.Clamp(-_ty.X / 900, 0, 0.12);
        _sx.Target = 1 - st * 0.8;
        _sy.Target = 1 + st;
        Kick();
    }

    private void SetCardTarget(double x, double y)
    {
        double w = Math.Max(_w.X, 40), h = Math.Max(_h.X, 20);
        double maxX = Math.Max(0, (CanvasW - w) / 2 - 6);
        _tx.Target = Math.Clamp(x, -maxX, maxX);
        _ty.Target = Math.Clamp(y, -(CanvasH - h - 44), 8);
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
            _tx.Target = 0;
            _ty.Target = 0;
            _neck.Target = RestNeck;
            _landArmed = true;   // let go before it snapped: it springs home and squashes on landing
            if (!_card.IsMouseOver) ScheduleCollapse(900);
        }
        Kick();
    }

    /// <summary>The thread pinched off: the card is free. The window stays put until the recoil has played out.</summary>
    private void Snapped()
    {
        _detached = true;
        _rebasePending = true;
        _baseScreen = new Point(_winX + CanvasW / 2 * _scale, _winY + CanvasH * _scale);
        _collapseTimer.Stop();
        if (_pressed)
        {
            // No more thread holding it back: it flies to the cursor and overshoots.
            var c = CursorPhysical();
            if (_debugCursor is Point dc) c = dc;
            SetCardTarget(_pressOffset.X + (c.X - _pressCursor.X) / _scale, _pressOffset.Y + (c.Y - _pressCursor.Y) / _scale);
        }
        _sx.Target = 1;
        _sy.Target = 1;
        _sx.V = 3.2;
        _sy.V = -3.6;
        SetState(State.Expanded);
        Kick();
    }

    /// <summary>After the recoil: move the window onto the card so it can be dragged anywhere.</summary>
    private void Rebase()
    {
        _rebasePending = false;
        // Move the window to where the card is heading (not where it is mid-bounce), so the card
        // always settles fully inside its window instead of being cut off at the edge.
        double ox = _tx.Target, oy = _ty.Target;
        MoveWindow(_winX + ox * _scale, _winY + oy * _scale);
        _tx.X -= ox; _tx.Target = 0;
        _ty.X -= oy; _ty.Target = 0;
        _regionKey = "";
        _neck.Snap(0);
        _pressWindow = new Point(_winX, _winY);
        _pressCursor = _debugCursor ?? CursorPhysical();
        _pressOffset = new Point(_tx.Target, _ty.Target);
    }

    private bool NearDock()
    {
        if (!DockPosition(out _, out _, out _)) return false;
        var tray = Native.FindWindow("Shell_TrayWnd", null);
        if (!Native.GetWindowRect(tray, out var bar)) return false;
        // Drop it anywhere over the taskbar (or just above it) and it snaps back into its spot.
        double cardBottom = _winY + (CanvasH - Math.Max(0, _gap.X) + _ty.X) * _scale;
        double cardCenter = _winX + (CanvasW / 2 + _tx.X) * _scale;
        return cardBottom > bar.Top - 70 * _scale && cardCenter > bar.Left && cardCenter < bar.Right;
    }

    private void Redock()
    {
        if (!DockPosition(out var x, out var y, out var scale)) return;
        _detached = false;
        _rebasePending = false;
        _strand.Reset();
        _tx.Snap((_winX - x) / scale + _tx.X);
        _ty.Snap((_winY - y) / scale + _ty.X);
        _tx.Target = 0;
        _ty.Target = 0;
        _scale = scale;
        _baseScreen = new Point(x + CanvasW / 2 * scale, y + CanvasH * scale);
        MoveWindow(x, y);
        _regionKey = "";
        _neck.Target = RestNeck;
        _sy.V = 3;
        SetState(_card.IsMouseOver ? State.Expanded : State.Compact);
        if (!_card.IsMouseOver) ScheduleCollapse(1500);
        Kick();
    }

    // ================================================================ render loop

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
        if (t == _lastRender) return;
        double dt = _lastRender == TimeSpan.Zero ? 1 / 60.0 : Math.Clamp((t - _lastRender).TotalSeconds, 0, 1 / 30.0);
        _lastRender = t;
        _frameDt = dt;

        bool moving = false;
        _lift.Target = _detached || _dragging ? 1 : 0;
        foreach (var s in new[] { _w, _h, _r, _tx, _ty, _gap, _sx, _sy, _neck, _alpha, _compactOpacity, _expandedOpacity, _lift })
            moving |= s.Step(dt);

        Layout();

        // Let go before it snapped: squash as the card lands back on the bar.
        if (_landArmed && !_detached && _ty.X > -3 && _ty.V > 40)
        {
            _sy.V -= Math.Min(5, _ty.V / 70);
            _sx.V += Math.Min(4, _ty.V / 90);
            _landArmed = false;
        }
        if (_rebasePending && !_strand.Busy) { Rebase(); Layout(); }   // lay out in the same tick the window moves, so nothing flashes
        moving |= _strand.Busy || _rebasePending || (_strand.Tension > 0.01 && !_detached);

        if (!moving && !_dragging)
        {
            CompositionTarget.Rendering -= OnRendering;
            _animating = false;
            if (_state == State.Hidden && IsVisible)
            {
                Hide();
                _shadow?.Hide();
            }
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
        _innerRim.CornerRadius = new CornerRadius(Math.Max(0, r - 1));
        _cardScale.ScaleX = _sx.X;
        _cardScale.ScaleY = _sy.X;
        _cardScale.CenterX = w / 2;
        _cardScale.CenterY = _detached ? h / 2 : h;
        _card.Opacity = Math.Clamp(_alpha.X, 0, 1);

        bool nub = h < 16;
        var effect = nub ? _nubGlow : null;
        if (!ReferenceEquals(_card.Effect, effect)) _card.Effect = effect;

        SetPanel(_compact, _compactShift, _compactBlur, _compactOpacity.X, 6);
        SetPanel(_expanded, _expandedShift, _expandedBlur, _expandedOpacity.X, 12);

        var neck = UpdateNeck(left, top, w, h);

        // Real glass: blur behind, clipped to exactly what we draw. The nub skips it so its glow can bloom.
        if (_glass != null)
        {
            SetBlur(false);
            double sw0 = w * _sx.X, sh0 = h * _sy.X;
            var vis = new Rect(left + w / 2 * (1 - _sx.X), top + (_detached ? h / 2 : h) * (1 - _sy.X), sw0, sh0);
            UpdateGlass(vis, r * Math.Min(_sx.X, _sy.X));
            return;
        }
        bool blur = !nub && _alpha.X > 0.3;
        SetBlur(blur);
        double sw = w * _sx.X, sh = h * _sy.X;
        double sl = left + w / 2 * (1 - _sx.X);
        double st = top + (_detached ? h / 2 : h) * (1 - _sy.X);
        var visual = new Rect(sl, st, sw, sh);
        if (blur) UpdateRegion(visual, r * Math.Min(_sx.X, _sy.X), neck);
        _shadow?.Draw(visual, r, Math.Clamp(_lift.X, 0, 1), nub || Visibility != Visibility.Visible ? 0 : Math.Clamp(_alpha.X, 0, 1));
    }

    /// <summary>Fade + slide + de-blur content as the shape morphs, so the swap reads as one object.</summary>
    private static void SetPanel(FrameworkElement panel, TranslateTransform shift, BlurEffect blur, double o, double travel)
    {
        o = Math.Clamp(o, 0, 1);
        panel.Opacity = o * o; // content trails the shape a little
        shift.Y = (1 - o) * travel;
        panel.IsHitTestVisible = o > 0.6;
        panel.Visibility = o < 0.02 ? Visibility.Hidden : Visibility.Visible;
        double radius = (1 - o) * 8;
        if (radius > 0.3 && o > 0.02)
        {
            blur.Radius = radius;
            if (!ReferenceEquals(panel.Effect, blur)) panel.Effect = blur;
        }
        else if (panel.Effect != null)
        {
            panel.Effect = null;
        }
    }

    // ================================================================ liquid glass

    private void InitGlass()
    {
        if (Environment.GetEnvironmentVariable("LIQUIDBAR_NO_GLASS") == "1") return;
        var ps = LiquidGlass.Compile();
        if (ps == null) return;   // keep the old look
        _glass = new GlassEffect(ps) { Frost = new ImageBrush(new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgra32, null)) };
        _glassImg = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false, Effect = _glass,
                                Source = new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgra32, null) };
        _root.Children.Insert(0, _glassImg);
        // The shader draws the glass now: drop the old fills, tints and rims; keep the content.
        foreach (var el in _card.Children.OfType<UIElement>())
            if (!ReferenceEquals(el, _compact) && !ReferenceEquals(el, _expanded)) el.Visibility = Visibility.Collapsed;
        _neckPath.Visibility = _shinePath.Visibility = _outlinePath.Visibility = Visibility.Collapsed;
        _capture = new BackdropCapture();
        _capture.Frame += (buf, small, sw, sh, rect) => Dispatcher.BeginInvoke(() => OnBackdrop(buf, small, sw, sh, rect));
    }

    private void OnBackdrop(byte[] buf, byte[] small, int sw, int sh, Int32Rect r)
    {
        try
        {
            if (_glass == null || _glassImg == null) return;
            if (!IsVisible || Visibility != Visibility.Visible) { _capture?.Stop(); return; }
            if (_backdrop == null || _backdrop.PixelWidth != r.Width || _backdrop.PixelHeight != r.Height)
            {
                _backdrop = new WriteableBitmap(r.Width, r.Height, 96, 96, PixelFormats.Bgra32, null);
                _glassImg.Source = _backdrop;
            }
            _backdrop.WritePixels(new Int32Rect(0, 0, r.Width, r.Height), buf, r.Width * 4, 0);
            if (_frost == null || _frost.PixelWidth != sw || _frost.PixelHeight != sh)
            {
                _frost = new WriteableBitmap(sw, sh, 96, 96, PixelFormats.Bgra32, null);
                _glass.Frost = new ImageBrush(_frost) { Stretch = Stretch.Fill };
            }
            _frost.WritePixels(new Int32Rect(0, 0, sw, sh), small, sw * 4, 0);
            // Place the element exactly over the screen area these pixels came from.
            double x = (r.X - _winX) / _scale, y = (r.Y - _winY) / _scale, w = r.Width / _scale, h = r.Height / _scale;
            Canvas.SetLeft(_glassImg, x);
            Canvas.SetTop(_glassImg, y);
            _glassImg.Width = w;
            _glassImg.Height = h;
            _glass.Set(0, x, y, w, h);
            _haveBackdrop = true;
            _glass.Set(4, Environment.TickCount64 / 1000.0 % 1000, 1, _lookOnCard, 0);
        }
        finally { _capture?.Consumed(); }
    }

    private void UpdateGlass(Rect card, double radius)
    {
        var g = _glass!;
        bool nub = card.Height < 16;
        var bb = card;
        foreach (var c in _caps)
        {
            double m = Math.Max(c.Ra, c.Rb);
            bb.Union(new Rect(c.A.X - m, c.A.Y - m, 2 * m, 2 * m));
            bb.Union(new Rect(c.B.X - m, c.B.Y - m, 2 * m, 2 * m));
        }
        foreach (var e in _blobs) bb.Union(new Rect(e.X - e.Rx, e.Y - e.Ry, 2 * e.Rx, 2 * e.Ry));
        bb.Inflate(34, 34);   // lensing reaches outside the shape; the shadow too
        bb.Intersect(new Rect(0, 0, CanvasW, CanvasH));
        if (bb.IsEmpty || bb.Width < 2 || bb.Height < 2) { _capture?.Stop(); return; }
        bb = new Rect(Math.Floor(bb.X / 8) * 8, Math.Floor(bb.Y / 8) * 8, Math.Ceiling(bb.Width / 8) * 8 + 8, Math.Ceiling(bb.Height / 8) * 8 + 8);
        bb.Intersect(new Rect(0, 0, CanvasW, CanvasH));

        if (!_haveBackdrop)
        {
            Canvas.SetLeft(_glassImg!, bb.X); Canvas.SetTop(_glassImg!, bb.Y);
            _glassImg!.Width = bb.Width; _glassImg.Height = bb.Height;
            g.Set(0, bb.X, bb.Y, bb.Width, bb.Height);
        }
        ApplyLook(SettingsStore.Current.PullLook);
        int look = _look switch { PullLook.Chrome => 1, PullLook.Cloud => 2, _ => 0 };
        if (_glassLook != (_look ?? PullLook.Water))
        {
            // A fresh effect per material: swapping the shader on a live effect loses its textures.
            _glassLook = _look ?? PullLook.Water;
            var fresh = new GlassEffect(LiquidGlass.Compile(_glassLook)!)
            {
                Frost = _frost != null ? new ImageBrush(_frost) { Stretch = Stretch.Fill } : new ImageBrush(new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgra32, null)),
            };
            _glass = fresh;
            _glassImg!.Effect = fresh;
            g = fresh;
            g.Set(0, Canvas.GetLeft(_glassImg), Canvas.GetTop(_glassImg), _glassImg.Width, _glassImg.Height);
        }
        g.Set(1, card.X, card.Y, card.Width, card.Height);
        double bevel = Math.Max(1.5, Math.Min(nub ? 3 : 18, Math.Min(card.Width, card.Height) / 2 - 1));
        g.Set(2, radius, bevel, nub ? 1.5 : 16, 14);
        g.Set(3, look, Math.Clamp(_alpha.X, 0, 1), 0.12, nub ? 0 : 0.85);
        // The player takes the material too (chrome or clouds); glass keeps its frosted card.
        _lookOnCard = look == 0 ? 0 : 1;
        g.Set(4, Environment.TickCount64 / 1000.0 % 1000, _haveBackdrop ? 1 : 0, _lookOnCard, 0);
        g.Set(23, 1, 0, 26, 0);   // read just outside the shape
        for (int i = 0; i < 8; i++)
        {
            if (i < _blobs.Count) { var e = _blobs[i]; g.Set(5 + i, e.X, e.Y, e.Rx, e.Ry); }
            else g.Set(5 + i, 0, 0, 0, 0);
        }
        for (int i = 0; i < 3; i++)
        {
            if (i < _caps.Count)
            {
                var c = _caps[i];
                g.Set(13 + i * 2, c.A.X, c.A.Y, c.Ra, 1);
                g.Set(14 + i * 2, c.B.X, c.B.Y, c.Rb, 0);
            }
            else { g.Set(13 + i * 2, 0, 0, 0, 0); g.Set(14 + i * 2, 0, 0, 0, 0); }
        }

        if (IsVisible && Visibility == Visibility.Visible && _alpha.X > 0.01)
            _capture?.Request(new Int32Rect((int)Math.Round(_winX + bb.X * _scale), (int)Math.Round(_winY + bb.Y * _scale),
                                            (int)Math.Round(bb.Width * _scale), (int)Math.Round(bb.Height * _scale)));
        else _capture?.Stop();
    }

    /// <summary>Paint the thread as water, liquid chrome or cartoon cloud.</summary>
    private void ApplyLook(PullLook look)
    {
        if (_look == look) return;
        _look = look;
        _strand.Look = look;
        switch (look)
        {
            case PullLook.Chrome:
            {
                // Mirror-polished metal: hard light/dark reflection bands fixed in space, so the
                // thread seems to slide through a reflected room as it moves.
                var chrome = new LinearGradientBrush
                {
                    MappingMode = BrushMappingMode.Absolute, SpreadMethod = GradientSpreadMethod.Reflect,
                    StartPoint = new Point(0, 0), EndPoint = new Point(22, 30),
                };
                chrome.GradientStops.Add(new GradientStop(Color.FromRgb(0xFB, 0xFC, 0xFE), 0));
                chrome.GradientStops.Add(new GradientStop(Color.FromRgb(0xC4, 0xCC, 0xD6), 0.2));
                chrome.GradientStops.Add(new GradientStop(Color.FromRgb(0x56, 0x5E, 0x69), 0.42));
                chrome.GradientStops.Add(new GradientStop(Color.FromRgb(0x17, 0x1A, 0x20), 0.55));
                chrome.GradientStops.Add(new GradientStop(Color.FromRgb(0x7D, 0x87, 0x93), 0.72));
                chrome.GradientStops.Add(new GradientStop(Color.FromRgb(0xEE, 0xF2, 0xF6), 1));
                chrome.Freeze();
                _neckPath.Fill = chrome;
                _neckPath.Stroke = new SolidColorBrush(Color.FromArgb(0xE0, 0x14, 0x17, 0x1C));
                _neckPath.StrokeThickness = 1.2;
                _shinePath.Fill = new SolidColorBrush(Color.FromArgb(0xF8, 255, 255, 255));
                break;
            }
            case PullLook.Cloud:
            {
                // Cartoon cloud: soft white balls with a blue-grey underside and a clean outline.
                var body = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
                body.GradientStops.Add(new GradientStop(Color.FromRgb(0xF2, 0xF6, 0xFC), 0));
                body.GradientStops.Add(new GradientStop(Color.FromRgb(0xC9, 0xD7, 0xEA), 1));
                body.Freeze();
                _neckPath.Fill = body;
                _neckPath.Stroke = null;
                _shinePath.Fill = Brushes.White;
                var line = new SolidColorBrush(Color.FromRgb(0x8E, 0xA7, 0xCC));
                _outlinePath.Fill = line;
                _outlinePath.Stroke = line;
                _outlinePath.StrokeThickness = 4;
                break;
            }
            default:
                _neckPath.Fill = _waterFill;
                _neckPath.Stroke = _waterRim;
                _neckPath.StrokeThickness = 1.1;
                _shinePath.Fill = new SolidColorBrush(Color.FromArgb(0xE6, 255, 255, 255));
                break;
        }
        if (look != PullLook.Cloud) _outlinePath.Data = null;
    }

    /// <summary>Sticky thread between taskbar and card. Returns its outlines (canvas DIPs) for the blur region.</summary>
    private List<Point[]>? UpdateNeck(double left, double top, double w, double h)
    {
        double dt = _frameDt;
        _frameDt = 0;
        double k = Math.Clamp(_neck.X, 0, 1.2);
        bool showStrand = _strand.Broken ? _strand.Busy : k >= 0.02 && h >= 16 && !_detached;
        _blobs.Clear();
        _caps.Clear();
        if (!showStrand)
        {
            _neckPath.Data = null;
            _shinePath.Data = null;
            _outlinePath.Data = null;
            return null;
        }

        // Docked (and until the recoil is over) the window hasn't moved, so the taskbar is the canvas bottom.
        var b = _detached && !_rebasePending
            ? new Point((_baseScreen.X - _winX) / _scale, (_baseScreen.Y - _winY) / _scale + 2)
            : new Point(CanvasW / 2, CanvasH + 2);
        var t = new Point(left + w / 2, top + h * _sy.X - Math.Min(_r.X, 10) * 0.3);
        if (!_detached) t.Y = top + h - Math.Min(_r.X, 10) * 0.3;

        ApplyLook(SettingsStore.Current.PullLook);
        if (_strand.Step(dt, b, t, _dragging && !_detached)) Snapped();
        double tipHalf = Math.Min(w * 0.14, 36);
        if (_glass != null)
        {
            _strand.Scene(b, t, tipHalf, _strand.Broken ? 1 : k, _blobs, _caps);
            return null;
        }
        var (geo, shine, outlines) = _strand.Build(b, t, tipHalf, _strand.Broken ? 1 : k);
        _neckPath.Data = geo;
        _shinePath.Data = shine;
        _outlinePath.Data = _look == PullLook.Cloud ? geo : null;
        _neckPath.Opacity = _shinePath.Opacity = _outlinePath.Opacity = Math.Clamp(_alpha.X * (_strand.Broken ? 1 : Math.Min(1, k * 1.6)), 0, 1);
        return outlines;
    }

    private static Point Quad(Point p0, Point p1, Point p2, double t)
    {
        double u = 1 - t;
        return new Point(u * u * p0.X + 2 * u * t * p1.X + t * t * p2.X, u * u * p0.Y + 2 * u * t * p1.Y + t * t * p2.Y);
    }

    // ================================================================ preview / debug

    public void Preview()
    {
        Update(new MediaInfo(true, "Liquid Dreams", "LiquidBar", "Preview", true, true, true, 74, 212, DemoArt(), null, "preview"));
        SetState(State.Expanded);
    }

    /// <summary>Debug only: render poses to PNG files so the look can be checked headlessly.</summary>
    public async System.Threading.Tasks.Task DebugSnapshotsAsync(string folder, byte[]? art)
    {
        Directory.CreateDirectory(folder);
        async System.Threading.Tasks.Task Shot(string name)
        {
            await System.Threading.Tasks.Task.Delay(1600);
            _collapseTimer.Stop();
            var bmp = new RenderTargetBitmap((int)CanvasW * 2, (int)CanvasH * 2, 192, 192, PixelFormats.Pbgra32);
            var bg = new DrawingVisual();
            using (var dc = bg.RenderOpen())
            {
                // Stand-in for the blurred desktop behind the glass.
                dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x1E, 0x2A, 0x5A), Color.FromRgb(0xC8, 0x5A, 0x7A), 25), null, new Rect(0, 0, CanvasW, CanvasH));
                dc.DrawEllipse(new RadialGradientBrush(Color.FromArgb(0xB0, 0xFF, 0xC0, 0x60), Colors.Transparent), null, new Point(CanvasW * 0.75, CanvasH * 0.8), 180, 140);
            }
            bmp.Render(bg);
            if (_shadow?.Content is Visual sv) bmp.Render(sv);
            bmp.Render(_root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(System.IO.Path.Combine(folder, name + ".png"));
            enc.Save(fs);
        }

        Update(new MediaInfo(true, "Midnight City", "M83", "Hurry Up, We're Dreaming", true, true, true, 74, 243, art, null, "snap"));
        _collapseTimer.Stop();
        await Shot("1-compact");
        SetState(State.Nub);
        await Shot("2-nub");
        SetState(State.Expanded);
        await Shot("3-expanded");
        _neck.Snap(1); _tx.Snap(30); _ty.Snap(-70); _sx.Target = 0.95; _sy.Target = 1.07; Kick();
        await Shot("4-pulling");
        _tx.Target = 0; _ty.Target = 0; _sx.Target = 1; _sy.Target = 1; Kick();
    }

    /// <summary>Debug only: script cursor paths through the real drag code and save film strips.</summary>
    public async System.Threading.Tasks.Task DebugPullFilmAsync(string folder, byte[]? art)
    {
        Directory.CreateDirectory(folder);
        Update(new MediaInfo(true, "Midnight City", "M83", "Hurry Up, We're Dreaming", true, true, true, 74, 243, art, null, "snap"));
        _taskbarHidden = false;   // show it even if the taskbar is auto-hidden right now
        PlaceDocked();
        Visibility = Visibility.Visible;
        SetState(State.Expanded);
        await System.Threading.Tasks.Task.Delay(1500);

        async System.Threading.Tasks.Task Run(string name, Func<double, Vector?> path, double seconds)
        {
            _collapseTimer.Stop();
            SetState(State.Expanded);
            await System.Threading.Tasks.Task.Delay(900);
            double startX = _winX, startY = _winY;
            _pressed = true; _dragging = false;
            _debugCursor = new Point(0, 0);
            _pressCursor = new Point(0, 0);
            _pressWindow = new Point(_winX, _winY);
            _pressOffset = new Point(_tx.X, _ty.X);
            var frames = new List<BitmapSource>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool released = false;
            int n = 0;
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                var v = path(sw.Elapsed.TotalSeconds);
                if (v is Vector off)
                {
                    var c = new Point(off.X * _scale, off.Y * _scale);
                    _debugCursor = c;
                    DragTo(c);
                }
                else if (!released) { released = true; EndDrag(); }
                Kick();
                await System.Threading.Tasks.Task.Delay(1);
                if (_glass != null) { var shot = await GrabScreenAsync(startX, startY); if (shot != null) frames.Add(shot); }
                else if (n++ % 3 == 0) frames.Add(Frame((_winX - startX) / _scale, (_winY - startY) / _scale));
            }
            if (!released) EndDrag();
            _debugCursor = null;

            const int cols = 8;
            double tw = CanvasW * 0.4, th = (CanvasH + 60) * 0.4;
            int rows = (frames.Count + cols - 1) / cols;
            var sheet = new DrawingVisual();
            using (var dc = sheet.RenderOpen())
                for (int i = 0; i < frames.Count; i++)
                    dc.DrawImage(frames[i], new Rect(i % cols * tw, i / cols * th, tw, th));
            var bmp = new RenderTargetBitmap((int)(cols * tw), (int)(rows * th), 96, 96, PixelFormats.Pbgra32);
            bmp.Render(sheet);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(System.IO.Path.Combine(folder, name + ".png"))) enc.Save(fs);

            if (_detached) Redock();
            await System.Threading.Tasks.Task.Delay(1200);
        }

        // Real screen grab: the glass is a GPU shader over live desktop pixels, which off-screen
        // renders can't show. Freeze the backdrop, let the window be captured, grab, restore.
        async System.Threading.Tasks.Task<BitmapSource?> GrabScreenAsync(double sx, double sy, double scale = 0.4)
        {
            if (_hwnd == IntPtr.Zero) return null;
            await System.Threading.Tasks.Task.Delay(30);
            int pw = (int)(CanvasW * _scale), ph = (int)((CanvasH + 60) * _scale);
            using var bmp = new System.Drawing.Bitmap(pw, ph);
            using (var gr = System.Drawing.Graphics.FromImage(bmp)) gr.CopyFromScreen((int)sx, (int)sy, 0, 0, bmp.Size);
            var hb = bmp.GetHbitmap();
            try
            {
                var src = Imaging.CreateBitmapSourceFromHBitmap(hb, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                var tile = new TransformedBitmap(src, new ScaleTransform(scale / _scale, scale / _scale));
                tile.Freeze();
                return tile;
            }
            finally { Native.DeleteObject(hb); }
        }

        BitmapSource Frame(double ox, double oy)
        {
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen())
            {
                dc.PushTransform(new ScaleTransform(0.4, 0.4));
                dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x1E, 0x2A, 0x5A), Color.FromRgb(0xC8, 0x5A, 0x7A), 25), null, new Rect(0, 0, CanvasW, CanvasH + 60));
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0xC0, 0x10, 0x12, 0x18)), null, new Rect(0, CanvasH, CanvasW, 60)); // the taskbar
                dc.DrawRectangle(new VisualBrush(_root) { Stretch = Stretch.Fill, Viewbox = new Rect(0, 0, CanvasW, CanvasH), ViewboxUnits = BrushMappingMode.Absolute }, null, new Rect(ox, oy, CanvasW, CanvasH));
                dc.DrawRectangle(null, new Pen(Brushes.Black, 3), new Rect(0, 0, CanvasW, CanvasH + 60));
            }
            var tile = new RenderTargetBitmap((int)(CanvasW * 0.4), (int)((CanvasH + 60) * 0.4), 96, 96, PixelFormats.Pbgra32);
            tile.Render(v);
            tile.Freeze();
            return tile;
        }

        if (Enum.TryParse<PullLook>(Environment.GetEnvironmentVariable("LIQUIDBAR_PULL_LOOK"), out var look)) SettingsStore.Current.PullLook = look;
        if (_glass != null)
        {
            await System.Threading.Tasks.Task.Delay(600);
            var still = await GrabScreenAsync(_winX, _winY, 1.0);
            if (still != null)
            {
                var enc0 = new PngBitmapEncoder();
                enc0.Frames.Add(BitmapFrame.Create(still));
                using var fs0 = File.Create(System.IO.Path.Combine(folder, "0-still.png"));
                enc0.Save(fs0);
            }
        }
        await Run("1-slow-pull", t => t < 3.4 ? new Vector(60 * t / 3.4, -380 * t / 3.4) : null, 5.2);
        await Run("2-fast-yank", t => t < 0.12 ? new Vector(0, -260 * t / 0.12) : t < 1.0 ? new Vector(0, -260) : null, 1.5);
        await Run("3-let-go", t => t < 0.7 ? new Vector(14 * t, -110 * t / 0.7) : null, 1.8);
    }

    /// <summary>Generated album cover for previews and debug renders.</summary>
    public static byte[] DemoArt()
    {
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x2B, 0x0F, 0x4C), Color.FromRgb(0xFF, 0x4F, 0x8B), 60), null, new Rect(0, 0, 240, 240));
            dc.DrawEllipse(new RadialGradientBrush(Color.FromRgb(0xFF, 0xB3, 0x47), Color.FromArgb(0, 0xFF, 0x6A, 0x3D)), null, new Point(150, 150), 90, 90);
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x60, 0x10, 0x05, 0x25)), null, new Rect(0, 176, 240, 64));
            for (int i = 0; i < 6; i++)
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x90, 0x1A, 0x08, 0x30)), null, new Rect(20 + i * 36, 120 - i * 9, 22, 60 + i * 9));
        }
        var bmp = new RenderTargetBitmap(240, 240, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    public void Shutdown()
    {
        _collapseTimer.Stop();
        _clock.Stop();
        if (_animating) CompositionTarget.Rendering -= OnRendering;
        StopMeter();
        _shadow?.Close();
        _capture?.Dispose();
        Close();
    }
}

