using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace LiquidBar;

/// <summary>
/// Applies the chosen look to every taskbar. Explorer resets the accent whenever
/// the Start menu opens, a window maximizes, etc., so it is reapplied on a timer.
/// </summary>
internal sealed class TaskbarEngine : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<IntPtr, SheenOverlay> _overlays = new();
    private readonly TaskbarShapes _shapes = new();
    private readonly HwndSource _messageWindow;
    private readonly uint _taskbarCreatedMsg;
    private bool _restored = true;
    private int _tick;

    public TaskbarEngine()
    {
        _taskbarCreatedMsg = Native.RegisterWindowMessage("TaskbarCreated");

        // TaskbarCreated is broadcast only to top-level windows, so use a hidden popup.
        var p = new HwndSourceParameters("LiquidBarEngine") { Width = 0, Height = 0, WindowStyle = unchecked((int)0x80000000) };
        _messageWindow = new HwndSource(p);
        _messageWindow.AddHook(WndProc);

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => Apply();

        // With "automatically hide the taskbar" on, follow the slide closely so nothing we
        // draw lingers on screen (or spills onto the monitor next to it) after the bar hides.
        _autoHideTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(30) };
        _autoHideTimer.Tick += (_, _) => FollowAutoHide();

        // Music makes the glass taskbar shiver: read the output level ~30 times a second.
        _musicTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _musicTimer.Tick += (_, _) => FollowMusic();
        _musicTimer.Start();
        _animTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        _animTimer.Tick += (_, _) => AnimateIslands();
    }

    private readonly IslandAnimator _animator = new();
    private DispatcherTimer _animTimer = null!;
    private DateTime _animLast;

    /// <summary>~60 fps while islands are springing to a new layout; stops when they settle.</summary>
    private void AnimateIslands()
    {
        var now = DateTime.UtcNow;
        double dt = Math.Clamp((now - _animLast).TotalSeconds, 0.001, 0.05);
        _animLast = now;
        bool moving = _animator.Step(dt);
        foreach (var tb in _lastShape.Keys.ToList())
        {
            var cur = _animator.Current(tb);
            if (cur == null) continue;
            double radius = _lastShape[tb].Radius;
            _lastShape[tb] = (cur, radius);
            if (Native.GetWindowRect(tb, out var r)) _shapes.Apply(tb, cur, radius, ClipToHome(tb, r));
            if (_overlays.TryGetValue(tb, out var o)) o.SetShape(cur, radius);
        }
        if (!moving) _animTimer.Stop();
    }

    private readonly DispatcherTimer _autoHideTimer;
    private readonly SnappyAutoHide _snappy = new();
    private readonly Dictionary<IntPtr, Native.RECT> _homeMonitor = new();
    private readonly HashSet<IntPtr> _hiddenBars = new();
    private bool _autoHide;
    private DateTime _autoHideCheckedAt = DateTime.MinValue;

    /// <summary>Raised with the primary taskbar's visibility whenever it changes.</summary>
    public event Action<bool>? PrimaryTaskbarShownChanged;
    private bool _primaryShown = true;

    public void Start()
    {
        Apply();
        _timer.Start();
    }

    public static bool IsAutoHideEnabled()
    {
        var data = new Native.APPBARDATA { cbSize = Marshal.SizeOf<Native.APPBARDATA>() };
        return ((uint)Native.SHAppBarMessage(Native.ABM_GETSTATE, ref data) & Native.ABS_AUTOHIDE) != 0;
    }

    /// <summary>
    /// True when the taskbar is fully on its own monitor. An auto-hidden taskbar leaves only a
    /// couple of pixels on screen and straddles the edge, so it is not inside any monitor.
    /// </summary>
    private bool IsShown(IntPtr taskbar)
    {
        if (!_autoHide) return true;
        if (!Native.GetWindowRect(taskbar, out var r) || r.Height < 4) return false;
        return HomeMonitor(taskbar, r) is Native.RECT home && Inside(r, home);
    }

    /// <summary>
    /// The monitor a taskbar belongs to. When the bar is fully on one screen that is its home.
    /// When it is auto-hidden it straddles two screens and its home is the one holding only
    /// the thin sliver (the smallest overlap).
    /// </summary>
    private Native.RECT? HomeMonitor(IntPtr taskbar, Native.RECT r)
    {
        var monitors = new List<Native.RECT>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr _, IntPtr _, ref Native.RECT m, IntPtr _) => { monitors.Add(m); return true; }, IntPtr.Zero);

        foreach (var m in monitors)
        {
            if (Inside(r, m))
            {
                _homeMonitor[taskbar] = m;
                return m;
            }
        }
        if (_homeMonitor.TryGetValue(taskbar, out var cached)) return cached;

        Native.RECT? best = null;
        long bestArea = long.MaxValue;
        foreach (var m in monitors)
        {
            long w = Math.Min(r.Right, m.Right) - Math.Max(r.Left, m.Left);
            long h = Math.Min(r.Bottom, m.Bottom) - Math.Max(r.Top, m.Top);
            if (w <= 0 || h <= 0) continue;
            if (w * h < bestArea) { bestArea = w * h; best = m; }
        }
        if (best is Native.RECT b) _homeMonitor[taskbar] = b;
        return best;
    }

    /// <summary>Window-relative clip keeping a taskbar on its own monitor, or null if it already is.</summary>
    private System.Windows.Rect? ClipToHome(IntPtr taskbar, Native.RECT r)
    {
        if (!_autoHide || HomeMonitor(taskbar, r) is not Native.RECT m || Inside(r, m)) return null;
        double left = Math.Max(r.Left, m.Left) - r.Left, top = Math.Max(r.Top, m.Top) - r.Top;
        double right = Math.Min(r.Right, m.Right) - r.Left, bottom = Math.Min(r.Bottom, m.Bottom) - r.Top;
        if (right <= left || bottom <= top) return new System.Windows.Rect(0, 0, 0, 0);
        return new System.Windows.Rect(left, top, right - left, bottom - top);
    }

    private readonly Dictionary<IntPtr, (List<System.Windows.Rect>? Shape, double Radius)> _lastShape = new();

    /// <summary>
    /// True while an auto-hidden taskbar is tucked away, leaving only its thin sliver on its own
    /// screen. Windows draws the glass accent across the whole window and ignores the clip
    /// region, so the rest of the bar would show as a band on the neighbouring monitor.
    /// </summary>
    private bool Tucked(IntPtr taskbar, Native.RECT r) =>
        ClipToHome(taskbar, r) is System.Windows.Rect c && Math.Min(c.Width, c.Height) <= 4;

    private readonly HashSet<IntPtr> _accentOff = new();
    private readonly Dictionary<IntPtr, TaskbarMode> _lastMode = new();
    private readonly Dictionary<IntPtr, int> _accentNow = new();
    private readonly Dictionary<IntPtr, bool> _lastGlass = new();
    private readonly Dictionary<IntPtr, TaskbarGlass> _glassBars = new();

    /// <summary>
    /// Set the glass accent. When it changes, Windows stops honouring the window's clip region
    /// for the glass, so the region is re-applied right after.
    /// </summary>
    private void Accent(IntPtr tb, TaskbarMode mode, AppSettings s, bool glassBehind = false)
    {
        SetAccent(tb, mode, s, glassBehind);
        int key = (int)mode + (glassBehind ? 100 : 0);
        if (!_accentNow.TryGetValue(tb, out var was) || was != key)
        {
            _accentNow[tb] = key;
            _shapes.Invalidate(tb);
        }
    }

    private readonly DispatcherTimer _musicTimer;
    private double _musicLevel;

    private void FollowMusic()
    {
        if (_glassBars.Count == 0) return;
        double peak = AudioVolume.TryGetPeaks(out var l, out var r) ? Math.Max(l, r) : 0;
        // Fast attack, slower release, like a VU meter.
        _musicLevel = peak > _musicLevel ? _musicLevel + (peak - _musicLevel) * 0.6 : _musicLevel * 0.82;
        double lv = Math.Clamp(Math.Pow(_musicLevel, 0.7), 0, 1);
        foreach (var g in _glassBars.Values) g.SetLevel(lv < 0.01 ? 0 : lv);
    }

    /// <summary>Debug only (LIQUIDBAR_TASKBAR_SHOT=file): photograph the primary taskbar's glass once it is showing.</summary>
    public async System.Threading.Tasks.Task DebugTaskbarShotAsync(string file)
    {
        for (int i = 0; i < 200; i++)
        {
            await System.Threading.Tasks.Task.Delay(100);
            var tb = Native.FindWindow("Shell_TrayWnd", null);
            if (i % 20 == 0) App.Log(new Exception($"dbg shot: bars={_glassBars.Count} has={_glassBars.ContainsKey(tb)} vis={(_glassBars.TryGetValue(tb, out var gg) && gg.IsVisible)} shown={IsShown(tb)}"));
            if (_glassBars.TryGetValue(tb, out var g) && g.IsVisible && IsShown(tb))
            {
                await System.Threading.Tasks.Task.Delay(1500);   // let a few backdrop frames arrive
                try { await g.ShotAsync(file); App.Log(new Exception("dbg shot saved " + System.IO.File.Exists(file))); }
                catch (Exception ex) { App.Log(ex); }
                return;
            }
        }
    }

    /// <summary>Show, move or hide the Liquid Glass layer under a taskbar.</summary>
    private void SyncGlass(IntPtr tb, bool want, List<System.Windows.Rect>? shape, double radius)
    {
        if (!_glassBars.TryGetValue(tb, out var g))
        {
            if (!want) return;
            g = new TaskbarGlass(tb);
            _glassBars[tb] = g;
        }
        g.Sync(want, shape, radius, SettingsStore.Current.PullLook);
    }

    private static bool Inside(Native.RECT r, Native.RECT m) =>
        r.Left >= m.Left && r.Top >= m.Top && r.Right <= m.Right && r.Bottom <= m.Bottom;

    private void FollowAutoHide()
    {
        if (!_autoHide) { _autoHideTimer.Stop(); return; }
        bool reappeared = false;
        foreach (var tb in FindTaskbars())
        {
            // Keep the sliding bar clipped to its own screen every frame of the slide.
            if (Native.GetWindowRect(tb, out var r))
            {
                var last = _lastShape.TryGetValue(tb, out var ls) ? ls : (null, 0);
                _shapes.Apply(tb, last.Shape, last.Radius, ClipToHome(tb, r));
                // Glass off while tucked away, back on the moment it starts sliding out.
                // A fully clear bar (our glass layer draws the glass) has nothing to spill, and
                // turning its accent off shows it bare black while it slides back up.
                bool lg = _lastGlass.TryGetValue(tb, out var g0) && g0;
                bool tucked = Tucked(tb, r);
                bool accentOff = tucked && !lg;
                if (accentOff && _accentOff.Add(tb)) Accent(tb, TaskbarMode.Normal, SettingsStore.Current);
                else if (!accentOff && _accentOff.Remove(tb)) Accent(tb, _lastMode.TryGetValue(tb, out var lm) ? lm : SettingsStore.Current.Mode, SettingsStore.Current, lg);
                if (_glassBars.ContainsKey(tb)) SyncGlass(tb, lg && !tucked, last.Shape, last.Radius);
            }

            bool shown = IsShown(tb);
            if (Native.GetWindowRect(tb, out var br) && HomeMonitor(tb, br) is Native.RECT home)
            {
                try { _snappy.Tick(tb, br, home, shown); } catch (Exception ex) { App.Log(ex); }
            }
            if (!shown)
            {
                if (_hiddenBars.Add(tb) && _overlays.TryGetValue(tb, out var o)) o.Sync(false, null, 0, default);
            }
            else if (_hiddenBars.Remove(tb))
            {
                reappeared = true;
            }
            if (tb == Native.FindWindow("Shell_TrayWnd", null) && shown != _primaryShown)
            {
                _primaryShown = shown;
                PrimaryTaskbarShownChanged?.Invoke(shown);
            }
        }
        if (reappeared) Apply();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == _taskbarCreatedMsg)
        {
            // Explorer restarted: old taskbar handles and the helper DLL are gone.
            foreach (var o in _overlays.Values) o.Close();
            _overlays.Clear();
            Dispatcher.CurrentDispatcher.BeginInvoke(Apply, DispatcherPriority.Background);
        }
        return IntPtr.Zero;
    }

    public static List<IntPtr> FindTaskbars()
    {
        var list = new List<IntPtr>();
        var main = Native.FindWindow("Shell_TrayWnd", null);
        if (main != IntPtr.Zero) list.Add(main);
        Native.EnumWindows((h, _) =>
        {
            if (Native.ClassOf(h) == "Shell_SecondaryTrayWnd") list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public void Apply()
    {
        var s = SettingsStore.Current;
        var taskbars = FindTaskbars();

        if ((DateTime.UtcNow - _autoHideCheckedAt).TotalSeconds > 2)
        {
            _autoHideCheckedAt = DateTime.UtcNow;
            bool was = _autoHide;
            _autoHide = IsAutoHideEnabled();
            if (_autoHide && !_autoHideTimer.IsEnabled) _autoHideTimer.Start();
            if (!_autoHide && was)
            {
                _hiddenBars.Clear();
                if (!_primaryShown) { _primaryShown = true; PrimaryTaskbarShownChanged?.Invoke(true); }
            }
        }

        bool useHelper = TapHelper.IsWindows11 && s.Win11Helper;
        if (useHelper && s.Mode != TaskbarMode.Normal)
        {
            // Retry loading every ~5 s if Explorer was not ready.
            if (!TapHelper.IsLoaded && _tick % 25 == 0) TapHelper.EnsureLoaded();
        }

        HashSet<IntPtr> maximizedMonitors = s.SolidWhenMaximized ? MonitorsWithMaximizedWindow() : new();
        IntPtr fullscreenMonitor = FullscreenMonitor();
        bool anyEffect = false;

        _shapes.SetScanning(s.Shape == TaskbarShape.Islands, taskbars);
        var tint = TintColor(s);

        foreach (var tb in taskbars)
        {
            var monitor = Native.MonitorFromWindow(tb, Native.MONITOR_DEFAULTTONEAREST);
            bool solid = maximizedMonitors.Contains(monitor);
            var mode = solid ? TaskbarMode.Normal : s.Mode;
            anyEffect |= mode != TaskbarMode.Normal;
            Native.GetWindowRect(tb, out var bounds);
            _lastMode[tb] = mode;
            bool tucked = Tucked(tb, bounds);
            // Liquid Glass: the taskbar goes fully clear and our own glass layer draws beneath it.
            bool useGlass = mode == TaskbarMode.LiquidGlass && monitor != fullscreenMonitor && TaskbarGlass.Available;
            _lastGlass[tb] = useGlass;
            bool accentOff = tucked && !useGlass;
            if (accentOff) _accentOff.Add(tb); else _accentOff.Remove(tb);
            Accent(tb, accentOff ? TaskbarMode.Normal : mode, s, useGlass);

            var target = solid ? null : _shapes.Compute(tb, bounds, s.Shape, s);
            List<System.Windows.Rect>? shape;
            if (target == null)
            {
                _animator.Clear(tb);
                shape = null;
            }
            else
            {
                _animator.SetTarget(tb, target);
                shape = _animator.Current(tb) ?? target;
                if (_animator.Moving && !_animTimer.IsEnabled) { _animLast = DateTime.UtcNow; _animTimer.Start(); }
            }
            double radius = TaskbarShapes.Radius(tb, target, s);
            _lastShape[tb] = (shape, radius);
            _shapes.Apply(tb, shape, radius, ClipToHome(tb, bounds));

            SyncGlass(tb, useGlass && !tucked, shape, radius);
            bool glass = mode == TaskbarMode.LiquidGlass && s.Sheen && !useGlass;   // the shader draws its own highlights
            bool border = !solid && s.Border != BorderStyle.Off;
            bool shown = IsShown(tb);
            if (!shown) _hiddenBars.Add(tb); else _hiddenBars.Remove(tb);
            bool wantOverlay = (glass || border) && monitor != fullscreenMonitor && shown;
            if (!_overlays.TryGetValue(tb, out var overlay))
            {
                if (!wantOverlay) continue;
                overlay = new SheenOverlay(tb);
                _overlays[tb] = overlay;
            }
            overlay.Sync(wantOverlay, shape, radius, new OverlayLook(glass, s.CursorGlow, solid ? BorderStyle.Off : s.Border, tint));
        }

        foreach (var dead in _overlays.Keys.Where(h => !taskbars.Contains(h)).ToList())
        {
            _overlays[dead].Close();
            _overlays.Remove(dead);
        }
        foreach (var dead in _glassBars.Keys.Where(h => !taskbars.Contains(h)).ToList())
        {
            _glassBars[dead].Close();
            _glassBars.Remove(dead);
        }

        if (useHelper) TapHelper.SetBackgroundHidden(anyEffect);
        else if (_tick % 25 == 0 && TapHelper.IsLoaded) TapHelper.SetBackgroundHidden(false);

        _restored = false;
        _tick++;
    }

    /// <summary>Tint in use: the wallpaper's colour when "Match wallpaper" is on.</summary>
    public static string EffectiveTint(AppSettings s) => s.MatchWallpaper ? WallpaperColor.Hex(s.TintColor) : s.TintColor;

    private static System.Windows.Media.Color TintColor(AppSettings s)
    {
        uint abgr = ToAbgr(EffectiveTint(s), 100);
        return System.Windows.Media.Color.FromRgb((byte)(abgr & 0xFF), (byte)((abgr >> 8) & 0xFF), (byte)((abgr >> 16) & 0xFF));
    }

    private static void SetAccent(IntPtr hwnd, TaskbarMode mode, AppSettings s, bool glassBehind = false)
    {
        uint tint = ToAbgr(EffectiveTint(s), s.TintOpacity);
        var policy = new Native.AccentPolicy();
        if (glassBehind && mode != TaskbarMode.Normal)
        {
            // Fully clear: our TaskbarGlass layer underneath draws the glass.
            policy.AccentState = Native.AccentState.TransparentGradient;
            policy.AccentFlags = 2;
            policy.GradientColor = 0;
            Post(hwnd, policy);
            return;
        }
        switch (mode)
        {
            case TaskbarMode.Normal:
                policy.AccentState = Native.AccentState.Disabled;
                break;
            case TaskbarMode.Clear:
                policy.AccentState = Native.AccentState.TransparentGradient;
                policy.AccentFlags = 2;
                policy.GradientColor = tint;
                break;
            case TaskbarMode.Blur:
                policy.AccentState = Native.AccentState.BlurBehind;
                policy.AccentFlags = 2;
                policy.GradientColor = tint;
                break;
            case TaskbarMode.Acrylic:
                policy.AccentState = Native.AccentState.AcrylicBlurBehind;
                policy.AccentFlags = 2;
                policy.GradientColor = Math.Max(tint >> 24, 1u) << 24 | (tint & 0xFFFFFF);
                break;
            case TaskbarMode.LiquidGlass:
                // Light acrylic with a faint tint; the overlay adds the glass highlights.
                policy.AccentState = Native.AccentState.AcrylicBlurBehind;
                policy.AccentFlags = 2;
                uint alpha = (uint)Math.Clamp(s.TintOpacity * 255 / 100, 1, 255);
                policy.GradientColor = alpha << 24 | (tint & 0xFFFFFF);
                break;
        }
        Post(hwnd, policy);
    }

    /// <summary>Sets the accent off the UI thread (see <see cref="ShellQueue"/>).</summary>
    private static void Post(IntPtr hwnd, Native.AccentPolicy policy) =>
        ShellQueue.Post(hwnd, "accent", () => Send(hwnd, policy));

    internal static void Send(IntPtr hwnd, Native.AccentPolicy policy)
    {
        int size = Marshal.SizeOf<Native.AccentPolicy>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, ptr, false);
            var data = new Native.WindowCompositionAttribData
            {
                Attribute = Native.WCA_ACCENT_POLICY,
                Data = ptr,
                SizeOfData = size,
            };
            Native.SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public static uint ToAbgr(string hex, int opacityPercent)
    {
        hex = hex.TrimStart('#');
        if (hex.Length != 6 || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            rgb = 0xFFFFFF;
        uint r = (rgb >> 16) & 0xFF, g = (rgb >> 8) & 0xFF, b = rgb & 0xFF;
        uint a = (uint)Math.Clamp(opacityPercent * 255 / 100, 0, 255);
        return a << 24 | b << 16 | g << 8 | r;
    }

    internal static HashSet<IntPtr> MonitorsWithMaximizedWindow()
    {
        var set = new HashSet<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            if (Native.IsWindowVisible(h) && Native.IsZoomed(h) && !Native.IsIconic(h) && !Native.IsCloaked(h))
                set.Add(Native.MonitorFromWindow(h, Native.MONITOR_DEFAULTTONEAREST));
            return true;
        }, IntPtr.Zero);
        return set;
    }

    internal static IntPtr FullscreenMonitor()
    {
        var fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == Native.GetShellWindow()) return IntPtr.Zero;
        var cls = Native.ClassOf(fg);
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return IntPtr.Zero;
        if (Native.IsZoomed(fg)) return IntPtr.Zero;   // maximized, not fullscreen (it covers the hidden taskbar's area with auto-hide on)
        if (!Native.GetWindowRect(fg, out var r)) return IntPtr.Zero;
        var mon = Native.MonitorFromWindow(fg, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfo(mon, ref info)) return IntPtr.Zero;
        var m = info.rcMonitor;
        return r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom ? mon : IntPtr.Zero;
    }

    /// <summary>Put every taskbar back to stock. Safe to call more than once.</summary>
    public void Restore()
    {
        if (_restored) return;
        _restored = true;
        _timer.Stop();
        _autoHideTimer.Stop();
        _musicTimer.Stop();
        // Queued calls must not land after the bar is put back.
        ShellQueue.Cancel();
        ShellQueue.Flush(600);
        _shapes.ClearAll();
        foreach (var tb in FindTaskbars()) Send(tb, new Native.AccentPolicy { AccentState = Native.AccentState.Disabled });
        TapHelper.SetBackgroundHidden(false);
        foreach (var o in _overlays.Values) o.Close();
        _overlays.Clear();
        foreach (var g in _glassBars.Values) g.Close();
        _glassBars.Clear();
    }

    public static void RestoreStatic()
    {
        TaskbarShapes.ClearRegions(FindTaskbars());
        foreach (var tb in FindTaskbars()) Send(tb, new Native.AccentPolicy { AccentState = Native.AccentState.Disabled });
        TapHelper.SetBackgroundHidden(false);
    }

    public void Dispose()
    {
        Restore();
        _shapes.Dispose();
        _messageWindow.Dispose();
    }
}
