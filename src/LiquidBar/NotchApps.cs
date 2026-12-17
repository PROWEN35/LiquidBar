using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace LiquidBar;

/// <summary>Island tab: your pinned taskbar apps as a launcher grid.</summary>
internal sealed class NotchApps
{
    private const int PerRow = 6;
    private readonly WrapPanel _wrap = new();
    private List<string> _apps = new();

    public NotchPage Page { get; }

    public NotchApps()
    {
        var view = new StackPanel();
        view.Children.Add(new TextBlock { Text = "Pinned apps", FontSize = 12.5, Opacity = 0.85, FontWeight = FontWeights.SemiBold, FontFamily = NotchUi.Display, Margin = new Thickness(2, 0, 0, 6) });
        view.Children.Add(_wrap);
        Page = new NotchPage
        {
            Glyph = "", Name = "Apps", View = view,
            Height = () => 30 + Math.Max(1, (int)Math.Ceiling(_apps.Count / (double)PerRow)) * 78,
            Shown = Load,
        };
        Load();
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, IntPtr[]? large, IntPtr[]? small, uint count);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);

    /// <summary>The app's own icon for a shortcut, without the shortcut arrow.</summary>
    private static System.Windows.Media.ImageSource? AppIcon(string lnk)
    {
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            dynamic link = shell.CreateShortcut(lnk);
            string location = link.IconLocation ?? "", target = link.TargetPath ?? "";
            string file = location; int index = 0;
            int comma = location.LastIndexOf(',');
            if (comma > 0 && int.TryParse(location[(comma + 1)..], out var i)) { file = location[..comma]; index = i; }
            file = Environment.ExpandEnvironmentVariables(file);
            if (File.Exists(file))
            {
                var large = new IntPtr[1];
                if (ExtractIconEx(file, index, large, null, 1) > 0 && large[0] != IntPtr.Zero)
                {
                    var src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(large[0], Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                    DestroyIcon(large[0]);
                    src.Freeze();
                    return src;
                }
            }
            if (File.Exists(target) || Directory.Exists(target)) return NotchShelf.ShellIcon(target);
        }
        catch { }
        return NotchShelf.ShellIcon(lnk);
    }

    private static string PinnedDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

    private void Load()
    {
        List<string> apps;
        try { apps = Directory.Exists(PinnedDir) ? Directory.GetFiles(PinnedDir, "*.lnk").OrderBy(f => f).Take(18).ToList() : new(); }
        catch { apps = new(); }
        if (apps.SequenceEqual(_apps) && _wrap.Children.Count > 0) return;
        _apps = apps;
        _wrap.Children.Clear();
        if (apps.Count == 0)
        {
            _wrap.Children.Add(new TextBlock { Text = "Pin apps to the taskbar and they show up here", Opacity = 0.6, FontSize = 12.5, Margin = new Thickness(4, 10, 0, 0) });
            return;
        }
        foreach (var lnk in apps)
        {
            var col = new StackPanel { Width = 58 };
            col.Children.Add(new Image { Source = AppIcon(lnk), Width = 32, Height = 32, Margin = new Thickness(0, 7, 0, 4) });
            var name = NotchUi.Label(Path.GetFileNameWithoutExtension(lnk), 10.5, 0.85);
            name.HorizontalAlignment = HorizontalAlignment.Center;
            name.MaxWidth = 56;
            col.Children.Add(name);
            var path = lnk;
            var tile = NotchUi.Tile(col, () =>
            {
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch (Exception ex) { App.Log(ex); }
            }, 12, new Thickness(2, 0, 2, 6));
            tile.Margin = new Thickness(0, 0, 6, 6);
            tile.ToolTip = Path.GetFileNameWithoutExtension(lnk);
            _wrap.Children.Add(tile);
        }
    }
}
