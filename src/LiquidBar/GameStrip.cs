using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace LiquidBar;

/// <summary>
/// A slim stats strip over fullscreen games: FPS with a frame-time graph, CPU, GPU load and
/// temperature, video memory, RAM and network. Click-through, never takes focus, updates ten
/// times a second. Ctrl+Alt+F hides or shows it.
/// </summary>
internal sealed class GameStrip : Window
{
    private const int HotkeyId = 0x4C46;
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas");
    private static readonly FontFamily Text = new("Segoe UI Variable Text, Segoe UI");

    private readonly GameStats _stats = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _fps = new(), _ms = new(), _cpu = new(), _gpu = new(), _vram = new(), _ram = new(), _net = new();
    private readonly Polyline _graph = new() { StrokeThickness = 1.4, StrokeLineJoin = PenLineJoin.Round };
    private readonly Queue<double> _history = new();
    private IntPtr _hwnd;
    private bool _userHidden, _shown;
    private DateTime _hiddenSince = DateTime.UtcNow;
    private int _tick;

    public FrameCounter.Status FpsStatus => _stats.Frames.State;

    public GameStrip()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Left = -32000; Top = -32000;
        Foreground = Brushes.White;
        FontFamily = Text;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        _fps.FontFamily = Mono; _fps.FontSize = 15; _fps.FontWeight = FontWeights.Bold; _fps.VerticalAlignment = VerticalAlignment.Center;
        _ms.FontFamily = Mono; _ms.FontSize = 10.5; _ms.Opacity = 0.7; _ms.Margin = new Thickness(4, 2, 8, 0); _ms.VerticalAlignment = VerticalAlignment.Center;
        _row.Children.Add(_fps);
        _row.Children.Add(_ms);
        var graph = new Canvas { Width = 54, Height = 18, Margin = new Thickness(0, 0, 4, 0), ClipToBounds = true, VerticalAlignment = VerticalAlignment.Center };
        graph.Children.Add(_graph);
        _row.Children.Add(graph);
        foreach (var t in new[] { _cpu, _gpu, _vram, _ram, _net }) { _row.Children.Add(Divider()); _row.Children.Add(Stat(t)); }

