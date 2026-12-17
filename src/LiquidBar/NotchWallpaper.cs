using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LiquidBar;

/// <summary>
/// Island tab: drives Wallpaper Engine (if it is running) through its command line. Shows the
/// current wallpaper, play / pause, mute, next and desktop icons, plus a gallery of installed
/// wallpapers to switch to with one click.
/// </summary>
internal sealed class NotchWallpaper
{
    private sealed record Paper(string Title, string Project, string? Preview);

    private const int Columns = 6;
    private readonly StackPanel _view = new();
    private readonly Border _current = new() { Width = 72, Height = 46, CornerRadius = new CornerRadius(9), Background = NotchUi.Dim(0x18), Margin = new Thickness(0, 0, 12, 0) };
    private readonly TextBlock _title = NotchUi.Label("", 14.5, 1, bold: true);
    private readonly TextBlock _sub = NotchUi.Label("", 11.5, 0.65);
    private readonly TextBlock _playGlyph = NotchUi.Glyph("", 13), _muteGlyph = NotchUi.Glyph("", 13), _iconsGlyph = NotchUi.Glyph("", 13);
    private readonly WrapPanel _gallery = new();
    private readonly StackPanel _controls = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private List<Paper> _papers = new();
    private string? _exe, _root;
    private bool _paused, _muted, _iconsHidden, _loaded;
    private static readonly Dictionary<string, ImageSource?> Thumbs = new(StringComparer.OrdinalIgnoreCase);

    public NotchPage Page { get; }

    public NotchWallpaper()
    {
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(_current, Dock.Left);
        head.Children.Add(_current);
        _controls.Children.Add(Control(_playGlyph, "Pause or play", () => { _paused = !_paused; Run(_paused ? "-control pause" : "-control play"); Sync(); }));
        _controls.Children.Add(Control(_muteGlyph, "Mute or unmute", () => { _muted = !_muted; Run(_muted ? "-control mute" : "-control unmute"); Sync(); }));
        _controls.Children.Add(Control(_iconsGlyph, "Show or hide desktop icons", () => { _iconsHidden = !_iconsHidden; Run(_iconsHidden ? "-control hideIcons" : "-control showIcons"); Sync(); }));
        _controls.Children.Add(Control(NotchUi.Glyph("", 13), "Next wallpaper in the playlist", () => { Run("-control nextWallpaper"); RefreshSoon(); }));
        DockPanel.SetDock(_controls, Dock.Right);
        head.Children.Add(_controls);
        var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        meta.Children.Add(_title);
        meta.Children.Add(_sub);
        head.Children.Add(meta);
        _view.Children.Add(head);
        _view.Children.Add(_gallery);

        Page = new NotchPage
        {
            Glyph = "", Name = "Wallpaper", View = _view, Width = 500,
            Height = () => 64 + (_papers.Count == 0 ? 24 : Math.Min(2, (int)Math.Ceiling(_papers.Count / (double)Columns)) * 56),
            Shown = Load,
        };
        Sync();
    }

    private static Border Control(TextBlock glyph, string tip, Action onClick)
    {
        var b = NotchUi.IconButton(glyph, 32, onClick, filled: true);
        b.ToolTip = tip;
        return b;
    }

    private void Sync()
    {
        _playGlyph.Text = _paused ? "" : "";
        _muteGlyph.Text = _muted ? "" : "";
        _iconsGlyph.Opacity = _iconsHidden ? 0.5 : 1;
    }

