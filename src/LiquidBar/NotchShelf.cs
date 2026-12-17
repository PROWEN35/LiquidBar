using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LiquidBar;

/// <summary>
/// Island tab: a shelf to park files on. Drag files to the top of the screen and drop them on
/// the island; drag them back out to any folder or app later. Only the paths are remembered.
/// </summary>
internal sealed class NotchShelf
{
    private readonly List<string> _files = new();
    private readonly WrapPanel _wrap = new();
    private readonly StackPanel _view = new();
    private readonly TextBlock _hint = new() { Text = "Drop files here to keep them handy", Opacity = 0.6, FontSize = 12.5, Margin = new Thickness(4, 14, 0, 0) };
    private Point _press;
    private string? _pressed;

    public NotchPage Page { get; }

    public NotchShelf()
    {
        var head = new DockPanel { Margin = new Thickness(2, 0, 0, 6) };
        var clear = NotchUi.Tile(NotchUi.Label("Clear", 11.5, 0.85), () => { _files.Clear(); Render(); }, 9, new Thickness(10, 3, 10, 3));
        DockPanel.SetDock(clear, Dock.Right);
        head.Children.Add(clear);
        head.Children.Add(NotchUi.Label("Shelf", 12.5, 0.85, bold: true));
        _view.Children.Add(head);
        _view.Children.Add(_wrap);
        Render();
        Page = new NotchPage
        {
            Glyph = "", Name = "Shelf", View = _view,
            Height = () => 30 + Math.Max(1, (int)Math.Ceiling(_files.Count / 5.0)) * 82,
        };
    }

    public static bool HasFiles(IDataObject data) => data.GetDataPresent(DataFormats.FileDrop);

    public void Drop(IDataObject data)
    {
        if (data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        foreach (var p in paths)
            if (!_files.Contains(p, StringComparer.OrdinalIgnoreCase)) _files.Add(p);
        if (_files.Count > 15) _files.RemoveRange(0, _files.Count - 15);
        Render();
    }

    private void Render()
    {
        _wrap.Children.Clear();
        _files.RemoveAll(f => !File.Exists(f) && !Directory.Exists(f));
        if (_files.Count == 0) { _wrap.Children.Add(_hint); return; }
        foreach (var path in _files) _wrap.Children.Add(Chip(path));
    }

    private UIElement Chip(string path)
    {
        var col = new StackPanel { Width = 70 };
        col.Children.Add(new Image { Source = ShellIcon(path), Width = 32, Height = 32, Margin = new Thickness(0, 6, 0, 4) });
        var name = NotchUi.Label(System.IO.Path.GetFileName(path.TrimEnd('\\')), 11, 0.9);
        name.TextAlignment = TextAlignment.Center;
        name.HorizontalAlignment = HorizontalAlignment.Center;
        name.MaxWidth = 64;
        col.Children.Add(name);
        var tile = NotchUi.Tile(col, null, 12, new Thickness(2, 0, 2, 6));
        tile.Margin = new Thickness(0, 0, 6, 6);
        tile.Cursor = Cursors.Hand;
        tile.ToolTip = path;
        tile.MouseEnter += (_, _) => tile.Background = NotchUi.Dim(0x26);
        tile.MouseLeave += (_, _) => tile.Background = NotchUi.Dim(0x14);
        tile.MouseLeftButtonDown += (_, e) => { _press = e.GetPosition(null); _pressed = path; e.Handled = true; };
        tile.MouseMove += (_, e) =>
        {
            if (_pressed != path || e.LeftButton != MouseButtonState.Pressed) return;
            var d = e.GetPosition(null) - _press;
            if (Math.Abs(d.X) < 5 && Math.Abs(d.Y) < 5) return;
            _pressed = null;
            var result = DragDrop.DoDragDrop(tile, new DataObject(DataFormats.FileDrop, new[] { path }), DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
            if (result == DragDropEffects.Move) { _files.Remove(path); Render(); }
        };
        tile.MouseLeftButtonUp += (_, e) =>
        {
            if (_pressed != path) return;
            _pressed = null;
            e.Handled = true;
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch (Exception ex) { App.Log(ex); }
        };
        tile.MouseRightButtonUp += (_, e) => { _files.Remove(path); Render(); e.Handled = true; };
        return tile;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon; public int iIcon; public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attrs, ref SHFILEINFO info, uint size, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);

    private static readonly Dictionary<string, ImageSource?> Icons = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The icon Explorer shows for a file, folder or shortcut (no shortcut arrow).</summary>
    public static ImageSource? ShellIcon(string path)
    {
        if (Icons.TryGetValue(path, out var known)) return known;
        ImageSource? img = null;
        try
        {
            var info = new SHFILEINFO();
            if (SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), 0x100 /* ICON */ | 0x0 /* LARGE */) != IntPtr.Zero && info.hIcon != IntPtr.Zero)
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                img = src;
                DestroyIcon(info.hIcon);
            }
        }
        catch { }
        Icons[path] = img;
        return img;
    }
}
