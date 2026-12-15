using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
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
