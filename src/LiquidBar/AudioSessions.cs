using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LiquidBar;

/// <summary>One app playing (or able to play) sound, with its sessions grouped together.</summary>
internal sealed class AudioApp
{
    public required string Key { get; init; }
    public required string Name { get; init; }
    public ImageSource? Icon { get; init; }
    public float Volume { get; set; }
    public bool Muted { get; set; }
    public float Peak { get; set; }
    internal List<object> Volumes { get; } = new();
}

/// <summary>Per-app volume on the default playback device (Core Audio session API).</summary>
internal static class AudioSessions
{
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        int GetAudioSessionControl(IntPtr guid, uint flags, out IntPtr control);
        int GetSimpleAudioVolume(IntPtr guid, uint flags, out IntPtr volume);
        int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        int GetCount(out int count);
        int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        int GetState(out int state);
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid ctx);
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid ctx);
        int GetGroupingParam(out Guid param);
        int SetGroupingParam(ref Guid param, ref Guid ctx);
        int RegisterAudioSessionNotification(IntPtr client);
        int UnregisterAudioSessionNotification(IntPtr client);
        int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        int SetMasterVolume(float level, ref Guid ctx);
        int GetMasterVolume(out float level);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        int GetPeakValue(out float peak);
    }

    private static readonly Dictionary<string, ImageSource?> IconCache = new();
    private static readonly Dictionary<uint, (string Key, string Name, string? Path)> ProcCache = new();

    /// <summary>Apps with an active or recently active session, loudest first. Empty on failure.</summary>
    public static List<AudioApp> List()
    {
        var apps = new Dictionary<string, AudioApp>();
        try
        {
            // The enumerator is a shared COM object that AudioVolume already wraps with its own class,
            // so create it untyped and ask for the interface.
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"))!)!;
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out var device) != 0) return new();
            var iid = typeof(IAudioSessionManager2).GUID;
            device.Activate(ref iid, 23, IntPtr.Zero, out var obj);
            var manager = (IAudioSessionManager2)obj;
            manager.GetSessionEnumerator(out var sessions);
            sessions.GetCount(out int count);
            for (int i = 0; i < count; i++)
            {
                sessions.GetSession(i, out var s);
                if (s is not IAudioSessionControl2 control || s is not ISimpleAudioVolume volume) continue;
                control.GetState(out int state);
                if (state == 2 /* expired */) continue;
                control.GetProcessId(out uint pid);
                bool system = control.IsSystemSoundsSession() == 0;
                var (key, name, path) = system ? ("system", "System sounds", null) : Describe(pid);
                if (key == "") continue;
                volume.GetMasterVolume(out float level);
                volume.GetMute(out bool muted);
                float peak = 0;
                if (s is IAudioMeterInformation meter) meter.GetPeakValue(out peak);
                if (!apps.TryGetValue(key, out var app))
                {
                    app = new AudioApp { Key = key, Name = name, Icon = system ? null : IconFor(path), Volume = level, Muted = muted };
                    apps[key] = app;
                }
                app.Peak = Math.Max(app.Peak, peak);
                if (state == 1 /* active */) { app.Volume = level; app.Muted = muted; }
                app.Volumes.Add(volume);
            }
        }
        catch (Exception ex) { App.Log(ex); }
        return apps.Values.OrderByDescending(a => a.Key == "system" ? -1 : a.Peak).ThenBy(a => a.Name).ToList();
    }

    /// <summary>Apps (other than <paramref name="ownPid"/>) recording from the default microphone right now.</summary>
    public static List<string> ActiveCapture(uint ownPid)
    {
        var apps = new List<string>();
        try
        {
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"))!)!;
            if (enumerator.GetDefaultAudioEndpoint(1 /* capture */, 0, out var device) != 0) return apps;
            var iid = typeof(IAudioSessionManager2).GUID;
            device.Activate(ref iid, 23, IntPtr.Zero, out var obj);
            ((IAudioSessionManager2)obj).GetSessionEnumerator(out var sessions);
            sessions.GetCount(out int count);
            for (int i = 0; i < count; i++)
            {
                sessions.GetSession(i, out var s);
                if (s is not IAudioSessionControl2 control) continue;
                control.GetState(out int state);
                control.GetProcessId(out uint pid);
                if (state != 1 || pid == 0 || pid == ownPid) continue;
                var (_, name, _) = Describe(pid);
                if (name != "" && !apps.Contains(name)) apps.Add(name);
            }
        }
        catch { }
        return apps;
    }

    public static void SetVolume(AudioApp app, float level)
    {
        var ctx = Guid.Empty;
        foreach (ISimpleAudioVolume v in app.Volumes)
        {
            try { v.SetMasterVolume(Math.Clamp(level, 0, 1), ref ctx); if (level > 0) v.SetMute(false, ref ctx); } catch { }
        }
        app.Volume = level;
    }

    public static void SetMute(AudioApp app, bool mute)
    {
        var ctx = Guid.Empty;
        foreach (ISimpleAudioVolume v in app.Volumes)
        {
            try { v.SetMute(mute, ref ctx); } catch { }
        }
        app.Muted = mute;
    }

    private static (string Key, string Name, string? Path) Describe(uint pid)
    {
        if (ProcCache.TryGetValue(pid, out var known)) return known;
        (string, string, string?) result = ("", "", null);
        try
        {
            using var p = Process.GetProcessById((int)pid);
            string? path = null;
            try { path = p.MainModule?.FileName; } catch { }
            string name = p.ProcessName;
            if (path != null)
            {
                var desc = FileVersionInfo.GetVersionInfo(path).FileDescription;
                if (!string.IsNullOrWhiteSpace(desc)) name = desc.Trim();
            }
            result = (p.ProcessName.ToLowerInvariant(), name, path);
        }
        catch { }
        ProcCache[pid] = result;
        return result;
    }

    private static ImageSource? IconFor(string? path)
    {
        if (path == null) return null;
        if (IconCache.TryGetValue(path, out var cached)) return cached;
        ImageSource? img = null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon != null)
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                img = src;
            }
        }
        catch { }
        IconCache[path] = img;
        return img;
    }
}
