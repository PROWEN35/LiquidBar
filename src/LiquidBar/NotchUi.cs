using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LiquidBar;

/// <summary>One tab of the top island: an icon in the tab row and the view it opens.</summary>
internal sealed class NotchPage
{
    public required string Glyph { get; init; }
    public required string Name { get; init; }
    public required FrameworkElement View { get; init; }
    /// <summary>Height of the view in DIPs (may change, e.g. with the number of apps playing sound).</summary>
    public required Func<double> Height { get; init; }
    public double Width { get; init; } = 430;
    public Action? Shown { get; init; }
    public Action? Hidden { get; init; }
}

/// <summary>Small building blocks shared by the island's tabs.</summary>
internal static class NotchUi
{
    public static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    public static readonly FontFamily Display = new("Segoe UI Variable Display, Segoe UI");
    public static readonly FontFamily Text = new("Segoe UI Variable Text, Segoe UI");

    public static Brush Dim(byte alpha) => new SolidColorBrush(Color.FromArgb(alpha, 255, 255, 255));

    public static TextBlock Label(string text, double size = 13, double opacity = 1, bool bold = false) => new()
    {
        Text = text, FontSize = size, Opacity = opacity, FontFamily = bold ? Display : Text,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
    };

    public static TextBlock Glyph(string glyph, double size = 14) => new()
    {
        Text = glyph, FontFamily = Icons, FontSize = size,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    public static Border IconButton(string glyph, double fontSize, double size, Action onClick, bool filled = false) =>
        IconButton(Glyph(glyph, fontSize), size, onClick, filled);

    public static Border IconButton(UIElement content, double size, Action onClick, bool filled = false)
    {
        var rest = filled ? Dim(0x30) : Dim(0x01);
        var hover = Dim(filled ? (byte)0x50 : (byte)0x24);
        var scale = new ScaleTransform(1, 1);
        var b = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = rest,
            Child = content, Cursor = Cursors.Hand, Margin = new Thickness(2, 0, 2, 0),
            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = scale,
        };
        b.MouseEnter += (_, _) => b.Background = hover;
        b.MouseLeave += (_, _) => { b.Background = rest; scale.ScaleX = scale.ScaleY = 1; };
        b.MouseLeftButtonDown += (_, e) => { scale.ScaleX = scale.ScaleY = 0.92; e.Handled = true; };
        b.MouseLeftButtonUp += (_, e) => { scale.ScaleX = scale.ScaleY = 1; e.Handled = true; onClick(); };
        return b;
    }

    /// <summary>A rounded tile that lights up on hover (list rows, chips).</summary>
    public static Border Tile(UIElement child, Action? onClick, double radius = 12, Thickness? padding = null)
    {
        var rest = Dim(0x14);
        var hover = Dim(0x26);
        var b = new Border
        {
            CornerRadius = new CornerRadius(radius), Background = rest, Child = child,
            Padding = padding ?? new Thickness(10, 6, 10, 6),
        };
        if (onClick != null)
        {
            b.Cursor = Cursors.Hand;
            b.MouseEnter += (_, _) => b.Background = hover;
            b.MouseLeave += (_, _) => b.Background = rest;
            b.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        }
        return b;
    }
}

/// <summary>A slim glass slider (0..1) that follows drags and the mouse wheel.</summary>
internal sealed class NotchSlider : Grid
{
    private readonly Border _fill = new() { CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left, Height = 6 };
    private readonly Ellipse _thumb = new() { Width = 14, Height = 14, Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };
    private double _value;
    private bool _dragging;

    public event Action<double>? ValueChanged;
    public bool IsDragging => _dragging;

    public NotchSlider(Brush accent)
    {
        Height = 18;
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        Cursor = Cursors.Hand;
        Children.Add(new Border { CornerRadius = new CornerRadius(3), Height = 6, Background = NotchUi.Dim(0x40) });
        _fill.Background = accent;
        Children.Add(_fill);
        Children.Add(_thumb);
        _thumb.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 6, ShadowDepth = 0, Opacity = 0.45 };
        SizeChanged += (_, _) => Draw();
        MouseLeftButtonDown += (_, e) => { _dragging = true; CaptureMouse(); FromPointer(e); e.Handled = true; };
        MouseMove += (_, e) => { if (_dragging) FromPointer(e); };
        MouseLeftButtonUp += (_, e) => { _dragging = false; ReleaseMouseCapture(); e.Handled = true; };
        LostMouseCapture += (_, _) => _dragging = false;
        MouseWheel += (_, e) => { SetValue(_value + Math.Sign(e.Delta) * 0.04, notify: true); e.Handled = true; };
    }

    public double Value { get => _value; set { if (!_dragging) SetValue(value, notify: false); } }

    private void FromPointer(MouseEventArgs e)
    {
        double w = Math.Max(1, ActualWidth - 14);
        SetValue((e.GetPosition(this).X - 7) / w, notify: true);
    }

    private void SetValue(double v, bool notify)
    {
        v = Math.Clamp(v, 0, 1);
        if (Math.Abs(v - _value) < 1e-4 && !notify) return;
        _value = v;
        Draw();
        if (notify) ValueChanged?.Invoke(v);
    }

    private void Draw()
    {
        double w = Math.Max(0, ActualWidth - 14);
        _fill.Width = 7 + _value * w;
        _thumb.Margin = new Thickness(_value * w, 0, 0, 0);
    }
}
