using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace LiquidBar;

/// <summary>
/// A liquid-glass island hanging from the top-centre of the main screen, like a phone's
/// Dynamic Island. It rests as a small pill (the time, or album art and a level meter while
/// music plays) and opens into a panel with a tab row when the pointer reaches it.
/// Never takes focus, stays click-through outside its shape and hides over fullscreen apps.
/// </summary>
internal sealed class TopNotch : Window
{
    private sealed class Spring
    {
        public double X, V, Target;
        private readonly double _k, _c;
        public Spring(double x, double k, double c) { X = Target = x; _k = k; _c = c; }
        public bool Step(double dt)
        {
            double a = _k * (Target - X) - _c * V;
            V += a * dt;
            X += V * dt;
            if (Math.Abs(Target - X) < 0.05 && Math.Abs(V) < 0.05) { X = Target; V = 0; return false; }
            return true;
        }
    }

    private enum State { Idle, Compact, Expanded, Hud }
    private const double HudW = 300, HudH = 40;

    private static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly FontFamily Display = new("Segoe UI Variable Display, Segoe UI");
    private static readonly FontFamily Text = new("Segoe UI Variable Text, Segoe UI");

    private const double CanvasW = 560, CanvasH = 400;
    private const double IdleW = 136, IdleWideW = 196, IdleH = 30;
    private const double CmpW = 320, CmpH = 36;
    private const int Bars = 6;

