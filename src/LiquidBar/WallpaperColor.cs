using System;
using System.IO;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace LiquidBar;

/// <summary>
/// The dominant colour of the current desktop wallpaper, so the glass can pick up the
/// wallpaper's hue the way real glass would. Re-read at most every 30 s (slideshows).
/// </summary>
internal static class WallpaperColor
{
    private static string? _hex;
    private static DateTime _checkedAt = DateTime.MinValue;
    private static DateTime _fileTime;
    private static string? _file;

    public static string Hex(string fallback)
    {
        if ((DateTime.UtcNow - _checkedAt).TotalSeconds < 30 && _hex != null) return _hex;
        _checkedAt = DateTime.UtcNow;
        try
        {
            var path = CurrentWallpaperFile();
            if (path == null) return _hex ?? fallback;
            var stamp = File.GetLastWriteTimeUtc(path);
            if (path == _file && stamp == _fileTime && _hex != null) return _hex;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 96;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();
            var c = AlbumColors.Vibrant(bmp);
            _hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            _file = path;
            _fileTime = stamp;
        }
        catch
        {
            // Unreadable or unsupported wallpaper: keep the last good colour.
        }
        return _hex ?? fallback;
    }

    private static string? CurrentWallpaperFile()
    {
        // Windows keeps a copy of whatever is on screen here (covers slideshows too).
        var transcoded = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Windows\Themes\TranscodedWallpaper");
        if (File.Exists(transcoded)) return transcoded;
        using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
        var path = key?.GetValue("WallPaper") as string;
        return !string.IsNullOrEmpty(path) && File.Exists(path) ? path : null;
    }
}
