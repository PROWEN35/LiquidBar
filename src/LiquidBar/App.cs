using System.Linq;
using System.Collections.Generic;
using System;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace LiquidBar;

public static class App
{
    private const string MutexName = "LiquidBar_SingleInstance";
    private const string ShowEventName = "LiquidBar_ShowSettings";

    public const string RepoUrl = "https://github.com/PROWEN35/LiquidBar";

    internal static TaskbarEngine Engine { get; private set; } = null!;
    internal static WindowPhysics? Physics { get; private set; }
    internal static WidgetManager Widgets { get; private set; } = null!;
    internal static MediaBridge Media { get; } = new();

    private static MusicIsland? _island;
    private static TopNotch? _notch;
    private static GameStrip? _strip;
    private static bool _taskbarShown = true;

    private static MusicIsland NewIsland()
    {
        var island = new MusicIsland();
        island.SetTaskbarShown(_taskbarShown);
        return island;
    }

    /// <summary>Push fresh media state shortly after a command so buttons feel instant.</summary>
    internal static async void PushMediaSoon()
    {
        await System.Threading.Tasks.Task.Delay(250);
        await RefreshMedia();
    }

    private static DateTime _previewUntil = DateTime.MinValue;

    public static void PreviewIsland()
    {
        _island ??= NewIsland();
        _previewUntil = DateTime.UtcNow.AddSeconds(12);
        _island.Preview();
    }

    private static async System.Threading.Tasks.Task RefreshMedia()
    {
        if (DateTime.UtcNow < _previewUntil) return;
        bool island = SettingsStore.Current.MusicIsland;
        bool notch = SettingsStore.Current.TopNotch;
        bool widgets = Widgets.AnyWants("media");
        if (!notch && _notch != null) { _notch.Shutdown(); _notch = null; }
        if (!island && !widgets && !notch)
        {
            if (_island != null) { _island.Shutdown(); _island = null; }
            return;
        }

        var info = await Media.GetAsync();
        if (notch)
        {
            _notch ??= new TopNotch();
            _notch.Update(info);
        }
        if (island)
        {
            _island ??= NewIsland();
            _island.Update(info);
        }
        else if (_island != null)
        {
            _island.Shutdown();
            _island = null;
        }
        if (widgets) Widgets.Broadcast("media", MediaBridge.ToJson(info));
    }
    private static TrayIcon? _tray;
    private static SettingsWindow? _settings;
    private static Application _app = null!;

