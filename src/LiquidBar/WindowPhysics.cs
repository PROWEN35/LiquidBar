using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace LiquidBar;

/// <summary>
/// Wobbly windows with gravity. When you start dragging a window by its title bar, LiquidBar
/// takes over: it snapshots the window, moves the real one out of sight and draws the snapshot
/// as a jelly sheet (a spring mesh) that follows the mouse. When you let go (or throw it) the
/// sheet falls to the bottom of the screen and bounces; once it settles the real window is put
/// exactly where it landed. Windows can't deform other apps' windows, hence the stand-in.
/// </summary>
internal sealed class WindowPhysics : IDisposable
{
    // ------------------------------------------------------------------ native
    private delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Native.POINT p);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Native.POINT p, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out Native.RECT r, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins m);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [StructLayout(LayoutKind.Sequential)] private struct Margins { public int L, R, T, B; }

    private const uint EVENT_SYSTEM_MOVESIZESTART = 0x000A, EVENT_SYSTEM_MINIMIZESTART = 0x0016, EVENT_SYSTEM_CAPTURESTART = 0x0008;
    private const uint WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;
    private const uint WM_NCHITTEST = 0x0084, WM_CANCELMODE = 0x001F, SMTO_ABORTIFHUNG = 0x0002;
    private const int HTCAPTION = 2;

    private readonly WinEventProc _proc;
    private readonly IntPtr _hook, _minHook, _capHook;
    private readonly uint _ownPid = (uint)Environment.ProcessId;

    public bool Enabled { get; set; } = true;

    /// <summary>The overlay is made once (and warmed up) at startup, then reused: building a window and
    /// the 3D pipeline at the moment you grab caused a ~200 ms hitch.</summary>
    internal static Window? Overlay;
    internal static IntPtr OverlayHwnd;

    private static Window MakeOverlay()
    {
        var w = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = false, Background = Brushes.Transparent,
            ShowInTaskbar = false, ShowActivated = false, Topmost = true, ResizeMode = ResizeMode.NoResize,
            Left = -32000, Top = -32000, Width = 10, Height = 10, IsHitTestVisible = false,
        };
        w.SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(w).Handle;
            var src = HwndSource.FromHwnd(h);
            // Not a WPF "AllowsTransparency" window (that copies every frame back from the GPU):
            // DWM composites the transparent pixels directly.
            if (src?.CompositionTarget != null) src.CompositionTarget.BackgroundColor = Colors.Transparent;
            var m = new Margins { L = -1, R = -1, T = -1, B = -1 };
            DwmExtendFrameIntoClientArea(h, ref m);
            long ex = (long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE);
            Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE));
            SetLayeredWindowAttributes(h, 0, 255, 2 /* LWA_ALPHA */);   // layered only so clicks pass through
            OverlayHwnd = h;
        };
        // Warm it up: show once with an empty 3D scene, then hide.
        // with the same kind of textured mesh a drag uses, so the GPU sets that pipeline up now
        var px = new WriteableBitmap(64, 64, 96, 96, PixelFormats.Bgra32, null);
        var warmMesh = new MeshGeometry3D
        {
            Positions = new Point3DCollection { new(0, 0, 0), new(8, 0, 0), new(0, -8, 0), new(8, -8, 0) },
            TextureCoordinates = new PointCollection { new(0, 0), new(1, 0), new(0, 1), new(1, 1) },
            TriangleIndices = new Int32Collection { 0, 2, 1, 1, 2, 3 },
        };
        var warmBrush = new ImageBrush(px);
        var warm = new Model3DGroup();
        warm.Children.Add(new AmbientLight(Colors.White));
        warm.Children.Add(new GeometryModel3D(warmMesh, new DiffuseMaterial(warmBrush)) { BackMaterial = new DiffuseMaterial(warmBrush) });
        var vp = new Viewport3D
        {
            IsHitTestVisible = false, Width = 10, Height = 10,
            Camera = new OrthographicCamera { Position = new Point3D(5, -5, 10), LookDirection = new Vector3D(0, 0, -1), UpDirection = new Vector3D(0, 1, 0), Width = 10 },
        };
        vp.Children.Add(new ModelVisual3D { Content = warm });
        w.Content = vp;
        w.Show();
        var hide = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        hide.Tick += (_, _) => { hide.Stop(); w.Hide(); w.Content = null; };
        hide.Start();
        return w;
    }

    public WindowPhysics()
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(() => Overlay ??= MakeOverlay()), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        _proc = OnWinEvent;
        _hook = SetWinEventHook(EVENT_SYSTEM_MOVESIZESTART, EVENT_SYSTEM_MOVESIZESTART, IntPtr.Zero, _proc, 0, 0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        _minHook = SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZESTART, IntPtr.Zero, _proc, 0, 0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        // Pressing a minimize button captures the mouse; that's our cue to photograph the window
        // while it's still on screen (by the time MINIMIZESTART arrives it has already shrunk).
        _capHook = SetWinEventHook(EVENT_SYSTEM_CAPTURESTART, EVENT_SYSTEM_CAPTURESTART, IntPtr.Zero, _proc, 0, 0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWinEvent(_hook);
        if (_minHook != IntPtr.Zero) UnhookWinEvent(_minHook);
        if (_capHook != IntPtr.Zero) UnhookWinEvent(_capHook);
        _drag?.Abort();
    }

    private Drag? _drag;

    private static readonly bool DebugOn = Environment.GetEnvironmentVariable("LIQUIDBAR_DEBUG_PHYSICS") == "1";
    private static void Dbg(string m) { if (DebugOn) App.Log(new Exception("dbg physics: " + m)); }

    private void OnWinEvent(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time)
    {
        try
        {
            if (!Enabled || _drag != null || obj != 0 || hwnd == IntPtr.Zero) return;
            hwnd = GetAncestor(hwnd, 2 /* GA_ROOT */);
            if (ev == EVENT_SYSTEM_CAPTURESTART)
            {
                if (Native.IsZoomed(hwnd) || IsIconic(hwnd) || !Native.IsWindowVisible(hwnd)) return;
                if (!Native.GetWindowRect(hwnd, out var wr)) return;
                GetCursorPos(out var cp);
                // Caption buttons sit in the top-right corner. (WM_NCHITTEST can't be trusted here:
                // Windows 11 draws its own, wider buttons than the classic hit test reports.)
                if (cp.Y < wr.Top || cp.Y - wr.Top > 56 || cp.X > wr.Right || wr.Right - cp.X > 280) return;
                GetWindowThreadProcessId(hwnd, out var cpid);
                if (cpid == _ownPid) return;
                Dbg($"capture prime hwnd={hwnd}");
                Drag.Prime(hwnd);
                return;
            }
            if (ev == EVENT_SYSTEM_MINIMIZESTART)
            {
                // Minimizing: the window drops to the taskbar and sinks into it.
                GetWindowThreadProcessId(hwnd, out var mpid);
                if (mpid == _ownPid) return;
                _drag = Drag.BeginFall(hwnd, () => _drag = null);
                Dbg($"minimize hwnd={hwnd} fall={_drag != null}");
                return;
            }
            if (Native.IsZoomed(hwnd) || IsIconic(hwnd) || !Native.IsWindowVisible(hwnd)) return;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == _ownPid) return;
            // Only moves by the title bar, not resizes.
            GetCursorPos(out var cur);
            var lp = new IntPtr((cur.Y << 16) | (cur.X & 0xFFFF));
            SendMessageTimeout(hwnd, WM_NCHITTEST, IntPtr.Zero, lp, SMTO_ABORTIFHUNG, 60, out var hit);
            if ((int)hit != HTCAPTION) return;
            _drag = Drag.Begin(hwnd, cur, () => _drag = null);
        }
        catch (Exception ex) { App.Log(ex); _drag = null; }
    }

    // ------------------------------------------------------------------ one drag
    private sealed class Drag
    {
        private const int G = 8;                      // mesh points per side
        private const double Margin = 120;            // room around the sheet for the wobble
        private readonly IntPtr _target;
        private readonly Native.RECT _winRect, _frame; // real window rect and its visible frame
        private readonly double _fw, _fh;              // frame size (px)
        private readonly Point _grab;                  // grab point inside the frame (px)
        private readonly Point[] _rest = new Point[G * G];
        private readonly Point[] _p = new Point[G * G];
        private readonly Vector[] _v = new Vector[G * G];
        private readonly double[] _k = new double[G * G];
        private readonly Window _overlay;
        private readonly MeshGeometry3D _mesh = new();
        private readonly Action _done;
        private Point _body;                           // frame top-left (screen px)
        private Vector _bodyV;
        private bool _dragging = true, _finished;
        private readonly Queue<(double t, Point p)> _history = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private double _last;
        private Native.RECT _area;                     // work area the sheet falls in
        private double _scale = 1;

        private readonly bool _falling;               // minimize: fall to the taskbar and sink in
        private double _sink = 1;                      // 1 full size .. 0 gone into the bar
        private bool _landed;
        private double _landedAt;
        private ImageBrush? _brush;

        private Drag(IntPtr target, Native.RECT win, Native.RECT frame, BitmapSource snap, Native.POINT cursor, Action done, bool falling = false)
        {
            _falling = falling;
            _dragging = !falling;
            _target = target; _winRect = win; _frame = frame; _done = done;
            _fw = frame.Width; _fh = frame.Height;
            _body = new Point(frame.Left, frame.Top);
            _grab = new Point(cursor.X - frame.Left, cursor.Y - frame.Top);
            double diag = Math.Sqrt(_fw * _fw + _fh * _fh);
            for (int j = 0; j < G; j++)
                for (int i = 0; i < G; i++)
                {
                    int n = j * G + i;
                    _rest[n] = new Point(_fw * i / (G - 1), _fh * j / (G - 1));
                    _p[n] = new Point(_body.X + _rest[n].X, _body.Y + _rest[n].Y);
                    double dist = (_rest[n] - _grab).Length;
                    _k[n] = 900 / (1 + dist / (diag * 0.22));   // far from the hand = looser = more wobble
                }

            // Mesh: a textured grid drawn with an orthographic camera (pixels -> DIPs).
            var tex = new PointCollection(G * G);
            var idx = new Int32Collection();
            for (int j = 0; j < G; j++)
                for (int i = 0; i < G; i++)
                {
                    tex.Add(new Point((double)i / (G - 1), (double)j / (G - 1)));
                    if (i < G - 1 && j < G - 1)
                    {
                        int a = j * G + i, b = a + 1, c = a + G, d = c + 1;
                        idx.Add(a); idx.Add(c); idx.Add(b);
                        idx.Add(b); idx.Add(c); idx.Add(d);
                    }
                }
            _mesh.TextureCoordinates = tex;
            _mesh.TriangleIndices = idx;
            var brush = new ImageBrush(snap) { ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 1, 1) };
            brush.Viewport = new Rect(0, 0, 1, 1);
            brush.ViewportUnits = BrushMappingMode.RelativeToBoundingBox;
            _brush = brush;
            var model = new GeometryModel3D(_mesh, new DiffuseMaterial(brush)) { BackMaterial = new DiffuseMaterial(brush) };
            var group = new Model3DGroup();
            group.Children.Add(new AmbientLight(Colors.White));
            group.Children.Add(model);
            var vp = new Viewport3D { IsHitTestVisible = false, ClipToBounds = false };
            vp.Children.Add(new ModelVisual3D { Content = group });
            _camera = new OrthographicCamera { LookDirection = new Vector3D(0, 0, -1), UpDirection = new Vector3D(0, 1, 0), NearPlaneDistance = 0.1, FarPlaneDistance = 100 };
            vp.Camera = _camera;
            _vp = vp;

            _vx = (int)SystemParameters.VirtualScreenLeft; _vy = (int)SystemParameters.VirtualScreenTop;
            Overlay ??= MakeOverlay();
            _overlay = Overlay;
            _overlay.Content = vp;
            _hwnd = OverlayHwnd;
            UpdateArea();
        }

        private readonly OrthographicCamera _camera;
        private readonly int _vx, _vy;
        private bool _sized;
        private int _frames, _worstAt; private double _sumDt, _maxDt; private bool _worstDragging;
        private readonly Viewport3D _vp;
        private IntPtr _hwnd;

        public static Drag? Begin(IntPtr hwnd, Native.POINT cursor, Action done)
        {
            if (!Native.GetWindowRect(hwnd, out var win)) return null;
            if (DwmGetWindowAttribute(hwnd, 9 /* EXTENDED_FRAME_BOUNDS */, out var frame, Marshal.SizeOf<Native.RECT>()) != 0) frame = win;
            if (frame.Width < 40 || frame.Height < 40 || frame.Width > 6000 || frame.Height > 4000) return null;
            var snap = Snapshot(hwnd, win, frame);
            if (snap == null) return null;
            // End the system's own move loop; from here on LiquidBar moves the window.
            SendMessageTimeout(hwnd, WM_CANCELMODE, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 100, out _);
            var d = new Drag(hwnd, win, frame, snap, cursor, done);
            d.Start();
            return d;
        }

        /// <summary>Minimize: snapshot the window and let it fall to the taskbar.</summary>
        private static (IntPtr hwnd, Native.RECT win, Native.RECT frame, BitmapSource snap, long at)? _primed;

        /// <summary>The minimize button is down: photograph the window while it's still there.</summary>
        public static void Prime(IntPtr hwnd)
        {
            if (!Native.GetWindowRect(hwnd, out var win)) return;
            if (DwmGetWindowAttribute(hwnd, 9 /* EXTENDED_FRAME_BOUNDS */, out var frame, Marshal.SizeOf<Native.RECT>()) != 0) frame = win;
            if (frame.Width < 40 || frame.Height < 40 || frame.Width > 6000 || frame.Height > 4000) return;
            var snap = Snapshot(hwnd, win, frame);
            if (snap != null) _primed = (hwnd, win, frame, snap, Environment.TickCount64);
        }

        public static Drag? BeginFall(IntPtr hwnd, Action done)
        {
            // Only the photo taken as the button went down is any good: the window has already shrunk.
            var p = _primed; _primed = null;
            if (p == null || p.Value.hwnd != hwnd || Environment.TickCount64 - p.Value.at > 4000) return null;
            var (_, win, frame, snap, _) = p.Value;
            var d = new Drag(hwnd, win, frame, snap, new Native.POINT(frame.Left + frame.Width / 2, frame.Top + 10), done, falling: true);
            d._bodyV = new Vector(0, -260);    // a little hop, then down it goes
            d.Start();
            return d;
        }

        private static BitmapSource? Snapshot(IntPtr hwnd, Native.RECT win, Native.RECT frame, bool preferPrint = false)
        {
            int w = win.Width, h = win.Height;
            var sdc = GetDC(IntPtr.Zero);
            var mdc = CreateCompatibleDC(sdc);
            var bmp = CreateCompatibleBitmap(sdc, w, h);
            var old = SelectObject(mdc, bmp);
            try
            {
                // The window is in front while you grab it, so copying its pixels off the screen is
                // instant; PrintWindow (asks the app to redraw) is the slow fallback.
                // (While minimizing, the window is already animating away, so ask it to draw itself.)
                bool ok = preferPrint ? PrintWindow(hwnd, mdc, 2) : BitBlt(mdc, 0, 0, w, h, sdc, win.Left, win.Top, 0x00CC0020 /* SRCCOPY */);
                if (!ok && !(preferPrint ? BitBlt(mdc, 0, 0, w, h, sdc, win.Left, win.Top, 0x00CC0020) : PrintWindow(hwnd, mdc, 2))) return null;
                var full = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                var crop = new Int32Rect(Math.Max(0, frame.Left - win.Left), Math.Max(0, frame.Top - win.Top),
                    Math.Min(frame.Width, w), Math.Min(frame.Height, h));
                var cropped = new CroppedBitmap(full, crop);
                cropped.Freeze();
                return cropped;
            }
            catch { return null; }
            finally
            {
                SelectObject(mdc, old);
                Native.DeleteObject(bmp);
                DeleteDC(mdc);
                ReleaseDC(IntPtr.Zero, sdc);
            }
        }

        private void Start()
        {
            int vw = (int)SystemParameters.VirtualScreenWidth, vh = (int)SystemParameters.VirtualScreenHeight;
            _overlay.Show();
            if (_hwnd == IntPtr.Zero) _hwnd = OverlayHwnd;
            Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, _vx, _vy, vw, vh, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            Place();
            // Hide the real window by moving it out of sight; it comes back where the sheet lands.
            // (Minimizing windows are already on their way out.)
            if (!_falling)
                Native.SetWindowPos(_target, IntPtr.Zero, -32000, -32000, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | 0x0004 /* NOZORDER */);
            _last = _clock.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += Tick;
        }

        private void UpdateArea()
        {
            var c = new Native.POINT((int)(_body.X + _fw / 2), (int)(_body.Y + _fh / 2));
            var mon = MonitorFromPoint(c, 2 /* NEAREST */);
            var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
            if (Native.GetMonitorInfo(mon, ref info)) _area = info.rcWork;
        }

        private void Tick(object? sender, EventArgs e)
        {
            if (_finished) return;
            double now = _clock.Elapsed.TotalSeconds;
            double raw = now - _last;
            double dt = Math.Clamp(raw, 1 / 240.0, 1 / 30.0);
            _last = now;
            _frames++; _sumDt += raw; if (raw > _maxDt) { _maxDt = raw; _worstAt = _frames; _worstDragging = _dragging; }
            try { Step(now, dt); }
            catch (Exception ex) { App.Log(ex); Finish(); }
        }

        private void Step(double now, double dt)
        {
            if (_dragging)
            {
                GetCursorPos(out var cur);
                _body = new Point(cur.X - _grab.X, cur.Y - _grab.Y);
                _history.Enqueue((now, new Point(cur.X, cur.Y)));
                while (_history.Count > 2 && now - _history.Peek().t > 0.09) _history.Dequeue();
                if ((GetAsyncKeyState(0x01) & 0x8000) == 0)
                {
                    // Let go: it stays right where you put it and the jelly settles.
                    _dragging = false;
                    _bodyV = default;
                }
            }
            else if (_falling)
            {
                UpdateArea();
                _bodyV.Y += 3800 * dt;                                    // gravity
                _body += _bodyV * dt;
                double floor = _area.Bottom - _fh, left = _area.Left, right = _area.Right - _fw, top = _area.Top;
                if (_body.Y > floor)
                {
                    _body.Y = Math.Max(top, floor);
                    _bodyV.Y = Math.Abs(_bodyV.Y) > 240 ? -_bodyV.Y * 0.34 : 0;   // bounce, then rest
                    _bodyV.X *= 0.82;                                            // friction on the floor
                    if (_bodyV.Y != 0) Kick(0, 1);
                }
                if (_body.X < left) { _body.X = left; _bodyV.X = Math.Abs(_bodyV.X) * 0.5; Kick(1, 0); }
                if (_body.X > right && right > left) { _body.X = right; _bodyV.X = -Math.Abs(_bodyV.X) * 0.5; Kick(-1, 0); }
                if (_body.Y < top) { _body.Y = top; _bodyV.Y = Math.Abs(_bodyV.Y) * 0.4; }
                bool onFloor = _body.Y >= floor - 0.5 || floor < top;
                if (onFloor && _bodyV.Y == 0) _bodyV.X *= Math.Pow(0.02, dt);   // slides to a stop
                // Once it has hit the floor, it sinks into the taskbar and fades.
                if (onFloor && !_landed) { _landed = true; _landedAt = now; }
                if (_landed && now - _landedAt > 0.22)
                {
                    _sink = Math.Max(0, _sink - dt / 0.26);
                    if (_brush != null) _brush.Opacity = Math.Sqrt(_sink);
                }
            }

            // Jelly: every mesh point springs toward where the rigid window would put it; points far
            // from the hand are looser, so the sheet bends and wobbles. The grabbed point is pinned.
            double maxDev = 0;
            for (int n = 0; n < _p.Length; n++)
            {
                var target = new Point(_body.X + _rest[n].X, _body.Y + _rest[n].Y);
                if (_sink < 1)
                {
                    var anchor = new Point(_body.X + _fw / 2, _body.Y + _fh + 30);
                    target = anchor + (target - anchor) * _sink;
                }
                double k = _dragging ? _k[n] : _k[n] * 1.3;
                double c = 2 * Math.Sqrt(k) * 0.22;
                var a = (target - _p[n]) * k - _v[n] * c;
                _v[n] += a * dt;
                _p[n] += _v[n] * dt;
                maxDev = Math.Max(maxDev, (target - _p[n]).Length);
            }
            if (_dragging) PinGrab();

            Place();

            if (_falling ? _sink <= 0.01 : !_dragging && maxDev < 1.0) Finish();
        }

        private void PinGrab()
        {
            // the point nearest the hand follows it exactly
            int best = 0; double bd = double.MaxValue;
            for (int n = 0; n < _rest.Length; n++) { double dd = (_rest[n] - _grab).Length; if (dd < bd) { bd = dd; best = n; } }
            _p[best] = new Point(_body.X + _rest[best].X, _body.Y + _rest[best].Y);
            _v[best] = default;
        }

        private void Kick(double dx, double dy)
        {
            // An impact shakes the sheet: give the loose points a push.
            for (int n = 0; n < _v.Length; n++) _v[n] += new Vector(dx, dy) * (180 + 600 * (1 - _k[n] / 900));
        }

        private void Place()
        {
            if (!_sized && _hwnd != IntPtr.Zero)
            {
                _scale = VisualTreeHelper.GetDpi(_overlay).DpiScaleX;
                double wd = SystemParameters.VirtualScreenWidth / _scale, hd = SystemParameters.VirtualScreenHeight / _scale;
                _vp.Width = wd; _vp.Height = hd;
                _camera.Width = wd;
                _camera.Position = new Point3D(wd / 2, -hd / 2, 10);
                _sized = true;
            }
            double s = _scale;
            var pts = new Point3DCollection(_p.Length);
            foreach (var q in _p) pts.Add(new Point3D((q.X - _vx) / s, -(q.Y - _vy) / s, 0));
            pts.Freeze();
            _mesh.Positions = pts;
        }

        private void Finish()
        {
            if (_finished) return;
            _finished = true;
            CompositionTarget.Rendering -= Tick;
            if (Environment.GetEnvironmentVariable("LIQUIDBAR_DEBUG_PHYSICS") == "1" && _frames > 0)
                App.Log(new Exception($"dbg physics: {_frames} frames, avg {1000 * _sumDt / _frames:0.0} ms, worst {1000 * _maxDt:0.0} ms at frame {_worstAt} (dragging={_worstDragging})"));
            if (!_falling)
            {
                int x = (int)Math.Round(_body.X) - (_frame.Left - _winRect.Left);
                int y = (int)Math.Round(_body.Y) - (_frame.Top - _winRect.Top);
                Native.SetWindowPos(_target, IntPtr.Zero, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | 0x0004 /* NOZORDER */);
                SetForegroundWindow(_target);
            }
            _overlay.Dispatcher.BeginInvoke(new Action(() => { _overlay.Hide(); _overlay.Content = null; }), System.Windows.Threading.DispatcherPriority.Background);
            _done();
        }

        /// <summary>Put the real window back where it started (used on shutdown or errors).</summary>
        public void Abort()
        {
            if (_finished) return;
            _finished = true;
            CompositionTarget.Rendering -= Tick;
            Native.SetWindowPos(_target, IntPtr.Zero, _winRect.Left, _winRect.Top, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | 0x0004);
            _overlay.Hide();
            _overlay.Content = null;
            _done();
        }
    }
}