    private void Load()
    {
        _exe = FindEngine();
        _controls.IsEnabled = _exe != null;
        _controls.Opacity = _exe != null ? 1 : 0.4;
        if (_exe == null)
        {
            _title.Text = "Wallpaper Engine is not running";
            _sub.Text = "Start it to switch and control wallpapers here";
            _gallery.Children.Clear();
            _papers = new();
            return;
        }
        _root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(_exe)!, "..", ".."));   // ...\steamapps
        _iconsHidden = !IconsVisible();
        Sync();
        ShowCurrent();
        if (_loaded) return;
        _loaded = true;
        var root = _root;
        var engineDir = Path.GetDirectoryName(_exe)!;
        Task.Run(() => Scan(root, engineDir)).ContinueWith(t =>
        {
            if (t.Result == null) return;
            _papers = t.Result;
            BuildGallery();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void RefreshSoon() => Task.Delay(900).ContinueWith(_ => ShowCurrent(), TaskScheduler.FromCurrentSynchronizationContext());

    /// <summary>The wallpaper on the main screen, from Wallpaper Engine's config.json.</summary>
    private void ShowCurrent()
    {
        if (_exe == null) return;
        try
        {
            var config = Path.Combine(Path.GetDirectoryName(_exe)!, "config.json");
            using var doc = JsonDocument.Parse(File.ReadAllText(config));
            string? file = null;
            foreach (var user in doc.RootElement.EnumerateObject())
            {
                if (user.Value.ValueKind != JsonValueKind.Object || !user.Value.TryGetProperty("general", out var g)) continue;
                if (!g.TryGetProperty("wallpaperconfig", out var wc) || !wc.TryGetProperty("selectedwallpapers", out var sel)) continue;
                foreach (var mon in sel.EnumerateObject())
                    if (mon.Value.TryGetProperty("file", out var f)) { file = f.GetString(); break; }
                if (file != null) break;
            }
            if (file == null) { _title.Text = "No wallpaper"; _sub.Text = ""; return; }
            var dir = Path.GetDirectoryName(file.Replace('/', '\\'))!;
            var paper = Read(dir);
            _title.Text = paper?.Title ?? Path.GetFileName(dir);
            _sub.Text = "Wallpaper Engine";
            _current.Background = paper?.Preview is string pv && Thumb(pv) is ImageSource img
                ? new ImageBrush(img) { Stretch = Stretch.UniformToFill } : NotchUi.Dim(0x18);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    private static List<Paper>? Scan(string steamapps, string engineDir)
    {
        var dirs = new List<string>();
        try
        {
            var workshop = Path.Combine(steamapps, "workshop", "content", "431960");
            if (Directory.Exists(workshop)) dirs.AddRange(Directory.GetDirectories(workshop).OrderByDescending(Directory.GetLastWriteTimeUtc));
            var mine = Path.Combine(engineDir, "projects", "myprojects");
            if (Directory.Exists(mine)) dirs.AddRange(Directory.GetDirectories(mine));
        }
        catch { return null; }
        var list = new List<Paper>();
        foreach (var d in dirs)
        {
            var p = Read(d);
            if (p != null) list.Add(p);
            if (list.Count >= Columns * 2) break;
        }
        return list;
    }

    private static Paper? Read(string dir)
    {
        try
        {
            var project = Path.Combine(dir, "project.json");
            if (!File.Exists(project)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(project));
            var r = doc.RootElement;
            string title = r.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            string? preview = r.TryGetProperty("preview", out var pv) ? pv.GetString() : null;
            preview = preview != null && File.Exists(Path.Combine(dir, preview)) ? Path.Combine(dir, preview) : null;
            return new Paper(string.IsNullOrWhiteSpace(title) ? Path.GetFileName(dir) : title.Trim(), project, preview);
        }
        catch { return null; }
    }

    private void BuildGallery()
    {
        _gallery.Children.Clear();
        if (_papers.Count == 0)
        {
            _gallery.Children.Add(new TextBlock { Text = "No wallpapers found", Opacity = 0.6, FontSize = 12.5, Margin = new Thickness(4, 4, 0, 0) });
            return;
        }
        foreach (var paper in _papers.Take(Columns * 2))
        {
            var thumb = new Border
            {
                Width = 60, Height = 50, CornerRadius = new CornerRadius(9), Margin = new Thickness(0, 0, 6, 6),
                Background = paper.Preview is string pv && Thumb(pv) is ImageSource img ? new ImageBrush(img) { Stretch = Stretch.UniformToFill } : NotchUi.Dim(0x18),
                BorderBrush = NotchUi.Dim(0x22), BorderThickness = new Thickness(1), ToolTip = paper.Title, Cursor = System.Windows.Input.Cursors.Hand,
                RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1),
            };
            thumb.MouseEnter += (_, _) => { thumb.BorderBrush = Brushes.White; ((ScaleTransform)thumb.RenderTransform).ScaleX = ((ScaleTransform)thumb.RenderTransform).ScaleY = 1.05; };
            thumb.MouseLeave += (_, _) => { thumb.BorderBrush = NotchUi.Dim(0x22); ((ScaleTransform)thumb.RenderTransform).ScaleX = ((ScaleTransform)thumb.RenderTransform).ScaleY = 1; };
            thumb.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                // Without a monitor number Wallpaper Engine changes just one screen: do them all.
                int screens = System.Windows.Forms.Screen.AllScreens.Length;
                Run(Enumerable.Range(0, screens).Select(i => $"-control openWallpaper -file \"{paper.Project}\" -monitor {i}").ToArray());
                RefreshSoon();
            };
            _gallery.Children.Add(thumb);
        }
    }

    private static ImageSource? Thumb(string path)
    {
        if (Thumbs.TryGetValue(path, out var known)) return known;
        ImageSource? img = null;
        try
        {
            var b = new BitmapImage();
            b.BeginInit();
            b.CacheOption = BitmapCacheOption.OnLoad;
            b.UriSource = new Uri(path);
            b.DecodePixelWidth = 144;
            b.EndInit();
            b.Freeze();
            img = b;
        }
        catch { }
        Thumbs[path] = img;
        return img;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? title);

    /// <summary>Whether the desktop icon list is showing (it lives under Progman or a WorkerW).</summary>
    private static bool IconsVisible()
    {
        var view = FindWindowEx(Native.FindWindow("Progman", null), IntPtr.Zero, "SHELLDLL_DefView", null);
        for (var w = IntPtr.Zero; view == IntPtr.Zero && (w = FindWindowEx(IntPtr.Zero, w, "WorkerW", null)) != IntPtr.Zero;)
            view = FindWindowEx(w, IntPtr.Zero, "SHELLDLL_DefView", null);
        var list = view == IntPtr.Zero ? IntPtr.Zero : FindWindowEx(view, IntPtr.Zero, "SysListView32", null);
        return list == IntPtr.Zero || Native.IsWindowVisible(list);
    }

    private static string? FindEngine()
    {
        foreach (var name in new[] { "wallpaper64", "wallpaper32" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try { var path = p.MainModule?.FileName; if (path != null) return path; } catch { }
                finally { p.Dispose(); }
            }
        }
        return null;
    }

    /// <summary>Runs Wallpaper Engine commands one after another, off the UI thread.</summary>
    private void Run(params string[] commands)
    {
        var exe = _exe;
        if (exe == null) return;
        Task.Run(() =>
        {
            foreach (var args in commands)
            {
                try
                {
                    using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true });
                    p?.WaitForExit(5000);
                }
                catch (Exception ex) { App.Log(ex); }
            }
        });
    }
}
