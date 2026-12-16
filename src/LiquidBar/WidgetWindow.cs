using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LiquidBar;

/// <summary>Borderless, transparent window hosting one HTML widget.</summary>
internal sealed class WidgetWindow : Window
{
    public WidgetManifest Manifest { get; }

    private readonly WidgetState _state;
    private readonly WidgetManager _manager;
    private readonly WebView2CompositionControl _web;
    private readonly string _host;
    private readonly DispatcherTimer _saveTimer;
    private IntPtr _hwnd;

    public WidgetWindow(WidgetManifest manifest, WidgetState state, WidgetManager manager, int index)
    {
        Manifest = manifest;
        _state = state;
        _manager = manager;
        _host = "w-" + Regex.Replace(manifest.Id, "[^a-z0-9-]", "-") + ".liquidbar";

        Title = manifest.Name;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Width = manifest.Width;
        Height = manifest.Height;
        Topmost = state.OnTop;
        ShowActivated = false;

        var work = SystemParameters.WorkArea;
        double left = state.X ?? work.Right - manifest.Width - 24;
        double top = state.Y ?? work.Top + 24 + (index * 36 % Math.Max(1, (int)(work.Height - manifest.Height - 48)));
        if (!OnAnyScreen(left, top)) { left = work.Right - manifest.Width - 24; top = work.Top + 24; }
        Left = left;
        Top = top;

        _web = new WebView2CompositionControl { DefaultBackgroundColor = System.Drawing.Color.Transparent };
        Content = _web;

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            _state.X = Left;
            _state.Y = Top;
            SettingsStore.Save();
        };
        LocationChanged += (_, _) =>
        {
            _saveTimer.Stop();
            _saveTimer.Start();
            _manager.OnWidgetMoved();
        };
    }

    private static bool OnAnyScreen(double x, double y) =>
        x > SystemParameters.VirtualScreenLeft - 50 &&
        y > SystemParameters.VirtualScreenTop - 50 &&
        x < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 40 &&
        y < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        var ex = (long)Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex | Native.WS_EX_TOOLWINDOW));
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        if (!_state.OnTop) SendToBottom();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd, hwndInsertAfter;
        public int x, y, cx, cy;
        public uint flags;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_WINDOWPOSCHANGING = 0x0046;
        const uint SWP_NOZORDER = 0x0004;
        if (msg == WM_WINDOWPOSCHANGING && !_state.OnTop && !_overDesktop)
        {
            // Desktop widgets stay under every normal window.
            var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if ((pos.flags & SWP_NOZORDER) == 0)
            {
                pos.hwndInsertAfter = Native.HWND_BOTTOM;
                Marshal.StructureToPtr(pos, lParam, false);
            }
        }
        return IntPtr.Zero;
    }

    private bool _overDesktop;

    /// <summary>
    /// Pinned to the desktop: under every app normally, but when the desktop itself is in front
    /// (Show desktop, Win+D, clicking the wallpaper) the widgets come forward over it.
    /// </summary>
    public void SetOverDesktop(bool over)
    {
        if (_state.OnTop || _hwnd == IntPtr.Zero || over == _overDesktop) return;
        _overDesktop = over;
        if (over) Native.SetWindowPos(_hwnd, IntPtr.Zero /* HWND_TOP */, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
        else SendToBottom();
    }

    private void SendToBottom() =>
        Native.SetWindowPos(_hwnd, Native.HWND_BOTTOM, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);

    public async Task InitializeAsync()
    {
        try
        {
            var env = await _manager.EnvironmentAsync();
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            var s = core.Settings;
            s.AreDevToolsEnabled = Environment.GetEnvironmentVariable("LIQUIDBAR_DEVTOOLS") == "1";
            s.AreDefaultContextMenusEnabled = false;
            s.AreHostObjectsAllowed = false;
            s.IsStatusBarEnabled = false;
            s.IsZoomControlEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = false;
            s.IsGeneralAutofillEnabled = false;
            s.IsPasswordAutosaveEnabled = false;

            core.SetVirtualHostNameToFolderMapping(_host, Manifest.Folder, CoreWebView2HostResourceAccessKind.DenyCors);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(BridgeScript());

            core.NavigationStarting += (_, e) =>
            {
                if (!e.Uri.StartsWith($"https://{_host}/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true;
            };
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                OpenExternal(e.Uri);
            };
            core.PermissionRequested += (_, e) =>
            {
                // Widgets never show browser permission prompts. Location is granted only to
                // packs that list "location" in their manifest (the Weather widget).
                e.State = e.PermissionKind == CoreWebView2PermissionKind.Geolocation && Manifest.Wants("location")
                    ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            };
            core.WebMessageReceived += OnMessage;
            core.Navigate($"https://{_host}/{Manifest.Entry.Replace('\\', '/')}");
        }
        catch (Exception ex)
        {
            App.Log(ex);
            MessageBox.Show($"Widget \"{Manifest.Name}\" could not start.\n\n{ex.Message}\n\nLiquidBar widgets need the Microsoft Edge WebView2 Runtime.",
                "LiquidBar", MessageBoxButton.OK, MessageBoxImage.Warning);
            Close();
        }
    }

    private string BridgeScript()
    {
        var id = JsonSerializer.Serialize(Manifest.Id);
        return @"(() => {
  const wv = window.chrome && window.chrome.webview;
  if (!wv) return;
  const subs = {};
  const setAccent = a => document.documentElement && document.documentElement.style.setProperty('--lb-accent', a);
  setAccent(" + JsonSerializer.Serialize(WidgetManager.Accent) + @");
  const setMaterial = m => document.documentElement && (document.documentElement.dataset.material = m);
  setMaterial(" + JsonSerializer.Serialize(WidgetManager.Material) + @");
  document.addEventListener('DOMContentLoaded', () => setMaterial(" + JsonSerializer.Serialize(WidgetManager.Material) + @"));
  document.addEventListener('DOMContentLoaded', () => setAccent(" + JsonSerializer.Serialize(WidgetManager.Accent) + @"));
  window.LiquidBar = {
    widgetId: " + id + @",
    on(type, cb) { (subs[type] = subs[type] || []).push(cb); },
    openUrl(url) { wv.postMessage({ type: 'openUrl', url: String(url) }); },
    resize(width, height) { wv.postMessage({ type: 'resize', width: +width, height: +height }); },
    menu() { wv.postMessage({ type: 'menu' }); },
    media(action) { wv.postMessage({ type: 'media', action: String(action) }); },
    setVolume(value) { wv.postMessage({ type: 'volume', value: +value }); },
    locate() { wv.postMessage({ type: 'locate' }); }
  };
  wv.addEventListener('message', e => {
    const m = e.data; if (!m || !m.type) return;
    if (m.type === 'theme' && m.accent) setAccent(m.accent);
    if (m.type === 'theme' && m.material) setMaterial(m.material);
    (subs[m.type] || []).forEach(f => { try { f(m); } catch (err) { console.error(err); } });
  });
  document.addEventListener('mousedown', e => {
    if (e.button !== 0) return;
    if (e.target.closest('input,textarea,select,button,a,label,[contenteditable],[data-no-drag]')) return;
    wv.postMessage({ type: 'drag' });
  }, true);
  document.addEventListener('contextmenu', e => { e.preventDefault(); wv.postMessage({ type: 'menu' }); });

  // Liquid merge: widgets near each other reach toward each other; touching ones fuse.
  const spring = 'cubic-bezier(.34,1.56,.64,1)';
  const css = `
    .glass { transition: left .45s ${spring}, right .45s ${spring}, top .45s ${spring}, bottom .45s ${spring},
             border-radius .45s ${spring}, border-color .3s ease, box-shadow .3s ease; }
    html[data-j-l] .glass { left: 0; border-left-color: transparent; }
    html[data-j-r] .glass { right: 0; border-right-color: transparent; }
    html[data-j-t] .glass { top: 0; border-top-color: transparent; box-shadow: 0 8px 24px rgba(0,0,0,.30); }
    html[data-j-b] .glass { bottom: 0; border-bottom-color: transparent; }
    html[data-sq-tl] .glass { border-top-left-radius: 0; }
    html[data-sq-tr] .glass { border-top-right-radius: 0; }
    html[data-sq-bl] .glass { border-bottom-left-radius: 0; }
    html[data-sq-br] .glass { border-bottom-right-radius: 0; }
    .lb-reach { position: absolute; pointer-events: none; opacity: 0; z-index: 5;
                background: linear-gradient(180deg, rgba(255,255,255,.10), rgba(255,255,255,.03)), rgba(24,26,32,.62);
                border: 1px solid rgba(255,255,255,.14); box-sizing: border-box;
                transition: opacity .18s ease; }`;
  const sides = ['l', 'r', 't', 'b'];
  const blobs = {};
  function setup() {
    if (!document.querySelector('.glass') || document.getElementById('lb-merge-style')) return;
    const style = document.createElement('style');
    style.id = 'lb-merge-style';
    style.textContent = css;
    document.head.appendChild(style);
    for (const s of sides) {
      const b = document.createElement('div');
      b.className = 'lb-reach';
      document.body.appendChild(b);
      blobs[s] = b;
    }
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', setup); else setup();

  window.LiquidBar.on('glass', m => {
    setup();
    const root = document.documentElement;
    for (const s of sides) root.toggleAttribute('data-j-' + s, !!m.joined[s]);
    for (const c of ['tl', 'tr', 'bl', 'br']) root.toggleAttribute('data-sq-' + c, !!m.square[c]);
    const W = innerWidth, H = innerHeight, inset = 8;
    for (const s of sides) {
      const b = blobs[s]; if (!b) continue;
      const r = m.reach[s] || 0, at = m.at[s] || 0;
      if (r < 0.02) { b.style.opacity = 0; continue; }
      // Half-ellipse bulging out of the card edge toward the neighbour (up to the window edge).
      const depth = 2 + (inset - 2) * r, len = 34 + 56 * r;
      b.style.opacity = Math.min(1, r * 1.6);
      if (s === 'l' || s === 'r') {
        Object.assign(b.style, { width: depth + 'px', height: len + 'px', top: Math.max(inset, Math.min(H - inset - len, at - len / 2)) + 'px',
          left: s === 'l' ? (inset - depth) + 'px' : (W - inset) + 'px',
          borderRadius: s === 'l' ? '100% 0 0 100% / 50% 0 0 50%' : '0 100% 100% 0 / 0 50% 50% 0' });
      } else {
        Object.assign(b.style, { height: depth + 'px', width: len + 'px', left: Math.max(inset, Math.min(W - inset - len, at - len / 2)) + 'px',
          top: s === 't' ? (inset - depth) + 'px' : (H - inset) + 'px',
          borderRadius: s === 't' ? '50% 50% 0 0 / 100% 100% 0 0' : '0 0 50% 50% / 0 0 100% 100%' });
      }
    }
  });
})();";
    }

    /// <summary>Window bounds in DIPs.</summary>
    public Rect Bounds => new(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);

    /// <summary>Glide to a new position (used when snapping next to another widget).</summary>
    public void GlideTo(double left, double top)
    {
        var from = new Point(Left, Top);
        var start = DateTime.UtcNow;
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(15) };
        timer.Tick += (_, _) =>
        {
            double t = Math.Min(1, (DateTime.UtcNow - start).TotalMilliseconds / 180);
            double e = 1 - Math.Pow(1 - t, 4); // strong ease-out
            Left = from.X + (left - from.X) * e;
            Top = from.Y + (top - from.Y) * e;
            if (t >= 1) timer.Stop();
        };
        timer.Start();
    }

    /// <summary>Debug: PNG of the widget page.</summary>
    public async Task<byte[]?> CaptureAsync()
    {
        if (_web.CoreWebView2 == null) return null;
        using var ms = new System.IO.MemoryStream();
        await _web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms);
        return ms.ToArray();
    }

    /// <summary>Windows location for widgets that asked for it. WebView2's own geolocation hangs in unpackaged apps.</summary>
    private async Task LocateAsync()
    {
        object reply;
        try
        {
            var access = await Windows.Devices.Geolocation.Geolocator.RequestAccessAsync();
            if (access != Windows.Devices.Geolocation.GeolocationAccessStatus.Allowed) throw new InvalidOperationException("denied");
            var g = new Windows.Devices.Geolocation.Geolocator { DesiredAccuracy = Windows.Devices.Geolocation.PositionAccuracy.Default };
            var pos = await g.GetGeopositionAsync(TimeSpan.FromHours(6), TimeSpan.FromSeconds(10));
            var p = pos.Coordinate.Point.Position;
            reply = new { type = "location", ok = true, lat = Math.Round(p.Latitude, 3), lon = Math.Round(p.Longitude, 3) };
        }
        catch (Exception ex)
        {
            reply = new { type = "location", ok = false, error = ex.Message };
        }
        await Dispatcher.InvokeAsync(() => Post(JsonSerializer.Serialize(reply)));
    }

    public void Post(string json)
    {
        try { _web.CoreWebView2?.PostWebMessageAsJson(json); } catch { }
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!e.Source.StartsWith($"https://{_host}/", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var t)) return;
            switch (t.GetString())
            {
                case "drag":
                    if (_state.Locked) break;
                    Native.ReleaseCapture();
                    Native.SendMessage(_hwnd, Native.WM_NCLBUTTONDOWN, new IntPtr(Native.HTCAPTION), IntPtr.Zero);
                    if (!_state.OnTop) SendToBottom();
                    _manager.OnWidgetDropped(this); // snap + merge with a nearby widget
                    break;
                case "menu":
                    ShowMenu();
                    break;
                case "media":
                    if (Manifest.Wants("media") && root.TryGetProperty("action", out var action))
                    {
                        _ = App.Media.CommandAsync(action.GetString())
                            .ContinueWith(_ => Dispatcher.InvokeAsync(App.PushMediaSoon));
                    }
                    break;
                case "volume":
                    if (Manifest.Wants("media") && root.TryGetProperty("value", out var vol) && vol.TryGetDouble(out var level))
                        AudioVolume.Set((float)Math.Clamp(level, 0, 1));
                    break;
                case "locate":
                    if (Manifest.Wants("location")) _ = LocateAsync();
                    break;
                case "openUrl":
                    if (root.TryGetProperty("url", out var u)) OpenExternal(u.GetString());
                    break;
                case "resize":
                    if (root.TryGetProperty("width", out var w) && root.TryGetProperty("height", out var h) &&
                        w.TryGetDouble(out var wd) && h.TryGetDouble(out var hd))
                    {
                        Width = Math.Clamp(wd, 60, 1600);
                        Height = Math.Clamp(hd, 40, 1200);
                    }
                    break;
            }
        }
        catch { }
    }

    private static void OpenExternal(string? url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    private void ShowMenu()
    {
        var menu = new ContextMenu();
        var onTop = new MenuItem { Header = "Keep on top", IsCheckable = true, IsChecked = _state.OnTop };
        onTop.Click += (_, _) =>
        {
            _state.OnTop = onTop.IsChecked;
            Topmost = _state.OnTop;
            if (!_state.OnTop) SendToBottom();
            SettingsStore.Save();
        };
        var locked = new MenuItem { Header = "Lock position", IsCheckable = true, IsChecked = _state.Locked };
        locked.Click += (_, _) => { _state.Locked = locked.IsChecked; SettingsStore.Save(); };
        var reload = new MenuItem { Header = "Reload" };
        reload.Click += (_, _) => _web.CoreWebView2?.Reload();
        var hide = new MenuItem { Header = "Hide widget" };
        hide.Click += (_, _) => _manager.Hide(Manifest.Id);
        var settings = new MenuItem { Header = "LiquidBar settings…" };
        settings.Click += (_, _) => App.ShowSettings("widgets");

        menu.Items.Add(new MenuItem { Header = Manifest.Name, IsEnabled = false });
        menu.Items.Add(new Separator());
        foreach (var item in new[] { onTop, locked, reload }) menu.Items.Add(item);
        menu.Items.Add(new Separator());
        menu.Items.Add(hide);
        menu.Items.Add(settings);
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _saveTimer.Stop();
        try { _web.Dispose(); } catch { }
        base.OnClosed(e);
    }
}
