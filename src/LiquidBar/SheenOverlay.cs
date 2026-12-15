using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace LiquidBar;

/// <summary>
/// Click-through window laid over a taskbar. Draws the "liquid glass" highlights:
/// a specular top edge, a soft vertical sheen and a glow that follows the cursor.
/// </summary>
internal sealed class SheenOverlay : Window
{
    public IntPtr Target { get; }

    private IntPtr _hwnd;
    private readonly Rectangle _glow;
    private readonly RadialGradientBrush _glowBrush;
    private readonly DispatcherTimer _glowTimer;
    private double _glowX = -1000;
    private double _glowOpacity;
    private Native.RECT _rect;

    public bool CursorGlow { get; set; } = true;

    public SheenOverlay(IntPtr target)
    {
        Target = target;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        Focusable = false;
        IsHitTestVisible = false;
        Left = -32000;
        Top = -32000;
        Width = 1;
        Height = 1;

        var root = new Grid { IsHitTestVisible = false };

        var sheen = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x38, 255, 255, 255), 0.0));
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x16, 255, 255, 255), 0.18));
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x05, 255, 255, 255), 0.55));
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x10, 255, 255, 255), 1.0));
        root.Children.Add(new Rectangle { Fill = sheen });

        _glowBrush = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.15),
            Center = new Point(0.5, 0.15),
            RadiusX = 0.5,
            RadiusY = 1.1,
        };
        _glowBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x40, 255, 255, 255), 0.0));
        _glowBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 255, 255, 255), 1.0));
        _glow = new Rectangle
        {
            Width = 280,
            HorizontalAlignment = HorizontalAlignment.Left,
            Fill = _glowBrush,
            Opacity = 0,
            RenderTransform = new TranslateTransform(-1000, 0),
        };
        root.Children.Add(_glow);

        root.Children.Add(new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromArgb(0x30, 255, 255, 255), 0),
                    new(Color.FromArgb(0x90, 255, 255, 255), 0.5),
                    new(Color.FromArgb(0x30, 255, 255, 255), 1),
                }, 0),
        });

        Content = root;

        _glowTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _glowTimer.Tick += (_, _) => UpdateGlow();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        var ex = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        ex |= Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE;
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
    }

    public void Sync(bool visible)
    {
        if (!visible || !Native.IsWindow(Target) || !Native.GetWindowRect(Target, out _rect) || _rect.Height < 8)
        {
            if (IsVisible) Hide();
            _glowTimer.Stop();
            return;
        }

        if (!IsVisible) Show();
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, _rect.Left, _rect.Top, _rect.Width, _rect.Height,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        if (CursorGlow && !_glowTimer.IsEnabled) _glowTimer.Start();
        if (!CursorGlow) { _glowTimer.Stop(); _glow.Opacity = 0; }
    }

    private void UpdateGlow()
    {
        var cursor = System.Windows.Forms.Cursor.Position;
        bool over = cursor.X >= _rect.Left && cursor.X < _rect.Right && cursor.Y >= _rect.Top && cursor.Y < _rect.Bottom;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double targetX = (cursor.X - _rect.Left) / scale - _glow.Width / 2;

        if (_glowX < -900) _glowX = targetX;
        _glowX += (targetX - _glowX) * 0.22; // springy follow
        _glowOpacity += ((over ? 1.0 : 0.0) - _glowOpacity) * 0.12;

        ((TranslateTransform)_glow.RenderTransform).X = _glowX;
        _glow.Opacity = _glowOpacity;

        if (!over && _glowOpacity < 0.01)
        {
            _glow.Opacity = 0;
            _glowX = -1000;
        }
    }
}
