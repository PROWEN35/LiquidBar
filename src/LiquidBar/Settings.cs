using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiquidBar;

public enum TaskbarMode
{
    Normal,
    Clear,
    Blur,
    Acrylic,
    LiquidGlass,
}

public enum TaskbarShape
{
    Full,
    Floating,
    Islands,
}

/// <summary>What the thread looks like when you pull the music island off the taskbar.</summary>
public enum PullLook
{
    Water,
    Chrome,
    Cloud,
}

public enum BorderStyle
{
    Off,
    Subtle,
    Rainbow,
}

public sealed class WidgetState
{
    public bool Enabled { get; set; }
    public double? X { get; set; }
    public double? Y { get; set; }
    public bool OnTop { get; set; }
    public bool Locked { get; set; }
}

public sealed class AppSettings
{
    public TaskbarMode Mode { get; set; } = TaskbarMode.LiquidGlass;
    public string TintColor { get; set; } = "#FFFFFF";
    public int TintOpacity { get; set; } = 10; // percent
    public bool Sheen { get; set; } = true;
    public bool CursorGlow { get; set; } = true;
    public bool SolidWhenMaximized { get; set; }
    public TaskbarShape Shape { get; set; } = TaskbarShape.Full;
    public int FloatMargin { get; set; } = 10;   // px at 100% scale
    public int CornerRadius { get; set; } = 14;  // px at 100% scale
    public BorderStyle Border { get; set; } = BorderStyle.Off;
    public bool MusicIsland { get; set; } = true;
    /// <summary>Glass island at the top-centre of the main screen (time, music, tabs).</summary>
    public bool TopNotch { get; set; } = true;
    /// <summary>Top island surface: Glass, Acrylic, Candy, Rose, Lavender, Peach, Sakura, Black, PureBlack, Graphite.</summary>
    public string IslandSurface { get; set; } = "Glass";
    /// <summary>How frosted the glass surfaces are, 0..100.</summary>
    public int IslandBlur { get; set; } = 85;
    /// <summary>Hide the top island while a window is maximized on the main screen.</summary>
    public bool TopNotchHideMaximized { get; set; }
    /// <summary>Wallpaper Engine wallpapers (project.json paths) pinned to the front of the island's gallery.</summary>
    public List<string> WallpaperPins { get; set; } = new();
    /// <summary>Game strip: Off, Games (over fullscreen apps) or Always.</summary>
    public string GameStrip { get; set; } = "Games";
    /// <summary>Where the game strip sits along the top: Left, Center or Right.</summary>
    public string GameStripPosition { get; set; } = "Left";
    public PullLook PullLook { get; set; } = PullLook.Water;
    /// <summary>Windows wobble while dragged; minimizing drops them into the taskbar.</summary>
    public bool WindowPhysics { get; set; } = true;
    /// <summary>Turns Windows auto-hide on (and makes it quick to hide).</summary>
    public bool AutoHideTaskbar { get; set; }
    /// <summary>Windows' own auto-hide setting from before the switch changed it; null when untouched.</summary>
    public bool? AutoHideRestore { get; set; }
    public bool MatchWallpaper { get; set; }
    public bool Win11Helper { get; set; }
    public bool Win11HelperAsked { get; set; }
    public bool FirstRunDone { get; set; }
    public Dictionary<string, WidgetState> Widgets { get; set; } = new();

    public WidgetState WidgetStateFor(string id)
    {
        if (!Widgets.TryGetValue(id, out var state))
        {
            state = new WidgetState();
            Widgets[id] = state;
        }
        return state;
    }
}

public static class SettingsStore
{
    public static string RoamingDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LiquidBar");

    public static string LocalDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiquidBar");

    private static string FilePath => Path.Combine(RoamingDir, "settings.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Current { get; private set; } = new();

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new AppSettings();
        }
        catch
        {
            Current = new AppSettings();
        }
    }

    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(RoamingDir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Current, Options));
            File.Move(tmp, FilePath, true);
        }
        catch
        {
            // Settings are best effort; never crash the shell over them.
        }
    }
}