    // Extra life: weather on the resting pill, a scrolling title, a rim that pulses with the
    // beat, blurred album art behind the open player, and a little swell as the pointer nears.
    private readonly StackPanel _idleRow = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
    private readonly TextBlock _idleWx = new() { FontFamily = new FontFamily("Segoe UI Symbol"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 4, 0) };
    private readonly TextBlock _idleTemp = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.85 };
    private readonly Canvas _marquee = new() { ClipToBounds = true, Height = 18, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _marqueeText = new() { FontSize = 12.5, FontWeight = FontWeights.SemiBold };
    private double _marqueeX;
    private readonly Border _beatRim = new() { IsHitTestVisible = false, BorderThickness = new Thickness(1.6, 0, 1.6, 1.6), Opacity = 0 };
    private readonly Image _artGlow = new() { Stretch = Stretch.UniformToFill, IsHitTestVisible = false, Opacity = 0, Margin = new Thickness(-40) };
    private double _beat;
    private bool _near;
    private DateTime _wxAskedAt = DateTime.MinValue;
    private const double ExpR = 30;

    private readonly Spring _w = new(IdleW, 300, 24), _h = new(IdleH, 210, 19), _r = new(IdleH / 2, 260, 26);
    private readonly Spring _idleO = new(1, 420, 40), _cmpO = new(0, 420, 40), _expO = new(0, 260, 30), _hudO = new(0, 420, 40);

    // Pop-ups (volume, microphone) shown briefly in the island.
    private readonly Grid _hud = new() { IsHitTestVisible = false };
    private readonly TextBlock _hudGlyph = new(), _hudText = new();
    private readonly Border _hudTrack = new(), _hudFill = new();
    private readonly DispatcherTimer _hudTimer = new() { Interval = TimeSpan.FromMilliseconds(1600) };
    private float _lastVol = -1; private bool _lastMuted;
    private DateTime _volCheckedAt = DateTime.MinValue, _callCheckedAt = DateTime.MinValue;

    // Microphone: Ctrl+Alt+M mutes it; an app recording from it counts as a call.
    private const int HotkeyId = 0x4C42;
    private bool _micMuted;
    private readonly TextBlock _micBadge = new() { Text = "\uEC54", Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x5E, 0x5E)), FontSize = 12, Margin = new Thickness(14, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    private List<string> _callApps = new();
    private DateTime _callSince;
    private readonly StackPanel _cmpCall = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    private readonly TextBlock _callText = new() { FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _callGlyph = new() { Text = "\uE720", FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0x5A, 0xD1, 0x9A)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    private StackPanel? _cmpEqPanel;

    // Lyrics
    private readonly TextBlock _lyric = new() { FontSize = 12.5, Opacity = 0.9, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 8, 0, 0), Height = 18 };
    private List<Lyrics.Line>? _lyrics;
    private string _lyricsKey = "";

    private readonly Canvas _root = new() { Width = CanvasW, Height = CanvasH };
    private readonly Border _card = new();          // hit area + fallback fill, sized to the island
    private readonly Grid _content = new();
    private readonly RectangleGeometry _clip = new();
    private readonly Grid _idle = new(), _compact = new(), _expanded = new();
    private readonly StackPanel _tabRow = new() { Orientation = Orientation.Horizontal };
    private readonly Grid _pageHost = new();
    private readonly List<NotchPage> _pages = new();
    private readonly List<System.Windows.Shapes.Ellipse> _tabDots = new();
    private int _page = -1, _shelfIndex;
    private readonly Border _tint = new() { IsHitTestVisible = false };
    private string _surface = "";
    private bool _solid;
    private bool _maximizedHere;
    private DateTime _maxCheckedAt = DateTime.MinValue;
    private readonly NotchClipboard _clipboard = new();
    private readonly NotchShelf _shelf = new();
    private readonly TextBlock _clock = new();

    // Music
    private readonly Border _cmpArt = new(), _expArt = new();
    private readonly TextBlock _title = new(), _artist = new(), _elapsed = new(), _remain = new();
    private readonly TextBlock _playGlyph = new();
    private readonly Rectangle[] _cmpEq = new Rectangle[Bars];
    private readonly Canvas _wave = new() { Height = 22, Tag = "interactive" };
    private readonly Path _waveDone = new() { StrokeThickness = 3, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
    private readonly Line _waveRest = new() { StrokeThickness = 3, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    private readonly Ellipse _knob = new() { Width = 12, Height = 12, Fill = Brushes.White };
    private readonly SolidColorBrush _accent = new(AlbumColors.Fallback);
    private readonly double[] _bars = new double[Bars];
    private double _wavePhase;

    // Glass
    private Image? _glassImg;
    private GlassEffect? _glass;
    private BackdropCapture? _capture;
    private WriteableBitmap? _backdrop, _frost;
    private bool _haveBackdrop;

    private IntPtr _hwnd;
    private double _scale = 1, _winX, _winY;
    private State _state = State.Idle;
    private MediaInfo _media = MediaInfo.None;
    private string _artKey = "\0";
    private double _pos, _dur;
    private bool _playing;
    private DateTime _posStamp = DateTime.UtcNow;
    private bool _animating, _hidden;
    private TimeSpan _lastRender;
    private string _regionKey = "";
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private System.Drawing.Point _lastCursor;
    private DateTime _caughtAt = DateTime.MinValue;
    private bool _passThrough;
    private readonly DispatcherTimer _collapse = new() { Interval = TimeSpan.FromMilliseconds(450) };

    public TopNotch()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        Width = CanvasW; Height = CanvasH;
        Left = -32000; Top = -32000;
        FontFamily = Text;
        Foreground = Brushes.White;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);

        BuildVisuals();
        InitGlass();
        Content = _root;

        // Hover is judged from the pointer position: reshaping the window region makes WPF report
        // false mouse-leaves while the pointer is still inside.
        _card.MouseEnter += (_, _) => { _collapse.Stop(); SetState(State.Expanded); };
        _collapse.Tick += (_, _) => { _collapse.Stop(); if (!PointerOver()) SetState(RestState()); };

        // Files dragged to the top of the screen open the shelf.
        AllowDrop = true;
        DragEnter += OnDrag;
        DragOver += OnDrag;
        Drop += (_, e) => { if (NotchShelf.HasFiles(e.Data)) { _shelf.Drop(e.Data); SetState(State.Expanded); } e.Handled = true; };
        _poll.Tick += (_, _) => Poll();
        _poll.Start();
        Show();
    }

    // ================================================================ building

    private void BuildVisuals()
    {
        _card.CornerRadius = new CornerRadius(0);
        _card.Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        _root.Children.Add(_card);

        _content.Clip = _clip;
        _content.IsHitTestVisible = true;
        _root.Children.Add(_content);

        // Idle: the time.
        _clock.FontFamily = Display;
        _clock.FontSize = 13.5;
        _clock.FontWeight = FontWeights.SemiBold;
        _clock.VerticalAlignment = VerticalAlignment.Center;
        _clock.IsHitTestVisible = false;
        _idleRow.Children.Add(_clock);
        _idleRow.Children.Add(_idleWx);
        _idleRow.Children.Add(_idleTemp);
        _idle.Children.Add(_idleRow);
        _micBadge.FontFamily = Icons;
        _idle.Children.Add(_micBadge);
        _idle.Width = IdleW; _idle.Height = IdleH;
        _idle.HorizontalAlignment = HorizontalAlignment.Center;
        _idle.VerticalAlignment = VerticalAlignment.Top;

        // Compact: art on the left, level bars on the right.
        _compact.Width = CmpW; _compact.Height = CmpH;
        _compact.HorizontalAlignment = HorizontalAlignment.Center;
        _compact.VerticalAlignment = VerticalAlignment.Top;
        _compact.IsHitTestVisible = false;
        Art(_cmpArt, 24, 7);
        _cmpArt.HorizontalAlignment = HorizontalAlignment.Left;
        _cmpArt.Margin = new Thickness(14, 0, 0, 0);
        _compact.Children.Add(_cmpArt);
        var eq = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        eq.Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = Colors.White, BlurRadius = 8, ShadowDepth = 0, Opacity = 0.55 };
        for (int i = 0; i < Bars; i++)
        {
            _cmpEq[i] = new Rectangle { Width = 3, Height = 4, RadiusX = 1.5, RadiusY = 1.5, Fill = _accent, Margin = new Thickness(1.5, 0, 1.5, 0), VerticalAlignment = VerticalAlignment.Center };
            eq.Children.Add(_cmpEq[i]);
        }
        _compact.Children.Add(eq);
        // Title and artist scroll between the art and the bars when they do not fit.
        _marquee.Margin = new Thickness(48, 0, 70, 0);
        _marquee.Children.Add(_marqueeText);
        _compact.Children.Add(_marquee);
        _cmpEqPanel = eq;
        _callGlyph.FontFamily = Icons;
        _cmpCall.Children.Add(_callGlyph);
        _cmpCall.Children.Add(_callText);
        _compact.Children.Add(_cmpCall);

        BuildExpanded();

        _content.Children.Add(_tint);
        _artGlow.Effect = new System.Windows.Media.Effects.BlurEffect { Radius = 36, RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance };
        _content.Children.Add(_artGlow);
        _beatRim.BorderBrush = _accent;
        _content.Children.Add(_beatRim);
        _content.Children.Add(_idle);
        _content.Children.Add(_compact);
        _content.Children.Add(_expanded);
        BuildHud();
        _content.Children.Add(_hud);
    }

    private void BuildExpanded()
    {
        _expanded.HorizontalAlignment = HorizontalAlignment.Center;
        _expanded.VerticalAlignment = VerticalAlignment.Top;
        var stack = new Grid { Margin = new Thickness(20, 10, 20, 12) };
        stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        stack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _expanded.Children.Add(stack);

        // Tab row: one icon per page, the open one marked with a dot. Settings on the far right.
        var tabs = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 8) };
        var gear = IconButton("\uE713", 14, 28, () => App.ShowSettings());
        DockPanel.SetDock(gear, Dock.Right);
        tabs.Children.Add(gear);
        DockPanel.SetDock(_tabRow, Dock.Left);
        tabs.Children.Add(_tabRow);
        Grid.SetRow(tabs, 0);
        stack.Children.Add(tabs);
        Grid.SetRow(_pageHost, 1);
        stack.Children.Add(_pageHost);

        _pages.Add(new NotchPage { Glyph = "\uE8D6", Name = "Music", View = BuildMusic(), Height = () => _lyrics != null ? 130 : 104 });
        _pages.Add(new NotchDashboard(_accent).Page);
        _pages.Add(_clipboard.Page);
        _shelfIndex = _pages.Count;
        _pages.Add(_shelf.Page);
        _pages.Add(new NotchMixer(_accent).Page);
        _pages.Add(new NotchApps().Page);
        _pages.Add(new NotchWallpaper().Page);
        foreach (var page in _pages)
        {
            page.View.Visibility = Visibility.Collapsed;
            _pageHost.Children.Add(page.View);
            int index = _pageHost.Children.Count - 1;
            var dot = new System.Windows.Shapes.Ellipse { Width = 4, Height = 4, Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, Opacity = 0 };
            var col = new StackPanel();
            var glyph = NotchUi.Glyph(page.Glyph, 14);
            glyph.Margin = new Thickness(0, 6, 0, 2);
            col.Children.Add(glyph);
            col.Children.Add(dot);
            var tab = NotchUi.IconButton(col, 30, () => ShowPage(index));
            tab.CornerRadius = new CornerRadius(9);
            tab.ToolTip = page.Name;
            _tabDots.Add(dot);
            _tabRow.Children.Add(tab);
        }
        ShowPage(0, quiet: true);
    }

    private void BuildHud()
    {
        _hud.Width = HudW; _hud.Height = HudH;
        _hud.HorizontalAlignment = HorizontalAlignment.Center;
        _hud.VerticalAlignment = VerticalAlignment.Top;
        var row = new DockPanel { Margin = new Thickness(16, 0, 18, 0), VerticalAlignment = VerticalAlignment.Center };
        _hudGlyph.FontFamily = Icons; _hudGlyph.FontSize = 15; _hudGlyph.Width = 22; _hudGlyph.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(_hudGlyph, Dock.Left);
        row.Children.Add(_hudGlyph);
        _hudText.FontSize = 12.5; _hudText.FontWeight = FontWeights.SemiBold; _hudText.VerticalAlignment = VerticalAlignment.Center; _hudText.Margin = new Thickness(6, 0, 12, 0);
        DockPanel.SetDock(_hudText, Dock.Left);
        row.Children.Add(_hudText);
        var bar = new Grid { Height = 6, VerticalAlignment = VerticalAlignment.Center };
        _hudTrack.CornerRadius = new CornerRadius(3); _hudTrack.Background = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255));
        _hudFill.CornerRadius = new CornerRadius(3); _hudFill.Background = Brushes.White;
        _hudFill.RenderTransformOrigin = new Point(0, 0.5); _hudFill.RenderTransform = new ScaleTransform(1, 1);
        bar.Children.Add(_hudTrack); bar.Children.Add(_hudFill);
        row.Children.Add(bar);
        _hud.Children.Add(row);
        _hudTimer.Tick += (_, _) => { _hudTimer.Stop(); if (_state == State.Hud) SetState(RestState()); };
    }

    /// <summary>Flash a short message (volume, microphone) in the island, unless it is open.</summary>
    private void ShowHud(string glyph, string text, double? fraction, Color? color = null)
    {
        if (_state == State.Expanded || _hidden) return;
        _hudGlyph.Text = glyph;
        _hudGlyph.Foreground = color is Color c ? new SolidColorBrush(c) : Brushes.White;
        _hudText.Text = text;
        _hudTrack.Visibility = _hudFill.Visibility = fraction == null ? Visibility.Collapsed : Visibility.Visible;
        if (fraction is double f) ((ScaleTransform)_hudFill.RenderTransform).ScaleX = Math.Clamp(f, 0.02, 1);
        if (_state != State.Hud) SetState(State.Hud);
        _hudTimer.Stop(); _hudTimer.Start();
    }

    /// <summary>Volume changes and calls, checked a few times a second.</summary>
    private void WatchAudio()
    {
        var now = DateTime.UtcNow;
        if ((now - _volCheckedAt).TotalMilliseconds >= 120)
        {
            _volCheckedAt = now;
            if (AudioVolume.Peek(out var level, out var muted))
            {
                bool changed = _lastVol >= 0 && (Math.Abs(level - _lastVol) > 0.004 || muted != _lastMuted);
                _lastVol = level; _lastMuted = muted;
                if (changed)
                {
                    string g = muted || level == 0 ? "\uE74F" : level < 0.34 ? "\uE993" : level < 0.67 ? "\uE994" : "\uE995";
                    ShowHud(g, muted ? "Muted" : $"{Math.Round(level * 100)}%", muted ? 0 : level);
                }
            }
        }
        if ((now - _callCheckedAt).TotalMilliseconds >= 1000)
        {
            _callCheckedAt = now;
            var apps = AudioSessions.ActiveCapture((uint)Environment.ProcessId);
            bool was = _callApps.Count > 0, isOn = apps.Count > 0;
            if (isOn && !was) _callSince = now;
            _callApps = apps;
            _micMuted = AudioVolume.GetMicMute();
            _micBadge.Visibility = _micMuted ? Visibility.Visible : Visibility.Collapsed;
            if (isOn != was && _state != State.Expanded && _state != State.Hud) SetState(RestState());
        }
        bool call = _callApps.Count > 0;
        _cmpCall.Visibility = call ? Visibility.Visible : Visibility.Collapsed;
        _cmpArt.Visibility = call ? Visibility.Collapsed : Visibility.Visible;
        if (_cmpEqPanel != null) _cmpEqPanel.Visibility = call ? Visibility.Collapsed : Visibility.Visible;
        if (call)
        {
            _callGlyph.Text = _micMuted ? "\uEC54" : "\uE720";
            _callGlyph.Foreground = new SolidColorBrush(_micMuted ? Color.FromRgb(0xFF, 0x5E, 0x5E) : Color.FromRgb(0x5A, 0xD1, 0x9A));
            _callText.Text = $"{_callApps[0]}  ·  {Fmt((now - _callSince).TotalSeconds)}";
        }
    }

    private void ToggleMic()
    {
        bool mute = !AudioVolume.GetMicMute();
        if (!AudioVolume.SetMicMute(mute)) { ShowHud("\uE720", "No microphone", null); return; }
        _micMuted = mute;
        _micBadge.Visibility = mute ? Visibility.Visible : Visibility.Collapsed;
        ShowHud(mute ? "\uEC54" : "\uE720", mute ? "Microphone off" : "Microphone on", null,
            mute ? Color.FromRgb(0xFF, 0x5E, 0x5E) : Color.FromRgb(0x5A, 0xD1, 0x9A));
    }

    private FrameworkElement BuildMusic()
    {
        var music = new StackPanel();
        var row = new DockPanel();
        Art(_expArt, 58, 14);
        _expArt.Margin = new Thickness(0, 0, 14, 0);
        DockPanel.SetDock(_expArt, Dock.Left);
        row.Children.Add(_expArt);

        var transport = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        transport.Children.Add(IconButton("\uE892", 15, 34, () => Command("previous")));
        _playGlyph.Text = "\uE768";
        transport.Children.Add(IconButton(_playGlyph, 20, 42, () => Command("playpause"), filled: true));
        transport.Children.Add(IconButton("\uE893", 15, 34, () => Command("next")));
        DockPanel.SetDock(transport, Dock.Right);
        row.Children.Add(transport);

        var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        _title.FontFamily = Display; _title.FontSize = 17; _title.FontWeight = FontWeights.SemiBold;
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _artist.FontSize = 13; _artist.Opacity = 0.72; _artist.TextTrimming = TextTrimming.CharacterEllipsis;
        meta.Children.Add(_title);
        meta.Children.Add(_artist);
        row.Children.Add(meta);
        music.Children.Add(row);

        // Wavy progress with times.
        var prog = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        prog.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        prog.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        prog.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        _elapsed.FontSize = 11.5; _elapsed.Opacity = 0.7; _elapsed.VerticalAlignment = VerticalAlignment.Center;
        _remain.FontSize = 11.5; _remain.Opacity = 0.7; _remain.VerticalAlignment = VerticalAlignment.Center; _remain.TextAlignment = TextAlignment.Right;
        Grid.SetColumn(_elapsed, 0); Grid.SetColumn(_wave, 1); Grid.SetColumn(_remain, 2);
        _waveDone.Stroke = _accent;
        _waveRest.Stroke = new SolidColorBrush(Color.FromArgb(0x50, 255, 255, 255));
        _wave.Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        _wave.Children.Add(_waveRest);
        _wave.Children.Add(_waveDone);
        _wave.Children.Add(_knob);
        _wave.MouseLeftButtonDown += (_, e) =>
        {
            if (_dur <= 0 || _wave.ActualWidth <= 0) return;
            double f = Math.Clamp(e.GetPosition(_wave).X / _wave.ActualWidth, 0, 1);
            _pos = f * _dur; _posStamp = DateTime.UtcNow;
            _ = App.Media.SeekAsync(_pos);
            App.PushMediaSoon();
            e.Handled = true;
        };
        prog.Children.Add(_elapsed); prog.Children.Add(_wave); prog.Children.Add(_remain);
        music.Children.Add(prog);
        _lyric.Foreground = _accent;
        music.Children.Add(_lyric);
        return music;
    }

    private void ShowPage(int index, bool quiet = false)
    {
        if (!quiet && index == _page) return;
        if (_page >= 0 && _page < _pages.Count && _page != index)
        {
            _pages[_page].View.Visibility = Visibility.Collapsed;
            _pages[_page].Hidden?.Invoke();
        }
        _page = index;
        var page = _pages[index];
        page.View.Visibility = Visibility.Visible;
        for (int i = 0; i < _tabDots.Count; i++) _tabDots[i].Opacity = i == index ? 1 : 0;
        if (_state == State.Expanded) { page.Shown?.Invoke(); SetState(State.Expanded); }
    }

    /// <summary>Open size for the current page: tab row, the page, padding.</summary>
    private (double W, double H) ExpandedSize()
    {
        var page = _pages[_page];
        return (page.Width, 10 + 36 + page.Height() + 12);
    }
    private static void Art(Border b, double size, double radius)
    {
        b.Width = b.Height = size;
        b.CornerRadius = new CornerRadius(radius);
        b.VerticalAlignment = VerticalAlignment.Center;
        b.Background = new LinearGradientBrush(Color.FromRgb(0x5A, 0x6C, 0xA8), Color.FromRgb(0x2A, 0x2F, 0x4A), 45);
        b.BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255));
        b.BorderThickness = new Thickness(0.8);
    }

    private static Border IconButton(string glyph, double fontSize, double size, Action onClick) =>
        IconButton(new TextBlock { Text = glyph }, fontSize, size, onClick);

    private static Border IconButton(TextBlock glyph, double fontSize, double size, Action onClick, bool filled = false)
    {
        glyph.FontFamily = Icons;
        glyph.FontSize = fontSize;
        glyph.HorizontalAlignment = HorizontalAlignment.Center;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        var rest = filled ? new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255)) : new SolidColorBrush(Color.FromArgb(0x01, 255, 255, 255));
        var hover = new SolidColorBrush(Color.FromArgb(filled ? (byte)0x50 : (byte)0x24, 255, 255, 255));
        var b = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = rest,
            Child = glyph, Tag = "interactive", Cursor = Cursors.Hand, Margin = new Thickness(2, 0, 2, 0),
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1),
        };
        b.MouseEnter += (_, _) => b.Background = hover;
        b.MouseLeave += (_, _) => { b.Background = rest; ((ScaleTransform)b.RenderTransform).ScaleX = ((ScaleTransform)b.RenderTransform).ScaleY = 1; };
        b.MouseLeftButtonDown += (_, e) => { ((ScaleTransform)b.RenderTransform).ScaleX = ((ScaleTransform)b.RenderTransform).ScaleY = 0.92; e.Handled = true; };
        b.MouseLeftButtonUp += (_, e) =>
        {
            ((ScaleTransform)b.RenderTransform).ScaleX = ((ScaleTransform)b.RenderTransform).ScaleY = 1;
            e.Handled = true;
            onClick();
        };
        return b;
    }

    private void InitGlass()
    {
        if (Environment.GetEnvironmentVariable("LIQUIDBAR_NO_GLASS") == "1") { Fallback(); return; }
        var ps = LiquidGlass.Compile();
        if (ps == null) { Fallback(); return; }
        _glass = new GlassEffect(ps) { Frost = new ImageBrush(new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgra32, null)) };
        _glassImg = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false, Effect = _glass,
                                Source = new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgra32, null) };
        _root.Children.Insert(0, _glassImg);
        _capture = new BackdropCapture();
        _capture.Frame += (buf, small, sw, sh, r) => Dispatcher.BeginInvoke(() => OnBackdrop(buf, small, sw, sh, r));
    }

    private static Color Hex(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    /// <summary>Glass (bent and frosted), tinted glass, or a solid fill, from the settings.</summary>
    private void ApplySurface()
    {
        string key = SettingsStore.Current.IslandSurface ?? "Glass";
        if (key == _surface) return;
        _surface = key;
        _solid = key is "Black" or "PureBlack" or "Graphite" || _glass == null || key.StartsWith("Picture:");
        if (key.StartsWith("Picture:") && PictureBrush(key["Picture:".Length..]) is Brush picture)
        {
            // A picture of the user's own (clouds, sky…), darkened toward the bottom so text reads.
            _card.Background = picture;
            _card.BorderBrush = new LinearGradientBrush(Hex(0x10FFFFFF), Hex(0x40FFFFFF), 90);
            _card.BorderThickness = new Thickness(1, 0, 1, 1);
            if (_glassImg != null) _glassImg.Visibility = Visibility.Collapsed;
            _capture?.Stop();
            _tint.Background = new LinearGradientBrush(Hex(0x40000000), Hex(0x8C000000), 90);
        }
        else if (_solid)
        {
            _card.Background = key switch
            {
                "PureBlack" => Brushes.Black,
                "Graphite" => new LinearGradientBrush(Hex(0xFF3A3C42), Hex(0xFF24262B), 90),
                _ => new SolidColorBrush(Hex(0xF4121318)),
            };
            _card.BorderBrush = key == "PureBlack" ? null : new LinearGradientBrush(Hex(0x10FFFFFF), Hex(0x38FFFFFF), 90);
            _card.BorderThickness = new Thickness(1, 0, 1, 1);
            if (_glassImg != null) _glassImg.Visibility = Visibility.Collapsed;
            _capture?.Stop();
            _tint.Background = null;
        }
        else
        {
            _card.Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            _card.BorderBrush = null;
            _card.BorderThickness = new Thickness(0);
            if (_glassImg != null) _glassImg.Visibility = Visibility.Visible;
            _tint.Background = key switch
            {
                "Acrylic" => new SolidColorBrush(Hex(0x16FFFFFF)),
                "Candy" => new LinearGradientBrush(Hex(0x66FF6FAE), Hex(0x5566A6FF), 0),
                "Rose" => new SolidColorBrush(Hex(0x5CE0457B)),
                "Lavender" => new SolidColorBrush(Hex(0x5C9F86FF)),
                "Peach" => new SolidColorBrush(Hex(0x5CFF9E6B)),
                "Sakura" => new SolidColorBrush(Hex(0x5CF7A8C8)),
                _ => null,
            };
        }
        Kick();
    }

    /// <summary>Folder of pictures offered as island surfaces.</summary>
    public static string SurfaceDir => System.IO.Path.Combine(SettingsStore.LocalDir, "surfaces");

    /// <summary>Wallpapers that ship with LiquidBar (also offered as island surfaces).</summary>
    public static string BuiltInDir => System.IO.Path.Combine(AppContext.BaseDirectory, "wallpapers");

    private static Brush? PictureBrush(string file)
    {
        try
        {
            var path = System.IO.Path.Combine(SurfaceDir, System.IO.Path.GetFileName(file));
            if (!System.IO.File.Exists(path)) path = System.IO.Path.Combine(BuiltInDir, System.IO.Path.GetFileName(file));
            if (!System.IO.File.Exists(path)) return null;
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.UriSource = new Uri(path);
            img.DecodePixelWidth = 1100;
            img.EndInit();
            img.Freeze();
            return new ImageBrush(img) { Stretch = Stretch.UniformToFill, AlignmentY = AlignmentY.Center };
        }
        catch { return null; }
    }

    private void Fallback() => _card.Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x10, 0x11, 0x16));

    // ================================================================ window

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        var ex = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        ex |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        AddClipboardFormatListener(_hwnd);
        // Ctrl+Alt+M mutes the microphone in every app.
        if (!RegisterHotKey(_hwnd, HotkeyId, 0x0002 | 0x0001 | 0x4000 /* CTRL | ALT | NOREPEAT */, 0x4D /* M */))
            App.Log(new Exception("Ctrl+Alt+M is taken by another app; microphone hotkey unavailable"));
        Place();
        Kick();
    }

    private void OnDrag(object sender, DragEventArgs e)
    {
        if (!NotchShelf.HasFiles(e.Data)) { e.Effects = DragDropEffects.None; e.Handled = true; return; }
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        _collapse.Stop();
        if (_page != _shelfIndex) ShowPage(_shelfIndex);
        if (_state != State.Expanded) SetState(State.Expanded);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x031D /* WM_CLIPBOARDUPDATE */) _clipboard.Changed();
        if (msg == 0x0312 /* WM_HOTKEY */ && wParam.ToInt32() == HotkeyId) { ToggleMic(); handled = true; }
        return IntPtr.Zero;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    /// <summary>Top-centre of the main screen.</summary>
    private void Place()
    {
        if (_hwnd == IntPtr.Zero) return;
        var mon = Native.MonitorFromPoint(new Native.POINT(0, 0), 1 /* MONITOR_DEFAULTTOPRIMARY */);
        var info = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfo(mon, ref info)) return;
        _scale = Native.GetDpiForWindow(_hwnd) / 96.0;
        if (_scale <= 0) _scale = 1;
        var m = info.rcMonitor;
        double x = m.Left + (m.Width - CanvasW * _scale) / 2, y = m.Top;
        if (Math.Abs(x - _winX) < 0.5 && Math.Abs(y - _winY) < 0.5 && _regionKey != "") return;
        _winX = x; _winY = y;
        Native.SetWindowPos(_hwnd, new IntPtr(-1) /* TOPMOST */, (int)Math.Round(x), (int)Math.Round(y),
            (int)Math.Round(CanvasW * _scale), (int)Math.Round(CanvasH * _scale), Native.SWP_NOACTIVATE);
        _regionKey = "";
    }

    /// <summary>
    /// Pointer on the island, or on the screen's top edge near it (the pill is narrow, and the
    /// screen above the main one would otherwise swallow a flick to the top).
    /// </summary>
    private bool PointerOver()
    {
        var p = System.Windows.Forms.Cursor.Position;
        var m = PrimaryRect();
        double cx = _winX + CanvasW * _scale / 2;
        bool atEdge = p.Y >= m.Top && p.Y <= m.Top + 2 && Math.Abs(p.X - cx) <= (_w.X / 2 + 40) * _scale;
        bool onCard = p.Y >= m.Top && p.Y <= m.Top + (_h.X + 8) * _scale && Math.Abs(p.X - cx) <= (_w.X / 2 + 8) * _scale;
        return atEdge || onCard;
    }

    /// <summary>
    /// A screen sits right above the main one, so a quick flick to the top would sail past the
    /// island. Crossing the edge where the island is holds the pointer there, like a wall; keep
    /// pushing up for a moment and it lets go.
    /// </summary>
    private void CatchAtEdge()
    {
        var p = System.Windows.Forms.Cursor.Position;
        var last = _lastCursor;
        _lastCursor = p;
        var m = PrimaryRect();
        if (p.Y >= m.Top + 60) { _passThrough = false; return; }
        if (_passThrough || p.Y >= m.Top) return;
        double cx = _winX + CanvasW * _scale / 2;
        bool inZone = Math.Abs(p.X - cx) <= (_w.X / 2 + 40) * _scale;
        bool crossed = last.Y >= m.Top && last.Y < m.Top + 400;
        bool held = (DateTime.UtcNow - _caughtAt).TotalMilliseconds < 300;
        if (!inZone || (!crossed && !held)) return;
        if (crossed && !held) _caughtAt = DateTime.UtcNow;
        else if ((DateTime.UtcNow - _caughtAt).TotalMilliseconds > 250) { _passThrough = true; return; }
        System.Windows.Forms.Cursor.Position = new System.Drawing.Point(p.X, m.Top);
        _lastCursor = new System.Drawing.Point(p.X, m.Top);
    }

    private void ShowWeather()
    {
        var w = NotchWeather.Last;
        if (w == null) return;
        _idleWx.Text = w.Icon;
        bool had = _idleTemp.Text.Length > 0;
        _idleTemp.Text = $"{w.Temp:0}°";
        if (!had && _state == State.Idle) SetState(State.Idle);
    }

    /// <summary>The pill swells a little as the pointer comes close, inviting a hover.</summary>
    private void UpdateNear()
    {
        var p = System.Windows.Forms.Cursor.Position;
        var m = PrimaryRect();
        double cx = _winX + CanvasW * _scale / 2;
        bool near = p.Y >= m.Top && p.Y <= m.Top + (_h.X + 70) * _scale && Math.Abs(p.X - cx) <= (_w.X / 2 + 90) * _scale;
        if (near == _near) return;
        _near = near;
        if (_state is State.Idle or State.Compact) SetState(_state);
    }

    private Native.RECT PrimaryRect()
    {
        var mon = Native.MonitorFromPoint(new Native.POINT(0, 0), 1);
        var info = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
        Native.GetMonitorInfo(mon, ref info);
        return info.rcMonitor;
    }

    /// <summary>Hover from the very top edge, fullscreen hiding, the idle clock.</summary>
    private void Poll()
    {
        if (_hwnd == IntPtr.Zero) return;
        var primary = Native.MonitorFromPoint(new Native.POINT(0, 0), 1);
        var settings = SettingsStore.Current;
        if (settings.TopNotchHideMaximized && (DateTime.UtcNow - _maxCheckedAt).TotalMilliseconds > 400)
        {
            _maxCheckedAt = DateTime.UtcNow;
            _maximizedHere = TaskbarEngine.MonitorsWithMaximizedWindow().Contains(primary);
        }
        else if (!settings.TopNotchHideMaximized) _maximizedHere = false;
        bool hide = TaskbarEngine.FullscreenMonitor() == primary || _maximizedHere;
        ApplySurface();
        if (hide != _hidden)
        {
            _hidden = hide;
            Visibility = hide ? Visibility.Hidden : Visibility.Visible;
            if (hide) _capture?.Stop(); else Kick();
        }
        if (_hidden) return;

        Place();
        _clock.Text = DateTime.Now.ToString("t");
        if ((DateTime.UtcNow - _wxAskedAt).TotalMinutes > 1)
        {
            _wxAskedAt = DateTime.UtcNow;
            _ = NotchWeather.GetAsync().ContinueWith(_ => Dispatcher.BeginInvoke(ShowWeather));
        }
        UpdateNear();
        CatchAtEdge();
        WatchAudio();

        if (PointerOver())
        {
            _collapse.Stop();
            if (_state != State.Expanded) SetState(State.Expanded);
        }
        else if (_state == State.Expanded && !_collapse.IsEnabled) _collapse.Start();
        if (_state == State.Expanded)
        {
            var (ew, eh) = ExpandedSize();
            if (Math.Abs(ew - _w.Target) > 0.5 || Math.Abs(eh - _h.Target) > 0.5) SetState(State.Expanded);
        }

        if (_playing) Tick();
    }

    // ================================================================ media

    public void Update(MediaInfo m)
    {
        _media = m;
        if (m.Active)
        {
            _title.Text = string.IsNullOrEmpty(m.Title) ? "Unknown" : m.Title;
            _artist.Text = m.Artist;
            var line = string.IsNullOrEmpty(m.Artist) ? _title.Text : $"{_title.Text}  —  {m.Artist}";
            if (_marqueeText.Text != line) { _marqueeText.Text = line; _marqueeX = 0; }
            _playing = m.Playing;
            _pos = m.Position; _dur = m.Duration; _posStamp = DateTime.UtcNow;
            _playGlyph.Text = m.Playing ? "" : "";
            if (m.TrackKey != _artKey) { _artKey = m.TrackKey; SetArt(m.Thumbnail); }
            if (m.TrackKey != _lyricsKey) LoadLyrics(m);
        }
        else
        {
            _title.Text = "Nothing playing";
            _artist.Text = "Play something in any app";
            _playing = false; _pos = _dur = 0;
            _playGlyph.Text = "";
            if (_artKey != "") { _artKey = ""; SetArt(null); }
        }
        Tick();
        if (_state != State.Expanded) SetState(RestState());
        Kick();
    }

    private async void LoadLyrics(MediaInfo m)
    {
        _lyricsKey = m.TrackKey;
        _lyrics = null;
        _lyric.Text = "";
        var lines = await Lyrics.GetAsync(m.Title, m.Artist, m.Duration);
        if (_lyricsKey != m.TrackKey) return;   // the song changed meanwhile
        _lyrics = lines;
        if (_state == State.Expanded) SetState(State.Expanded);
        Tick();
    }

    private State RestState() => _callApps.Count > 0 || (_media.Active && _media.Playing) ? State.Compact : State.Idle;

    private void SetArt(byte[]? bytes)
    {
        BitmapImage? img = null;
        if (bytes != null)
        {
            try
            {
                img = new BitmapImage();
                img.BeginInit();
                img.CacheOption = BitmapCacheOption.OnLoad;
                img.StreamSource = new System.IO.MemoryStream(bytes);
                img.DecodePixelWidth = 128;
                img.EndInit();
                img.Freeze();
            }
            catch { img = null; }
        }
        _artGlow.Source = img;
        foreach (var b in new[] { _cmpArt, _expArt })
            b.Background = img != null ? new ImageBrush(img) { Stretch = Stretch.UniformToFill } : new LinearGradientBrush(Color.FromRgb(0x5A, 0x6C, 0xA8), Color.FromRgb(0x2A, 0x2F, 0x4A), 45);
        var c = AlbumColors.Vibrant(img);
        _accent.Color = Color.FromRgb((byte)Math.Min(255, c.R + 40), (byte)Math.Min(255, c.G + 40), (byte)Math.Min(255, c.B + 40));
    }

    private void Command(string action)
    {
        _ = App.Media.CommandAsync(action);
        if (action == "playpause") { _playing = !_playing; _playGlyph.Text = _playing ? "" : ""; Kick(); }
        App.PushMediaSoon();
    }

    /// <summary>Progress text and the wave.</summary>
    private void Tick()
    {
        double pos = _pos + (_playing ? (DateTime.UtcNow - _posStamp).TotalSeconds : 0);
        pos = _dur > 0 ? Math.Clamp(pos, 0, _dur) : 0;
        _elapsed.Text = Fmt(pos);
        _remain.Text = _dur > 0 ? "-" + Fmt(_dur - pos) : "";
        DrawWave(_dur > 0 ? pos / _dur : 0);
        _lyric.Text = _lyrics != null ? Lyrics.At(_lyrics, pos) : "";
        _lyric.Visibility = _lyrics != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DrawWave(double fraction)
    {
        double w = _wave.ActualWidth, h = _wave.Height, mid = h / 2;
        if (w <= 0) return;
        double end = Math.Clamp(fraction, 0, 1) * w;
        double amp = _playing ? 3.2 : 0.8;
        var fig = new PathFigure { StartPoint = new Point(0, mid + Math.Sin(_wavePhase) * amp) };
        var pts = new PolyLineSegment();
        for (double x = 2; x <= end; x += 2) pts.Points.Add(new Point(x, mid + Math.Sin(x / 12 * Math.PI * 2 / 1.6 + _wavePhase) * amp));
        fig.Segments.Add(pts);
        _waveDone.Data = end > 1 ? new PathGeometry(new[] { fig }) : null;
        _waveRest.X1 = end + 6; _waveRest.X2 = w; _waveRest.Y1 = _waveRest.Y2 = mid;
        _waveRest.Visibility = end + 6 < w ? Visibility.Visible : Visibility.Collapsed;
        Canvas.SetLeft(_knob, end - 6); Canvas.SetTop(_knob, mid - 6);
    }

    private static string Fmt(double s)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, s));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }

    // ================================================================ animation

    private void SetState(State s)
    {
        bool opening = s == State.Expanded && _state != State.Expanded;
        bool closing = s != State.Expanded && _state == State.Expanded;
        _state = s;
        if (opening) _pages[_page].Shown?.Invoke();
        if (closing) _pages[_page].Hidden?.Invoke();
        var (ew, eh) = ExpandedSize();
        _expanded.Width = ew; _expanded.Height = eh;
        (_w.Target, _h.Target, _r.Target) = s switch
        {
            State.Expanded => (ew, eh, ExpR),
            State.Compact => (CmpW, CmpH, CmpH / 2),
            State.Hud => (HudW, HudH, HudH / 2),
            _ => (_idleTemp.Text.Length > 0 ? IdleWideW : IdleW, IdleH, IdleH / 2),
        };
        if (_near && s is State.Idle or State.Compact) { _w.Target += 20; _h.Target += 4; _r.Target += 2; }
        _idle.Width = s == State.Idle ? _w.Target : _idle.Width;
        _idleO.Target = s == State.Idle ? 1 : 0;
        _cmpO.Target = s == State.Compact ? 1 : 0;
        _expO.Target = s == State.Expanded ? 1 : 0;
        _hudO.Target = s == State.Hud ? 1 : 0;
        _expanded.IsHitTestVisible = s == State.Expanded;
        Kick();
    }

    private void Kick()
    {
        if (_animating) return;
        _animating = true;
        _lastRender = TimeSpan.Zero;
        CompositionTarget.Rendering += OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        double dt = _lastRender == TimeSpan.Zero ? 1 / 60.0 : Math.Clamp((now - _lastRender).TotalSeconds, 0.001, 0.04);
        if (now == _lastRender) return;
        _lastRender = now;

        bool moving = false;
        foreach (var sp in new[] { _w, _h, _r, _idleO, _cmpO, _expO, _hudO }) moving |= sp.Step(dt);
        bool live = _playing && !_hidden;
        if (live) Meter(dt);
        Layout();
        if (!moving && !live)
        {
            _animating = false;
            CompositionTarget.Rendering -= OnRendering;
        }
    }

    private void Meter(double dt)
    {
        double level = AudioVolume.TryGetPeaks(out var l, out var r) ? Math.Max(l, r) : 0;
        var t = Environment.TickCount64 / 1000.0;
        _beat += (Math.Clamp(Math.Pow(level, 0.8) * 1.3, 0, 1) - _beat) * Math.Min(1, dt * (level > _beat ? 18 : 5));
        for (int i = 0; i < Bars; i++)
        {
            double jitter = 0.55 + 0.45 * Math.Abs(Math.Sin(t * (5.1 + i * 1.7) + i * 1.3));
            double target = Math.Clamp(Math.Pow(level, 0.6) * jitter, 0.08, 1);
            _bars[i] += (target - _bars[i]) * Math.Min(1, dt * (target > _bars[i] ? 22 : 9));
            _cmpEq[i].Height = 4 + _bars[i] * 16;
        }
        // Scroll the title when it is wider than its slot.
        double room = _marquee.ActualWidth, textW = _marqueeText.ActualWidth;
        if (textW > room && room > 0)
        {
            _marqueeX -= dt * 28;
            if (_marqueeX < -(textW + 40)) _marqueeX = room;
        }
        else _marqueeX = 0;
        Canvas.SetLeft(_marqueeText, _marqueeX);
        if (_state == State.Expanded)
        {
            _wavePhase -= dt * 5;
            Tick();
        }
    }

    private void Layout()
    {
        double w = _w.X, h = Math.Max(4, _h.X), r = Math.Clamp(_r.X, 0, h / 2 + 0.01);
        double left = (CanvasW - w) / 2;
        // The card reaches well above the screen so only its bottom corners are round and the
        // glass bevel along its top never shows.
        var card = new Rect(left, -r - 60, w, h + r + 60);

        Canvas.SetLeft(_card, left); Canvas.SetTop(_card, 0);
        _card.Width = w; _card.Height = h;
        _card.CornerRadius = new CornerRadius(0, 0, r, r);
        Canvas.SetLeft(_content, left); Canvas.SetTop(_content, 0);
        _content.Width = w; _content.Height = h;
        _clip.Rect = new Rect(0, -r, w, h + r);
        _clip.RadiusX = _clip.RadiusY = r;

        _idle.Opacity = Math.Clamp(_idleO.X, 0, 1);
        _compact.Opacity = Math.Clamp(_cmpO.X, 0, 1);
        _expanded.Opacity = Math.Clamp(_expO.X, 0, 1);
        _hud.Opacity = Math.Clamp(_hudO.X, 0, 1);
        _beatRim.CornerRadius = new CornerRadius(0, 0, r, r);
        _beatRim.Opacity = _playing ? Math.Clamp(_beat, 0, 1) * (0.35 + 0.65 * Math.Clamp(_cmpO.X, 0, 1)) : 0;
        _artGlow.Opacity = _page == 0 && _artGlow.Source != null ? Math.Clamp(_expO.X, 0, 1) * 0.42 : 0;
        _hud.Visibility = _hud.Opacity > 0.01 ? Visibility.Visible : Visibility.Hidden;
        _idle.Visibility = _idle.Opacity > 0.01 ? Visibility.Visible : Visibility.Hidden;
        _compact.Visibility = _compact.Opacity > 0.01 ? Visibility.Visible : Visibility.Hidden;
        _expanded.Visibility = _expanded.Opacity > 0.01 ? Visibility.Visible : Visibility.Hidden;
        // Content grows from the top centre as the island opens.
        _expanded.RenderTransform = new TranslateTransform(0, (1 - _expanded.Opacity) * -10);

        UpdateRegion(left, w, h, r);
        if (_glass != null) UpdateGlass(card, r);
    }

    private void UpdateRegion(double left, double w, double h, double r)
    {
        if (_hwnd == IntPtr.Zero) return;
        int x1 = (int)Math.Floor(left * _scale), x2 = (int)Math.Ceiling((left + w) * _scale);
        int y2 = (int)Math.Ceiling(h * _scale), d = (int)Math.Round(r * 2 * _scale);
        string key = $"{x1},{x2},{y2},{d}";
        if (key == _regionKey) return;
        _regionKey = key;
        var rgn = Native.CreateRoundRectRgn(x1, -d, x2 + 1, y2 + 1, d, d);
        if (Native.SetWindowRgn(_hwnd, rgn, true) == 0) Native.DeleteObject(rgn);
    }

    private void UpdateGlass(Rect card, double radius)
    {
        if (_solid) { _capture?.Stop(); return; }
        var g = _glass!;
        // The island hangs from the screen edge, so there is nothing above it to read: it mirrors
        // a squeezed strip from just below its bottom edge instead.
        double bottom = card.Bottom, squeeze = Math.Min(0.8, 44 / Math.Max(bottom, 1));
        var bb = card;
        bb.Inflate(34, 34);
        bb.Union(new Rect(card.X, bottom, card.Width, 3 + bottom * squeeze + 6));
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
        bool small = card.Bottom < 50;
        g.Set(1, card.X, card.Y, card.Width, card.Height);
        double bevel = Math.Max(1.5, Math.Min(small ? 8 : 18, Math.Min(card.Width, card.Height) / 2 - 1));
        g.Set(2, radius, bevel, small ? 6 : 16, 14);
        // Water glass, darkened for legible white text; acrylic and tinted glass are frostier.
        double frost = _surface == "Acrylic" ? 1 : Math.Clamp(SettingsStore.Current.IslandBlur / 100.0, 0, 1);
        double dim = _surface == "Glass" ? (small ? 0.34 : 0.4) : 0.26;
        g.Set(3, 0, 1, dim, frost);
        g.Set(4, GlassEffect.Now, _haveBackdrop ? 1 : 0, 0, 0);
        for (int i = 5; i <= 22; i++) g.Set(i, 0, 0, 0, 0);
        g.Set(23, 3 + squeeze, bottom, 3, 0);

        if (IsVisible && !_hidden)
            _capture?.Request(new Int32Rect((int)Math.Round(_winX + bb.X * _scale), (int)Math.Round(_winY + bb.Y * _scale),
                                            (int)Math.Round(bb.Width * _scale), (int)Math.Round(bb.Height * _scale)));
        else _capture?.Stop();
    }

    private void OnBackdrop(byte[] buf, byte[] small, int sw, int sh, Int32Rect r)
    {
        try
        {
            if (_glass == null || _glassImg == null || !IsVisible || _hidden) { _capture?.Stop(); return; }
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
            double x = (r.X - _winX) / _scale, y = (r.Y - _winY) / _scale, w = r.Width / _scale, h = r.Height / _scale;
            Canvas.SetLeft(_glassImg, x); Canvas.SetTop(_glassImg, y);
            _glassImg.Width = w; _glassImg.Height = h;
            _glass.Set(0, x, y, w, h);
            if (!_haveBackdrop) { _haveBackdrop = true; Kick(); }
            _glass.Set(4, GlassEffect.Now, 1, 0, 0);
        }
        finally { _capture?.Consumed(); }
    }

    public void Shutdown()
    {
        if (_hwnd != IntPtr.Zero) { RemoveClipboardFormatListener(_hwnd); UnregisterHotKey(_hwnd, HotkeyId); }
        _poll.Stop();
        _collapse.Stop();
        if (_animating) CompositionTarget.Rendering -= OnRendering;
        _capture?.Dispose();
        Close();
    }
}
