using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace LiquidBar;

/// <summary>
/// Soft drop shadow under the music island. It lives in its own click-through window
/// directly beneath the island, because the island window is clipped to its glass
/// shape (for the blur) and so cannot draw outside it.
/// </summary>
internal sealed class IslandShadow : Window
{
    private readonly Path _shape = new() { Fill = Brushes.Black };
    private readonly BlurEffect _blur = new() { Radius = 24, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance };
    private IntPtr _hwnd;

    public IslandShadow(double width, double height)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        IsHitTestVisible = false;
        Width = width;
        Height = height;
        Left = -32000;
        Top = -32000;
        _shape.Effect = _blur;
        Content = new Canvas { Width = width, Height = height, Children = { _shape } };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        var ex = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE,
            new IntPtr(ex | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE));
    }

    /// <summary>Place directly under <paramref name="island"/> at the same physical rect.</summary>
    public void Follow(IntPtr island, double x, double y, double w, double h)
    {
        if (!IsVisible) Show();
        if (_hwnd == IntPtr.Zero) return;
        Native.SetWindowPos(_hwnd, island, (int)Math.Round(x), (int)Math.Round(y), (int)Math.Round(w), (int)Math.Round(h), Native.SWP_NOACTIVATE);
    }

    /// <param name="card">Card rect in canvas DIPs.</param>
    /// <param name="lift">0 = resting on the taskbar, 1 = picked up / floating.</param>
    public void Draw(Rect card, double radius, double lift, double opacity)
    {
        if (card.Width < 20 || card.Height < 16 || opacity < 0.02)
        {
            _shape.Visibility = Visibility.Hidden;
            return;
        }
        _shape.Visibility = Visibility.Visible;
        double offset = 5 + lift * 14;
        double spread = 2 + lift * 6;
        var outer = Rect.Inflate(card, -spread * 0.2, -spread * 0.2);
        outer.Offset(0, offset);
        // Ring so the shadow does not darken the glass much from inside.
        var inner = Rect.Inflate(card, -Math.Min(18, card.Height / 3), -Math.Min(18, card.Height / 3));
        _shape.Data = new CombinedGeometry(GeometryCombineMode.Exclude,
            new RectangleGeometry(outer, radius, radius),
            new RectangleGeometry(inner, Math.Max(0, radius - 12), Math.Max(0, radius - 12)));
        _blur.Radius = 18 + lift * 22;
        _shape.Opacity = (0.32 + lift * 0.14) * opacity;
    }
}
