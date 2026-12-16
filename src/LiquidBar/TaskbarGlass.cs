using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LiquidBar;

/// <summary>
/// Liquid Glass for a taskbar. Windows' own glass accent ignores the taskbar's clip region on
/// current Windows 11 builds (it paints straight across the gaps between islands), so the
/// taskbar itself is made fully transparent and this click-through window, placed directly
/// beneath it in z-order, draws the glass with the same GPU shader as the music island:
/// per-pixel alpha, so the gaps are truly clear, and close islands melt together.
/// </summary>
internal sealed class TaskbarGlass : Window
{
    public IntPtr Target { get; }

    private IntPtr _hwnd;
    private readonly Canvas _root = new();
    private readonly Image _img;
    private GlassEffect _glass;
    private readonly BackdropCapture _capture = new();
    private WriteableBitmap? _backdrop, _frost;
    private Native.RECT _rect;
    private double _scale = 1;
    private bool _have;
    private PullLook _look = PullLook.Water;

    public static bool Available => LiquidGlass.Compile() != null;

    public TaskbarGlass(IntPtr target)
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
        Left = -32000; Top = -32000; Width = 1; Height = 1;

        _glass = new GlassEffect(LiquidGlass.Compile()!) { Frost = new ImageBrush(new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgra32, null)) };
        _img = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false, Effect = _glass,
                           Source = new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgra32, null) };
        _root.Children.Add(_img);
        Content = _root;
        _capture.Frame += (buf, small, sw, sh, r) => Dispatcher.BeginInvoke(() => OnBackdrop(buf, small, sw, sh, r));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        var ex = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        ex |= Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE;
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
        // Not hidden from capture: it shows in screenshots and screen sharing. The shader reads
        // the strip above the bar, so it never sees its own pixels.
    }

    /// <param name="shape">Island rectangles relative to the taskbar, physical px. Null = the whole bar.</param>
    public void Sync(bool visible, IReadOnlyList<Rect>? shape, double radius, PullLook look = PullLook.Water)
    {
        if (!visible || !Native.IsWindow(Target) || !Native.GetWindowRect(Target, out _rect) || _rect.Height < 8)
        {
            if (IsVisible) Hide();
            _capture.Stop();
            return;
        }
        if (!IsVisible) Show();
        _scale = TaskbarShapes.Scale(Target);
        // Directly beneath the taskbar: above every normal window, below the taskbar's icons.
        Native.SetWindowPos(_hwnd, Target, _rect.Left, _rect.Top, _rect.Width, _rect.Height, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);

        double w = _rect.Width / _scale, h = _rect.Height / _scale;
        _root.Width = w; _root.Height = h;
        if (!_have) { Canvas.SetLeft(_img, 0); Canvas.SetTop(_img, 0); _img.Width = w; _img.Height = h; _glass.Set(0, 0, 0, w, h); }

        var rects = (shape ?? new List<Rect> { new(0, 0, _rect.Width, _rect.Height) })
            .Select(r => new Rect(r.X / _scale, r.Y / _scale, r.Width / _scale, r.Height / _scale)).Take(4).ToList();
        double rad = Math.Max(2, radius / _scale);
        double minH = rects.Count > 0 ? rects.Max(r => r.Height) : h;   // the bar's height (ignore slivers)
        if (look != _look)
        {
            // A fresh effect per material: swapping the shader on a live effect loses its textures.
            _glass = new GlassEffect(LiquidGlass.Compile(look)!)
            {
                Frost = _frost != null ? new ImageBrush(_frost) { Stretch = Stretch.Fill } : new ImageBrush(new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgra32, null)),
            };
            _img.Effect = _glass;
            _look = look;
            if (_have) { _glass.Set(0, Canvas.GetLeft(_img), Canvas.GetTop(_img), _img.Width, _img.Height); }
        }
        // Glass has a thin bevel and a flat top; chrome and clouds are fully rounded (inflated) shapes.
        double bevel = look == PullLook.Water ? Math.Min(10, minH / 2 - 1) : minH / 2 - 0.5;
        _glass.Set(1, 0, 0, 0, 0);                                         // no card: islands only
        _glass.Set(2, rad, Math.Max(2, bevel), 5, 16);                     // radius, bevel, refraction, liquid merge
        _glass.Set(3, 0, 1, 0.04, 0.55);                                   // opaque, light dim, some frost
        _glass.Set(4, GlassEffect.Now, _have ? 1 : 0, 1, 0);               // the material covers the islands
        for (int i = 0; i < 8; i++) _glass.Set(5 + i, 0, 0, 0, 0);
        for (int i = 0; i < 6; i++) _glass.Set(13 + i, 0, 0, 0, 0);
        for (int i = 0; i < 4; i++)
        {
            if (i < rects.Count) { var r = rects[i]; _glass.Set(19 + i, r.X, r.Y, r.Width, r.Height); }
            else _glass.Set(19 + i, 0, 0, 0, 0);
        }
        _glass.Set(23, 2, 0, 3, _level);                                   // read the strip above the bar
        // Capture the bar plus the strip above it (the shader mirrors that strip into the glass).
        int above = _rect.Height + 8;
        _capture.Request(new Int32Rect(_rect.Left, _rect.Top - above, _rect.Width, _rect.Height + above));
    }

    private double _level;

    /// <summary>Music level 0..1: the islands shiver and pulse with it.</summary>
    public void SetLevel(double level)
    {
        if (Math.Abs(level - _level) < 0.004) return;
        _level = level;
        if (IsVisible) { _glass.Set(23, 2, 0, 3, level); _glass.Set(4, GlassEffect.Now, _have ? 1 : 0, 1, 0); }
    }

    private void OnBackdrop(byte[] buf, byte[] small, int sw, int sh, Int32Rect r)
    {
        try
        {
            if (!IsVisible) { _capture.Stop(); return; }
            if (_backdrop == null || _backdrop.PixelWidth != r.Width || _backdrop.PixelHeight != r.Height)
            {
                _backdrop = new WriteableBitmap(r.Width, r.Height, 96, 96, PixelFormats.Bgra32, null);
                _img.Source = _backdrop;
            }
            _backdrop.WritePixels(new Int32Rect(0, 0, r.Width, r.Height), buf, r.Width * 4, 0);
            if (_frost == null || _frost.PixelWidth != sw || _frost.PixelHeight != sh)
            {
                _frost = new WriteableBitmap(sw, sh, 96, 96, PixelFormats.Bgra32, null);
                _glass.Frost = new ImageBrush(_frost) { Stretch = Stretch.Fill };
            }
            _frost.WritePixels(new Int32Rect(0, 0, sw, sh), small, sw * 4, 0);
            // The pixels came from the taskbar's rect at capture time; place them relative to it now.
            double x = (r.X - _rect.Left) / _scale, y = (r.Y - _rect.Top) / _scale, w = r.Width / _scale, h = r.Height / _scale;
            Canvas.SetLeft(_img, x); Canvas.SetTop(_img, y); _img.Width = w; _img.Height = h;
            _glass.Set(0, x, y, w, h);
            _have = true;
            _glass.Set(4, GlassEffect.Now, 1, 1, 0);
        }
        finally { _capture.Consumed(); }
    }

    /// <summary>Debug only: photograph the real taskbar with the glass (briefly allowed into captures).</summary>
    public async System.Threading.Tasks.Task ShotAsync(string file)
    {
        if (_hwnd == IntPtr.Zero || !IsVisible) return;
        await System.Threading.Tasks.Task.Delay(40);
        using (var bmp = new System.Drawing.Bitmap(_rect.Width, _rect.Height + 60))
        {
            using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(_rect.Left, _rect.Top - 60, 0, 0, bmp.Size);
            bmp.Save(file);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _capture.Dispose();
        base.OnClosed(e);
    }
}