        Content = new Border
        {
            CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 5, 12, 5),
            Background = new SolidColorBrush(Color.FromArgb(0xC8, 0x0C, 0x0D, 0x12)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 255, 255, 255)), BorderThickness = new Thickness(1),
            Child = _row,
        };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Show();
        Hide();
    }

    private static TextBlock Stat(TextBlock t)
    {
        t.FontFamily = Mono; t.FontSize = 11.5; t.VerticalAlignment = VerticalAlignment.Center;
        return t;
    }

    private static UIElement Divider() => new Rectangle { Width = 1, Height = 14, Fill = new SolidColorBrush(Color.FromArgb(0x40, 255, 255, 255)), Margin = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        var ex = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        ex |= Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE;
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        if (!RegisterHotKey(_hwnd, HotkeyId, 0x0002 | 0x0001 | 0x4000 /* CTRL | ALT | NOREPEAT */, 0x46 /* F */))
            App.Log(new Exception("Ctrl+Alt+F is taken by another app; game strip hotkey unavailable"));
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0312 && wParam.ToInt32() == HotkeyId) { _userHidden = !_userHidden; handled = true; Tick(); }
        return IntPtr.Zero;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    /// <summary>Try reading frames again (after the user allowed it).</summary>
    public void RetryFrames() { _stats.Frames.Stop(); if (_shown) _stats.Frames.Start(); }

    private void Tick()
    {
        var s = SettingsStore.Current;
        var fg = Native.GetForegroundWindow();
        var fullscreen = TaskbarEngine.FullscreenMonitor();
        bool want = !_userHidden && (s.GameStrip == "Always" || (s.GameStrip == "Games" && fullscreen != IntPtr.Zero));

        if (!want)
        {
            if (_shown) { Hide(); _shown = false; _hiddenSince = DateTime.UtcNow; }
            // Stop listening for frames a while after the last game so it costs nothing on the desktop.
            if (_stats.Frames.State == FrameCounter.Status.Running && (DateTime.UtcNow - _hiddenSince).TotalSeconds > 10) _stats.Frames.Stop();
            return;
        }
        if (!_shown)
        {
            Show(); _shown = true;
            if (_stats.Frames.State is FrameCounter.Status.Off) _stats.Frames.Start();
        }

        Native.GetWindowThreadProcessId(fg, out var pid);
        var g = _stats.Sample(pid);
        Render(g);
        if (++_tick % 5 == 0 || !IsPlaced()) Place(fg, s.GameStripPosition);
    }

    private void Render(GameSample g)
    {
        if (g.Fps is double fps)
        {
            _fps.Text = $"{fps,3:0} FPS";
            _fps.Foreground = new SolidColorBrush(fps >= 60 ? Color.FromRgb(0x5A, 0xD1, 0x9A) : fps >= 30 ? Color.FromRgb(0xFF, 0xD4, 0x5A) : Color.FromRgb(0xFF, 0x5E, 0x5E));
            _ms.Text = $"{g.FrameMs:0.0} ms";
            _history.Enqueue(g.FrameMs ?? 0);
        }
        else
        {
            _fps.Foreground = Brushes.White;
            _fps.Text = _stats.Frames.State == FrameCounter.Status.NeedsPermission ? "FPS: allow in Settings" : " -- FPS";
            _ms.Text = "";
            _history.Enqueue(0);
        }
        while (_history.Count > 54) _history.Dequeue();
        DrawGraph();

        _cpu.Text = $"CPU {g.Cpu,3:0}%";
        _gpu.Text = g.Gpu is double gpu ? $"GPU {gpu,3:0}%" + (g.GpuTemp is double t ? $"  {t:0}°C" : "") : "GPU --";
        _vram.Text = g.VramUsedGb is double v ? $"VRAM {v:0.0}G" : "";
        _vram.Visibility = g.VramUsedGb != null ? Visibility.Visible : Visibility.Collapsed;
        _ram.Text = $"RAM {g.RamUsedGb:0.0}G";
        _net.Text = $"↓{Rate(g.DownBps)} ↑{Rate(g.UpBps)}";
    }

    /// <summary>Frame times, newest on the right; spikes reach up.</summary>
    private void DrawGraph()
    {
        var pts = new PointCollection();
        int i = 0, n = _history.Count;
        double worst = 0;
        foreach (var v in _history) worst = Math.Max(worst, v);
        double scale = Math.Max(worst, 20);
        foreach (var v in _history)
        {
            double x = 54 - (n - 1 - i) * 1.0;
            pts.Add(new Point(x, 17 - Math.Clamp(v / scale, 0, 1) * 15));
            i++;
        }
        _graph.Points = pts;
        _graph.Stroke = _fps.Foreground;
    }

    private static string Rate(double bps) =>
        bps >= 1e6 ? $"{bps / 1e6:0.0}MB/s" : bps >= 1e3 ? $"{bps / 1e3:0}KB/s" : $"{bps:0}B/s";

    private bool _placed;
    private bool IsPlaced() => _placed;

    /// <summary>Top of the screen the game is on: left, centre or right.</summary>
    private void Place(IntPtr fg, string position)
    {
        if (_hwnd == IntPtr.Zero) return;
        var mon = fg != IntPtr.Zero ? Native.MonitorFromWindow(fg, Native.MONITOR_DEFAULTTONEAREST) : Native.MonitorFromPoint(new Native.POINT(0, 0), 1);
        var info = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfo(mon, ref info)) return;
        Native.GetWindowRect(_hwnd, out var me);
        var m = info.rcMonitor;
        int w = me.Width, margin = 10;
        int x = position switch
        {
            "Right" => m.Right - w - margin,
            "Center" => m.Left + (m.Width - w) / 2,
            _ => m.Left + margin,
        };
        Native.SetWindowPos(_hwnd, new IntPtr(-1), x, m.Top + margin, 0, 0, Native.SWP_NOACTIVATE | 0x0001 /* NOSIZE */);
        _placed = true;
    }

    public void Shutdown()
    {
        _timer.Stop();
        if (_hwnd != IntPtr.Zero) UnregisterHotKey(_hwnd, HotkeyId);
        _stats.Dispose();
        Close();
    }
}
