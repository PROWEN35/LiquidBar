using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace LiquidBar;

internal readonly record struct OverlayLook(bool Glass, bool CursorGlow, BorderStyle Border, Color Tint);

/// <summary>
/// Click-through window laid over a taskbar. Draws the "liquid glass" highlights
/// (specular rim, sheen, cursor glow) and an optional animated border, following
/// the taskbar's shape (full bar, floating bar or islands).
/// </summary>
internal sealed class SheenOverlay : Window
{
    public IntPtr Target { get; }

    private IntPtr _hwnd;
    private readonly Grid _root;
    private readonly Rectangle _sheen;
    private readonly Rectangle _glow;
    private readonly Path _rim;
    private readonly Path _border;
    private readonly DispatcherTimer _glowTimer;
    private double _glowX = -1000;
    private double _glowOpacity;
    private Native.RECT _rect;
    private string _shapeKey = "";
    private BorderStyle _borderStyle = (BorderStyle)(-1);
    private Color _borderTint;
    private bool _cursorGlow;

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

        _root = new Grid { IsHitTestVisible = false };

        var sheen = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x38, 255, 255, 255), 0.0));
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x16, 255, 255, 255), 0.18));
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x05, 255, 255, 255), 0.55));
        sheen.GradientStops.Add(new GradientStop(Color.FromArgb(0x10, 255, 255, 255), 1.0));
        _sheen = new Rectangle { Fill = sheen };
        _root.Children.Add(_sheen);

        var glowBrush = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.15),
            Center = new Point(0.5, 0.15),
            RadiusX = 0.5,
            RadiusY = 1.1,
        };
        glowBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x40, 255, 255, 255), 0.0));
        glowBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 255, 255, 255), 1.0));
        _glow = new Rectangle
        {
            Width = 280,
            HorizontalAlignment = HorizontalAlignment.Left,
            Fill = glowBrush,
            Opacity = 0,
            RenderTransform = new TranslateTransform(-1000, 0),
        };
        _root.Children.Add(_glow);

        // Specular rim: bright along the top edge, fading down the sides (refraction look).
        var rimBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        rimBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0xB0, 255, 255, 255), 0.0));
        rimBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x18, 255, 255, 255), 0.5));
        rimBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0x40, 255, 255, 255), 1.0));
        _rim = new Path { Stroke = rimBrush, StrokeThickness = 1 };
        _root.Children.Add(_rim);

        _border = new Path { StrokeThickness = 1.6, Visibility = Visibility.Collapsed };
        _root.Children.Add(_border);

        Content = _root;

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

    /// <param name="shape">Shape rectangles relative to the taskbar, physical px. Null = whole bar.</param>
    public void Sync(bool visible, IReadOnlyList<Rect>? shape, double radius, OverlayLook look)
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

        UpdateShape(shape, radius);
        _sheen.Visibility = _rim.Visibility = look.Glass ? Visibility.Visible : Visibility.Collapsed;
        UpdateBorder(look.Border, look.Tint);

        _cursorGlow = look.Glass && look.CursorGlow;
        if (_cursorGlow && !_glowTimer.IsEnabled) _glowTimer.Start();
        if (!_cursorGlow) { _glowTimer.Stop(); _glow.Opacity = 0; }
    }

    private void UpdateShape(IReadOnlyList<Rect>? shape, double radius)
    {
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var rects = shape ?? new[] { new Rect(0, 0, _rect.Width, _rect.Height) };
        string key = string.Join(";", rects.Select(r => $"{r.X:0},{r.Y:0},{r.Width:0},{r.Height:0}")) + $"|{radius:0}|{scale}|{_rect.Width}x{_rect.Height}";
        if (key == _shapeKey) return;
        _shapeKey = key;

        // One merged outline of islands + liquid bridges, so the rim and border flow
        // around the joined shape instead of drawing seams where islands meet.
        double r = radius / scale;
        Geometry merged = Geometry.Empty;
        foreach (var rect in rects)
        {
            var dip = new Rect(rect.X / scale, rect.Y / scale, rect.Width / scale, rect.Height / scale);
            merged = Geometry.Combine(merged, new RectangleGeometry(dip, r, r), GeometryCombineMode.Union, null);
        }
        if (shape != null)
        {
            foreach (var poly in TaskbarShapes.Bridges(shape, radius))
            {
                var fig = new PathFigure { StartPoint = new Point(poly[0].X / scale, poly[0].Y / scale), IsClosed = true };
                fig.Segments.Add(new PolyLineSegment(poly.Skip(1).Select(p => new Point(p.X / scale, p.Y / scale)), true));
                var bridge = new PathGeometry(new[] { fig });
                merged = Geometry.Combine(merged, bridge, GeometryCombineMode.Union, null);
            }
        }
        merged.Freeze();
        _root.Clip = merged;
        _rim.Data = merged;     // stroke is centred on the edge; the clip keeps the inner half
        _border.Data = merged;
        _rim.StrokeThickness = 2;
        _border.StrokeThickness = 3;
    }

    /// <summary>Shape-only update used while islands are animating.</summary>
    public void SetShape(IReadOnlyList<Rect>? shape, double radius)
    {
        if (IsVisible) UpdateShape(shape, radius);
    }

    private void UpdateBorder(BorderStyle style, Color tint)
    {
        if (style == _borderStyle && tint == _borderTint) return;
        _borderStyle = style;
        _borderTint = tint;

        if (style == BorderStyle.Off)
        {
            _border.Visibility = Visibility.Collapsed;
            _border.Stroke = null;
            return;
        }

        _border.Visibility = Visibility.Visible;
        if (style == BorderStyle.Subtle)
        {
            _border.Stroke = new SolidColorBrush(Color.FromArgb(0x70, tint.R, tint.G, tint.B));
            return;
        }

        // Rainbow: a rotating multi-stop gradient, like a Hyprland active border.
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
        var colors = new[] { "#33CCFF", "#9B5CFF", "#FF5CC8", "#FFB65C", "#5CFFB0", "#33CCFF" };
        for (int i = 0; i < colors.Length; i++)
            brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(colors[i]), i / (double)(colors.Length - 1)));
        var rotate = new RotateTransform(0, 0.5, 0.5);
        brush.RelativeTransform = rotate;
        _border.Stroke = brush;
        rotate.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromSeconds(8)) { RepeatBehavior = RepeatBehavior.Forever });
    }

    private void UpdateGlow()
    {
        var cursor = System.Windows.Forms.Cursor.Position;
        bool over = cursor.X >= _rect.Left && cursor.X < _rect.Right && cursor.Y >= _rect.Top && cursor.Y < _rect.Bottom;
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double targetX = (cursor.X - _rect.Left) / scale - _glow.Width / 2;

        if (_glowX < -900) _glowX = targetX;
        _glowX += (targetX - _glowX) * 0.22;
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