    [STAThread]
    public static int Main(string[] args)
    {
        if (Array.Exists(args, a => a.Equals("--restore", StringComparison.OrdinalIgnoreCase)))
        {
            // Used by the uninstaller: put the taskbar back to stock and quit.
            TaskbarEngine.RestoreStatic();
            return 0;
        }

        using var mutex = new Mutex(true, MutexName, out bool isFirst);
        if (!isFirst)
        {
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
            return 0;
        }

        _app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        _app.DispatcherUnhandledException += (_, e) =>
        {
            Log(e.Exception);
            e.Handled = true; // keep running; one bad widget message must not kill the shell
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log(e.ExceptionObject as Exception);
            try { Engine?.Restore(); } catch { }
        };
        SystemEvents.SessionEnding += (_, _) => { try { Engine?.Restore(); } catch { } };

        SettingsStore.Load();
        var s = SettingsStore.Current;

        Engine = new TaskbarEngine();
        Physics = new WindowPhysics { Enabled = s.WindowPhysics };
        try { SnappyAutoHide.ApplySetting(); } catch (Exception ex) { Log(ex); }
        Engine.PrimaryTaskbarShownChanged += shown =>
        {
            _taskbarShown = shown;
            _island?.SetTaskbarShown(shown);
        };
        Widgets = new WidgetManager();
        Widgets.SyncBundled(!s.FirstRunDone);
        Widgets.SetAccent(TaskbarEngine.EffectiveTint(s));
        Widgets.SetMaterial(s.PullLook);
        Widgets.WatchDesktop();
        Widgets.StartAudio();

        if (TapHelper.IsWindows11 && !s.Win11HelperAsked)
        {
            s.Win11HelperAsked = true;
            var answer = MessageBox.Show(
                "Windows 11 paints a solid layer over the taskbar, which hides glass and transparent effects.\n\n" +
                "LiquidBar can load a small helper (LiquidBarTAP.dll) into Explorer to fade that layer out. " +
                "It uses the Windows XAML diagnostics API and only touches the taskbar background. " +
                "Some antivirus tools may flag this.\n\nTurn on the Windows 11 taskbar helper?\n(You can change this later in Settings.)",
                "LiquidBar", MessageBoxButton.YesNo, MessageBoxImage.Question);
            s.Win11Helper = answer == MessageBoxResult.Yes;
        }

        bool firstRun = !s.FirstRunDone;
        if (firstRun)
        {
            s.FirstRunDone = true;
            foreach (var id in new[] { "clock", "system-monitor" }) s.WidgetStateFor(id).Enabled = true;
        }
        SettingsStore.Save();

        Engine.Start();
        _tray = new TrayIcon();
        try { _strip = new GameStrip(); } catch (Exception ex) { Log(ex); }
        // Must run inside the dispatcher loop: WebView2 awaits need the WPF
        // SynchronizationContext to resume on the UI thread.
        _app.Dispatcher.BeginInvoke(Widgets.RestoreEnabled);

        int statsTick = 0;
        var statsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        statsTimer.Tick += async (_, _) =>
        {
            statsTick++;
            if (Widgets.AnyWants("system")) Widgets.Broadcast("system", SystemStats.SnapshotJson());
            if (statsTick % 2 == 0 && Widgets.AnyWants("processes"))
            {
                var json = await System.Threading.Tasks.Task.Run(() => ProcessStats.SnapshotJson());
                Widgets.Broadcast("processes", json);
            }
            await RefreshMedia();
        };
        statsTimer.Start();

        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        ThreadPool.RegisterWaitForSingleObject(showEvent,
            (_, _) => _app.Dispatcher.BeginInvoke(() => ShowSettings()), null, -1, false);

        if (firstRun) _app.Dispatcher.BeginInvoke(() => ShowSettings(), DispatcherPriority.ApplicationIdle);

        var bridgeShot = Environment.GetEnvironmentVariable("LIQUIDBAR_BRIDGE_SHOT");
        if (!string.IsNullOrEmpty(bridgeShot))
        {
            // Debug: islands at several gaps, drawn with the same geometry the taskbar uses.
            var v = new System.Windows.Media.DrawingVisual();
            using (var dc = v.RenderOpen())
            {
                dc.DrawRectangle(new System.Windows.Media.LinearGradientBrush(
                    System.Windows.Media.Color.FromRgb(0x2A, 0x4E, 0x9E), System.Windows.Media.Color.FromRgb(0xC2, 0x6A, 0x8A), 20), null, new Rect(0, 0, 640, 260));
                int row = 0;
                foreach (var gap in new[] { 4.0, 14, 26, 40 })
                {
                    var rects = new List<Rect> { new(40, 10 + row * 62, 220, 44), new(260 + gap, 10 + row * 62, 180, 44) };
                    System.Windows.Media.Geometry g = System.Windows.Media.Geometry.Empty;
                    foreach (var r in rects) g = System.Windows.Media.Geometry.Combine(g, new System.Windows.Media.RectangleGeometry(r, 14, 14), System.Windows.Media.GeometryCombineMode.Union, null);
                    foreach (var poly in TaskbarShapes.Bridges(rects, 14))
                    {
                        var fig = new System.Windows.Media.PathFigure { StartPoint = poly[0], IsClosed = true };
                        fig.Segments.Add(new System.Windows.Media.PolyLineSegment(poly.Skip(1), true));
                        g = System.Windows.Media.Geometry.Combine(g, new System.Windows.Media.PathGeometry(new[] { fig }), System.Windows.Media.GeometryCombineMode.Union, null);
                    }
                    dc.DrawGeometry(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
                        new System.Windows.Media.Pen(System.Windows.Media.Brushes.White, 1.2), g);
                    row++;
                }
            }
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(1280, 520, 192, 192, System.Windows.Media.PixelFormats.Pbgra32);
            bmp.Render(v);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using (var fs = System.IO.File.Create(bridgeShot)) enc.Save(fs);
        }

        var widgetShots = Environment.GetEnvironmentVariable("LIQUIDBAR_WIDGET_SHOTS"); // "folder|id1,id2"
        if (!string.IsNullOrEmpty(widgetShots) && widgetShots.Contains('|'))
        {
            var parts = widgetShots.Split('|');
            _app.Dispatcher.BeginInvoke(async () => await Widgets.DebugWidgetShotsAsync(parts[0], parts[1].Split(',')), DispatcherPriority.ApplicationIdle);
        }

        var mergeShots = Environment.GetEnvironmentVariable("LIQUIDBAR_MERGE_SNAPSHOTS");
        if (!string.IsNullOrEmpty(mergeShots))
            _app.Dispatcher.BeginInvoke(async () => await Widgets.DebugMergeAsync(mergeShots), DispatcherPriority.ApplicationIdle);

        var trayShot = Environment.GetEnvironmentVariable("LIQUIDBAR_TRAY_SNAPSHOT");
        if (!string.IsNullOrEmpty(trayShot))
            _app.Dispatcher.BeginInvoke(async () => await _tray!.DebugRenderAsync(trayShot), DispatcherPriority.ApplicationIdle);

        var settingsShots = Environment.GetEnvironmentVariable("LIQUIDBAR_SETTINGS_SNAPSHOTS");
        if (!string.IsNullOrEmpty(settingsShots))
        {
            _app.Dispatcher.BeginInvoke(async () =>
            {
                ShowSettings();
                if (_settings != null) await _settings.RenderPagesAsync(settingsShots);
            }, DispatcherPriority.ApplicationIdle);
        }

        var tbShot = Environment.GetEnvironmentVariable("LIQUIDBAR_TASKBAR_SHOT");
        if (!string.IsNullOrEmpty(tbShot))
            _app.Dispatcher.BeginInvoke(async () => await Engine.DebugTaskbarShotAsync(
                System.IO.Path.Combine(SettingsStore.LocalDir, "taskbar-shot.png")), DispatcherPriority.Background);

        var pullFilm = Environment.GetEnvironmentVariable("LIQUIDBAR_PULL_FILM");
        if (!string.IsNullOrEmpty(pullFilm))
        {
            _app.Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    System.IO.Directory.CreateDirectory(pullFilm);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(pullFilm, "log.txt"), "start " + DateTime.Now);
                    _island ??= NewIsland();
                    _previewUntil = DateTime.UtcNow.AddMinutes(1);
                    await _island.DebugPullFilmAsync(pullFilm, MusicIsland.DemoArt());
                }
                catch (Exception ex) { System.IO.File.AppendAllText(System.IO.Path.Combine(pullFilm, "log.txt"), ex.ToString()); }
            }, DispatcherPriority.ApplicationIdle);
        }

        var snapshotDir = Environment.GetEnvironmentVariable("LIQUIDBAR_ISLAND_SNAPSHOTS");
        if (!string.IsNullOrEmpty(snapshotDir))
        {
            _app.Dispatcher.BeginInvoke(async () =>
            {
                _island ??= NewIsland();
                _previewUntil = DateTime.UtcNow.AddMinutes(1);
                await _island.DebugSnapshotsAsync(snapshotDir, MusicIsland.DemoArt());
            }, DispatcherPriority.ApplicationIdle);
        }

        _app.Run();

        statsTimer.Stop();
        _island?.Shutdown();
        _notch?.Shutdown();
        _strip?.Shutdown();
        Physics?.Dispose();
        Widgets.CloseAll();
        Engine.Dispose();
        _tray.Dispose();
        SettingsStore.Save();
        return 0;
    }

    public static void ShowSettings(string? page = null)
    {
        if (_settings == null || !_settings.IsLoaded)
        {
            _settings = new SettingsWindow();
            _settings.Closed += (_, _) => _settings = null;
            _settings.Show();
        }
        if (page != null) _settings.ShowPage(page);
        if (_settings.WindowState == WindowState.Minimized) _settings.WindowState = WindowState.Normal;
        _settings.Activate();
    }

    /// <summary>
    /// Liquid Glass means glass only where the icons are: picking it turns a full-width bar
    /// into islands so the rest of the taskbar disappears and the wallpaper shows through.
    /// </summary>
    public static void SetMode(TaskbarMode mode)
    {
        var s = SettingsStore.Current;
        s.Mode = mode;
        if (mode == TaskbarMode.LiquidGlass && s.Shape == TaskbarShape.Full) s.Shape = TaskbarShape.Islands;
        SettingsChanged();
        _settings?.RefreshFromSettings();
    }

    public static void SettingsChanged()
    {
        SettingsStore.Save();
        Engine.Apply();
        Widgets.SetAccent(TaskbarEngine.EffectiveTint(SettingsStore.Current));
        Widgets.SetMaterial(SettingsStore.Current.PullLook);
        if (Physics != null) Physics.Enabled = SettingsStore.Current.WindowPhysics;
        try { SnappyAutoHide.ApplySetting(); } catch (Exception ex) { Log(ex); }
        _tray?.Refresh();
    }

    public static void Exit()
    {
        try { SnappyAutoHide.RestoreOriginal(); } catch (Exception ex) { Log(ex); }
        Engine.Restore();
        _app.Shutdown();
    }

    internal static void Log(Exception? ex)
    {
        if (ex == null) return;
        try
        {
            System.IO.Directory.CreateDirectory(SettingsStore.LocalDir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(SettingsStore.LocalDir, "error.log"),
                $"[{DateTime.Now:O}] {ex}\n\n");
        }
        catch { }
    }
}
