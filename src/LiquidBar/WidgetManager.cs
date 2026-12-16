using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace LiquidBar;

public sealed class WidgetManifest
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public string Author { get; set; } = "";
    public string Description { get; set; } = "";
    public string Entry { get; set; } = "index.html";
    public int Width { get; set; } = 240;
    public int Height { get; set; } = 140;
    public string[] Permissions { get; set; } = Array.Empty<string>();

    public string Folder { get; set; } = "";

    public bool Wants(string permission) => Permissions.Contains(permission, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Widget packs live in %LOCALAPPDATA%\LiquidBar\widgets\&lt;id&gt;. A pack is a folder
/// (or .zip of one) with widget.json plus its HTML/CSS/JS.
/// </summary>
public sealed class WidgetManager
{
    private static readonly Regex IdPattern = new("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static string UserDir { get; } = Path.Combine(SettingsStore.LocalDir, "widgets");
    public static string BundledDir { get; } = Path.Combine(AppContext.BaseDirectory, "widgets");

    private readonly Dictionary<string, WidgetWindow> _windows = new();
    private CoreWebView2Environment? _env;

    public event Action? Changed;

    public static WidgetManifest? ReadManifest(string folder)
    {
        try
        {
            var path = Path.Combine(folder, "widget.json");
            if (!File.Exists(path)) return null;
            var m = JsonSerializer.Deserialize<WidgetManifest>(File.ReadAllText(path), JsonOptions);
            if (m == null || !IdPattern.IsMatch(m.Id)) return null;
            if (string.IsNullOrWhiteSpace(m.Name)) m.Name = m.Id;
            m.Width = Math.Clamp(m.Width, 60, 1600);
            m.Height = Math.Clamp(m.Height, 40, 1200);
            var entry = Path.GetFullPath(Path.Combine(folder, m.Entry));
            if (!entry.StartsWith(Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase) || !File.Exists(entry))
                return null;
            m.Folder = folder;
            return m;
        }
        catch
        {
            return null;
        }
    }

    private static List<WidgetManifest> Scan(string dir)
    {
        if (!Directory.Exists(dir)) return new();
        return Directory.GetDirectories(dir)
            .Select(ReadManifest)
            .Where(m => m != null)
            .Cast<WidgetManifest>()
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public List<WidgetManifest> Installed() => Scan(UserDir);

    /// <summary>Bundled packs that are not installed (the gallery).</summary>
    public List<WidgetManifest> Gallery()
    {
        var installed = Installed().Select(m => m.Id).ToHashSet();
        return Scan(BundledDir).Where(m => !installed.Contains(m.Id)).ToList();
    }

    /// <summary>First run: install every bundled pack. Later runs: upgrade installed bundled packs.</summary>
    public void SyncBundled(bool firstRun)
    {
        var installed = Installed().ToDictionary(m => m.Id);
        foreach (var pack in Scan(BundledDir))
        {
            bool upgrade = installed.TryGetValue(pack.Id, out var current) && IsNewer(pack.Version, current.Version);
            if (firstRun && !installed.ContainsKey(pack.Id) || upgrade)
                CopyPack(pack.Folder, pack.Id);
        }
    }

    public void InstallFromGallery(string id)
    {
        var pack = Scan(BundledDir).FirstOrDefault(m => m.Id == id);
        if (pack == null) return;
        CopyPack(pack.Folder, pack.Id);
        Changed?.Invoke();
    }

    /// <summary>Installs a .zip widget pack. Returns the manifest or throws with a readable message.</summary>
    public WidgetManifest InstallZip(string zipPath)
    {
        var temp = Path.Combine(Path.GetTempPath(), "LiquidBar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var root = Path.GetFullPath(temp) + Path.DirectorySeparatorChar;
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                if (zip.Entries.Count > 2000) throw new InvalidDataException("Widget pack has too many files.");
                long total = 0;
                foreach (var e in zip.Entries)
                {
                    total += e.Length;
                    if (total > 200L * 1024 * 1024) throw new InvalidDataException("Widget pack is too large (200 MB max).");
                    var dest = Path.GetFullPath(Path.Combine(temp, e.FullName));
                    // Zip-slip guard: every entry must land inside the temp folder.
                    if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Unsafe path in widget pack: {e.FullName}");
                    if (e.FullName.EndsWith('/') || e.FullName.EndsWith('\\'))
                    {
                        Directory.CreateDirectory(dest);
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    e.ExtractToFile(dest, true);
                }
            }

            // widget.json may sit at the zip root or inside one top-level folder.
            string packDir = temp;
            if (!File.Exists(Path.Combine(packDir, "widget.json")))
            {
                var dirs = Directory.GetDirectories(temp);
                if (dirs.Length == 1 && File.Exists(Path.Combine(dirs[0], "widget.json"))) packDir = dirs[0];
            }

            var manifest = ReadManifest(packDir)
                ?? throw new InvalidDataException("No valid widget.json found. It needs an \"id\" (lowercase letters, numbers, . _ -) and an existing \"entry\" file.");
            CopyPack(packDir, manifest.Id);
            Changed?.Invoke();
            return ReadManifest(Path.Combine(UserDir, manifest.Id))!;
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    public void Remove(string id)
    {
        Hide(id);
        var dir = Path.Combine(UserDir, id);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        SettingsStore.Current.Widgets.Remove(id);
        SettingsStore.Save();
        Changed?.Invoke();
    }

    private void CopyPack(string source, string id)
    {
        bool wasOpen = _windows.ContainsKey(id);
        if (wasOpen) CloseWindow(id);
        var dest = Path.Combine(UserDir, id);
        if (Directory.Exists(dest)) Directory.Delete(dest, true);
        CopyDir(source, dest);
        if (wasOpen) _ = ShowAsync(id);
    }

    private static void CopyDir(string src, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(src)) File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), true);
        foreach (var dir in Directory.GetDirectories(src)) CopyDir(dir, Path.Combine(dest, Path.GetFileName(dir)));
    }

    private static bool IsNewer(string a, string b) =>
        Version.TryParse(a, out var va) && Version.TryParse(b, out var vb) && va > vb;

    // ---------- running widgets ----------

    public async Task<CoreWebView2Environment> EnvironmentAsync()
    {
        if (_env != null) return _env;
        var options = new CoreWebView2EnvironmentOptions("--disable-features=msSmartScreenProtection");
        _env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(SettingsStore.LocalDir, "WebView2"), options);
        return _env;
    }

    public bool IsShown(string id) => _windows.ContainsKey(id);

    public void RestoreEnabled()
    {
        foreach (var m in Installed())
            if (SettingsStore.Current.WidgetStateFor(m.Id).Enabled) _ = ShowAsync(m.Id);
    }

    public async Task ShowAsync(string id)
    {
        if (_windows.ContainsKey(id)) return;
        var manifest = ReadManifest(Path.Combine(UserDir, id));
        if (manifest == null) return;
        var state = SettingsStore.Current.WidgetStateFor(id);
        state.Enabled = true;
        SettingsStore.Save();

        var window = new WidgetWindow(manifest, state, this, _windows.Count);
        _windows[id] = window;
        window.Closed += (_, _) => _windows.Remove(id);
        window.Show();
        await window.InitializeAsync();
        _glassState.Clear(); // resend merge state once the page is listening
        await System.Threading.Tasks.Task.Delay(600);
        UpdateMerge();
        Changed?.Invoke();
    }

    public void Hide(string id)
    {
        SettingsStore.Current.WidgetStateFor(id).Enabled = false;
        SettingsStore.Save();
        CloseWindow(id);
        Changed?.Invoke();
    }

    private void CloseWindow(string id)
    {
        if (_windows.Remove(id, out var w)) w.Close();
    }

    // ---------- liquid merge between widgets ----------

    private const double ReachDistance = 40;  // window gap (DIP) where edges start reaching
    private const double SnapDistance = 14;   // window gap (DIP) that snaps on drop
    private const double MinOverlap = 30;     // shared edge length needed to interact
    private readonly Dictionary<WidgetWindow, string> _glassState = new();

    private sealed class Join
    {
        public readonly Dictionary<string, bool> Joined = new() { ["l"] = false, ["r"] = false, ["t"] = false, ["b"] = false };
        public readonly Dictionary<string, double> Reach = new() { ["l"] = 0, ["r"] = 0, ["t"] = 0, ["b"] = 0 };
        public readonly Dictionary<string, double> At = new() { ["l"] = 0, ["r"] = 0, ["t"] = 0, ["b"] = 0 };
        public readonly Dictionary<string, bool> Square = new() { ["tl"] = false, ["tr"] = false, ["bl"] = false, ["br"] = false };
    }

    public void OnWidgetMoved() => UpdateMerge();

    /// <summary>On drop, a widget close to another snaps flush against it so the two fuse.</summary>
    internal void OnWidgetDropped(WidgetWindow w)
    {
        var a = w.Bounds;
        double bestGap = double.MaxValue;
        Point? target = null;
        foreach (var v in _windows.Values)
        {
            if (v == w || !v.IsVisible) continue;
            var b = v.Bounds;
            double ovY = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
            double ovX = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
            // Align tops/lefts when they are nearly level, so the pair reads as one slab.
            double alignTop = Math.Abs(a.Top - b.Top) < 24 ? b.Top : a.Top;
            double alignLeft = Math.Abs(a.Left - b.Left) < 24 ? b.Left : a.Left;
            void Consider(double gap, Point p)
            {
                if (Math.Abs(gap) <= SnapDistance && Math.Abs(gap) < bestGap) { bestGap = Math.Abs(gap); target = p; }
            }
            if (ovY > MinOverlap)
            {
                Consider(b.Left - a.Right, new Point(b.Left - a.Width, alignTop));   // a left of b
                Consider(a.Left - b.Right, new Point(b.Right, alignTop));            // a right of b
            }
            if (ovX > MinOverlap)
            {
                Consider(b.Top - a.Bottom, new Point(alignLeft, b.Top - a.Height));  // a above b
                Consider(a.Top - b.Bottom, new Point(alignLeft, b.Bottom));          // a below b
            }
        }
        if (target is Point t && (Math.Abs(t.X - a.Left) > 0.5 || Math.Abs(t.Y - a.Top) > 0.5)) w.GlideTo(t.X, t.Y);
        UpdateMerge();
    }

    public void UpdateMerge()
    {
        var wins = _windows.Values.Where(x => x.IsVisible).ToList();
        foreach (var w in wins)
        {
            var j = new Join();
            var a = w.Bounds;
            foreach (var v in wins)
            {
                if (v == w) continue;
                var b = v.Bounds;
                double ovY = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
                if (ovY > MinOverlap)
                {
                    double midY = (Math.Max(a.Top, b.Top) + Math.Min(a.Bottom, b.Bottom)) / 2 - a.Top;
                    Relate(j, "r", b.Left - a.Right, midY, b.Top <= a.Top + 24, b.Bottom >= a.Bottom - 24, "tr", "br");
                    Relate(j, "l", a.Left - b.Right, midY, b.Top <= a.Top + 24, b.Bottom >= a.Bottom - 24, "tl", "bl");
                }
                double ovX = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
                if (ovX > MinOverlap)
                {
                    double midX = (Math.Max(a.Left, b.Left) + Math.Min(a.Right, b.Right)) / 2 - a.Left;
                    Relate(j, "b", b.Top - a.Bottom, midX, b.Left <= a.Left + 24, b.Right >= a.Right - 24, "bl", "br");
                    Relate(j, "t", a.Top - b.Bottom, midX, b.Left <= a.Left + 24, b.Right >= a.Right - 24, "tl", "tr");
                }
            }

            string json = JsonSerializer.Serialize(new
            {
                type = "glass",
                joined = j.Joined,
                reach = j.Reach.ToDictionary(k => k.Key, k => Math.Round(k.Value, 2)),
                at = j.At.ToDictionary(k => k.Key, k => Math.Round(k.Value)),
                square = j.Square,
            });
            if (!_glassState.TryGetValue(w, out var prev) || prev != json)
            {
                _glassState[w] = json;
                w.Post(json);
            }
        }
        foreach (var gone in _glassState.Keys.Where(k => !wins.Contains(k)).ToList()) _glassState.Remove(gone);
    }

    private static void Relate(Join j, string side, double gap, double at, bool coversFirst, bool coversSecond, string firstCorner, string secondCorner)
    {
        if (gap < -2 || gap > ReachDistance) return;
        if (Math.Abs(gap) <= 1.5)
        {
            j.Joined[side] = true;
            j.Reach[side] = 0;
            if (coversFirst) j.Square[firstCorner] = true;
            if (coversSecond) j.Square[secondCorner] = true;
            return;
        }
        if (j.Joined[side]) return;
        double reach = 1 - gap / ReachDistance;
        if (reach > j.Reach[side])
        {
            j.Reach[side] = reach;
            j.At[side] = at;
        }
    }

    /// <summary>Debug only: install, show and capture the given widgets, then put things back.</summary>
    public async Task DebugWidgetShotsAsync(string folder, string[] ids)
    {
        System.IO.Directory.CreateDirectory(folder);
        foreach (var id in ids)
        {
            bool wasInstalled = Installed().Any(m => m.Id == id);
            bool wasShown = _windows.ContainsKey(id);
            if (!wasInstalled) InstallFromGallery(id);
            if (!wasShown) await ShowAsync(id);
            await Task.Delay(3500); // let the animation develop
            if (_windows.TryGetValue(id, out var w))
            {
                var png = await w.CaptureAsync();
                if (png != null)
                {
                    var b = w.Bounds;
                    var v = new System.Windows.Media.DrawingVisual();
                    using (var dc = v.RenderOpen())
                    {
                        dc.DrawRectangle(new System.Windows.Media.LinearGradientBrush(
                            System.Windows.Media.Color.FromRgb(0x2A, 0x4E, 0x9E), System.Windows.Media.Color.FromRgb(0xC2, 0x6A, 0x8A), 30), null, new Rect(0, 0, b.Width, b.Height));
                        var img = new System.Windows.Media.Imaging.BitmapImage();
                        img.BeginInit(); img.StreamSource = new System.IO.MemoryStream(png); img.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; img.EndInit();
                        dc.DrawImage(img, new Rect(0, 0, b.Width, b.Height));
                    }
                    var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)b.Width * 2, (int)b.Height * 2, 192, 192, System.Windows.Media.PixelFormats.Pbgra32);
                    bmp.Render(v);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                    using var fs = System.IO.File.Create(System.IO.Path.Combine(folder, id + ".png"));
                    enc.Save(fs);
                }
            }
            if (!wasShown) Hide(id);
            if (!wasInstalled) Remove(id);
        }
    }

    /// <summary>Debug only: render clock + weather apart, reaching, and merged.</summary>
    public async Task DebugMergeAsync(string folder)
    {
        System.IO.Directory.CreateDirectory(folder);
        foreach (var id in new[] { "clock", "weather" })
            if (!_windows.ContainsKey(id)) await ShowAsync(id);
        await Task.Delay(2500);
        var clock = _windows["clock"];
        var weather = _windows["weather"];

        async Task Shot(string name, double gap)
        {
            clock.Left = 300; clock.Top = 300;
            weather.Left = 300 + clock.Bounds.Width + gap; weather.Top = 300;
            UpdateMerge();
            await Task.Delay(1200);
            var a = await clock.CaptureAsync();
            var b = await weather.CaptureAsync();
            if (a == null || b == null) return;
            double w = clock.Bounds.Width + gap + weather.Bounds.Width + 80, h = Math.Max(clock.Bounds.Height, weather.Bounds.Height) + 80;
            var v = new System.Windows.Media.DrawingVisual();
            using (var dc = v.RenderOpen())
            {
                dc.DrawRectangle(new System.Windows.Media.LinearGradientBrush(
                    System.Windows.Media.Color.FromRgb(0x2A, 0x4E, 0x9E), System.Windows.Media.Color.FromRgb(0xC2, 0x6A, 0x8A), 20), null, new Rect(0, 0, w, h));
                BitmapLoad(dc, a, new Rect(40, 40, clock.Bounds.Width, clock.Bounds.Height));
                BitmapLoad(dc, b, new Rect(40 + clock.Bounds.Width + gap, 40, weather.Bounds.Width, weather.Bounds.Height));
            }
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(w * 2), (int)(h * 2), 192, 192, System.Windows.Media.PixelFormats.Pbgra32);
            bmp.Render(v);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var fs = System.IO.File.Create(System.IO.Path.Combine(folder, name + ".png"));
            enc.Save(fs);
        }

        static void BitmapLoad(System.Windows.Media.DrawingContext dc, byte[] png, Rect at)
        {
            var img = new System.Windows.Media.Imaging.BitmapImage();
            img.BeginInit();
            img.StreamSource = new System.IO.MemoryStream(png);
            img.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            img.EndInit();
            dc.DrawImage(img, at);
        }

        await Shot("1-apart", 120);
        await Shot("2-reaching", 10);
        await Shot("3-merged", 0);
    }

    /// <summary>The Material setting as widgets see it: html[data-material] = glass | chrome | cloud.</summary>
    public static string Material { get; private set; } = "glass";

    public void SetMaterial(PullLook look)
    {
        string m = look switch { PullLook.Chrome => "chrome", PullLook.Cloud => "cloud", _ => "glass" };
        if (m == Material) return;
        Material = m;
        string json = JsonSerializer.Serialize(new { type = "theme", accent = Accent, material = m });
        foreach (var w in _windows.Values) w.Post(json);
    }

    private System.Windows.Threading.DispatcherTimer? _audioTimer;

    /// <summary>Live output level for widgets that ask for "audio" (about 30 times a second).</summary>
    public void StartAudio()
    {
        if (_audioTimer != null) return;
        _audioTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _audioTimer.Tick += (_, _) =>
        {
            if (!AnyWants("audio")) return;
            AudioVolume.TryGetPeaks(out var l, out var r);
            Broadcast("audio", JsonSerializer.Serialize(new { type = "audio", l = Math.Round(l, 3), r = Math.Round(r, 3) }));
        };
        _audioTimer.Start();
    }

    /// <summary>Accent colour shared with every widget as the CSS variable --lb-accent.</summary>
    public static string Accent { get; private set; } = "#9CC3FF";

    /// <summary>Tie widgets to the taskbar: pass the taskbar tint; it is lifted so it stays readable on dark glass.</summary>
    public void SetAccent(string tintHex)
    {
        string hex = ReadableAccent(tintHex);
        if (hex == Accent) return;
        Accent = hex;
        string json = JsonSerializer.Serialize(new { type = "theme", accent = hex });
        foreach (var w in _windows.Values) w.Post(json);
    }

    private static string ReadableAccent(string hex)
    {
        try
        {
            var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            if (max - min < 0.08) return "#9CC3FF";          // grey/black/white tint: keep the default ice blue
            double lum = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            double lift = lum < 0.45 ? (0.45 - lum) / 0.55 * 0.8 : 0;   // blend toward white when dark
            byte L(double v) => (byte)Math.Round(255 * (v + (1 - v) * lift));
            return $"#{L(r):X2}{L(g):X2}{L(b):X2}";
        }
        catch { return "#9CC3FF"; }
    }

    private System.Windows.Threading.DispatcherTimer? _desktopTimer;
    private bool _desktopFront;

    /// <summary>Watch for the desktop coming to the front (Win+D, Show desktop) so widgets show on it.</summary>
    public void WatchDesktop()
    {
        if (_desktopTimer != null) return;
        _desktopTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _desktopTimer.Tick += (_, _) =>
        {
            var fg = Native.GetForegroundWindow();
            string cls = fg == IntPtr.Zero ? "" : Native.ClassOf(fg);
            bool desktop = cls is "Progman" or "WorkerW";
            if (desktop == _desktopFront) return;
            _desktopFront = desktop;
            foreach (var w in _windows.Values) w.SetOverDesktop(desktop);
        };
        _desktopTimer.Start();
    }

    public bool AnyWants(string permission) => _windows.Values.Any(w => w.Manifest.Wants(permission));

    public void Broadcast(string permission, string json)
    {
        foreach (var w in _windows.Values)
            if (w.Manifest.Wants(permission)) w.Post(json);
    }

    public void CloseAll()
    {
        foreach (var w in _windows.Values.ToList()) w.Close();
        _windows.Clear();
    }
}
