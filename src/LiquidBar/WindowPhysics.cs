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

    private const uint EVENT_SYSTEM_MOVESIZESTART = 0x000A;
    private const uint WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;
    private const uint WM_NCHITTEST = 0x0084, WM_CANCELMODE = 0x001F, SMTO_ABORTIFHUNG = 0x0002;
    private const int HTCAPTION = 2;

    private readonly WinEventProc _proc;
    private readonly IntPtr _hook;
    private readonly uint _ownPid = (uint)Environment.ProcessId;

    public bool Enabled { get; set; } = true;

    public WindowPhysics()
    {
        _proc = OnWinEvent;
        _hook = SetWinEventHook(EVENT_SYSTEM_MOVESIZESTART, EVENT_SYSTEM_MOVESIZESTART, IntPtr.Zero, _proc, 0, 0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWinEvent(_hook);
        _drag?.Abort();
    }

    private Drag? _drag;

    private void OnWinEvent(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time)
    {
        try
        {
            if (!Enabled || _drag != null || obj != 0 || hwnd == IntPtr.Zero) return;
            hwnd = GetAncestor(hwnd, 2 /* GA_ROOT */);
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

        private Drag(IntPtr target, Native.RECT win, Native.RECT frame, BitmapSource snap, Native.POINT cursor, Action done)
        {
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
            var model = new GeometryModel3D(_mesh, new DiffuseMaterial(brush)) { BackMaterial = new DiffuseMaterial(brush) };
            var group = new Model3DGroup();
            group.Children.Add(new AmbientLight(Colors.White));
            group.Children.Add(model);
            var vp = new Viewport3D { IsHitTestVisible = false, ClipToBounds = false };
            vp.Children.Add(new ModelVisual3D { Content = group });
            _camera = new OrthographicCamera { LookDirection = new Vector3D(0, 0, -1), UpDirection = new Vector3D(0, 1, 0), NearPlaneDistance = 0.1, FarPlaneDistance = 100 };
            vp.Camera = _camera;
            _vp = vp;

            _overlay = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
                ShowInTaskbar = false, ShowActivated = false, Topmost = true, ResizeMode = ResizeMode.NoResize,
                Left = -32000, Top = -32000, Width = 10, Height = 10, Content = vp, IsHitTestVisible = false,
            };
            _overlay.SourceInitialized += (_, _) =>
            {
                var h = new WindowInteropHelper(_overlay).Handle;
                long ex = (long)Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE);
                Native.SetWindowLongPtr(h, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED | Native.WS_EX_NOACTIVATE));
                _hwnd = h;
            };
            UpdateArea();
        }

        private readonly OrthographicCamera _camera;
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

        private static BitmapSource? Snapshot(IntPtr hwnd, Native.RECT win, Native.RECT frame)
        {
            int w = win.Width, h = win.Height;
            var sdc = GetDC(IntPtr.Zero);
            var mdc = CreateCompatibleDC(sdc);
            var bmp = CreateCompatibleBitmap(sdc, w, h);
            var old = SelectObject(mdc, bmp);
            try
            {
                if (!PrintWindow(hwnd, mdc, 2 /* PW_RENDERFULLCONTENT */)) return null;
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
            _overlay.Show();
            Place();
            // Hide the real window by moving it out of sight; it comes back where the sheet lands.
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
            double dt = Math.Clamp(now - _last, 1 / 240.0, 1 / 30.0);
            _last = now;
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
                    // Let go: keep the hand's speed (a throw), then gravity takes over.
                    _dragging = false;
                    var first = _history.Peek();
                    double span = Math.Max(0.016, now - first.t);
                    _bodyV = new Vector((cur.X - first.p.X) / span, (cur.Y - first.p.Y) / span);
                    if (_bodyV.Length > 4500) _bodyV *= 4500 / _bodyV.Length;
                    UpdateArea();
                }
            }
            else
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
            }

            // Jelly: every mesh point springs toward where the rigid window would put it; points far
            // from the hand are looser, so the sheet bends and wobbles. The grabbed point is pinned.
            double maxDev = 0;
            for (int n = 0; n < _p.Length; n++)
            {
                var target = new Point(_body.X + _rest[n].X, _body.Y + _rest[n].Y);
                double k = _dragging ? _k[n] : _k[n] * 1.3;
                double c = 2 * Math.Sqrt(k) * 0.22;
                var a = (target - _p[n]) * k - _v[n] * c;
                _v[n] += a * dt;
                _p[n] += _v[n] * dt;
                maxDev = Math.Max(maxDev, (target - _p[n]).Length);
            }
            if (_dragging) PinGrab();

            Place();

            if (!_dragging && _bodyV.Length < 12 && maxDev < 1.2 && _body.Y >= _area.Bottom - _fh - 1) Finish();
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
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var q in _p) { minX = Math.Min(minX, q.X); minY = Math.Min(minY, q.Y); maxX = Math.Max(maxX, q.X); maxY = Math.Max(maxY, q.Y); }
            double ox = Math.Floor(minX - Margin), oy = Math.Floor(minY - Margin);
            int w = (int)Math.Ceiling(maxX - minX + 2 * Margin), h = (int)Math.Ceiling(maxY - minY + 2 * Margin);
            if (_hwnd != IntPtr.Zero)
            {
                _scale = VisualTreeHelper.GetDpi(_overlay).DpiScaleX;
                Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, (int)ox, (int)oy, w, h, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            }
            double s = _scale, wd = w / s, hd = h / s;
            _vp.Width = wd; _vp.Height = hd;
            _camera.Width = wd;
            _camera.Position = new Point3D(wd / 2, -hd / 2, 10);
            var pts = new Point3DCollection(_p.Length);
            foreach (var q in _p) pts.Add(new Point3D((q.X - ox) / s, -(q.Y - oy) / s, 0));
            pts.Freeze();
            _mesh.Positions = pts;
        }

        private void Finish()
        {
            if (_finished) return;
            _finished = true;
            CompositionTarget.Rendering -= Tick;
            int x = (int)Math.Round(_body.X) - (_frame.Left - _winRect.Left);
            int y = (int)Math.Round(_body.Y) - (_frame.Top - _winRect.Top);
            Native.SetWindowPos(_target, IntPtr.Zero, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | 0x0004 /* NOZORDER */);
            SetForegroundWindow(_target);
            _overlay.Dispatcher.BeginInvoke(new Action(() => _overlay.Close()), System.Windows.Threading.DispatcherPriority.Background);
            _done();
        }

        /// <summary>Put the real window back where it started (used on shutdown or errors).</summary>
        public void Abort()
        {
            if (_finished) return;
            _finished = true;
            CompositionTarget.Rendering -= Tick;
            Native.SetWindowPos(_target, IntPtr.Zero, _winRect.Left, _winRect.Top, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | 0x0004);
            _overlay.Close();
            _done();
        }
    }
}
