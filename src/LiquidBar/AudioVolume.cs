using System;
using System.Runtime.InteropServices;

namespace LiquidBar;

/// <summary>Master volume of the default playback device (Core Audio).</summary>
internal static class AudioVolume
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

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

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr notify);
        int UnregisterControlChangeNotify(IntPtr notify);
        int GetChannelCount(out uint count);
        int SetMasterVolumeLevel(float levelDb, ref Guid context);
        int SetMasterVolumeLevelScalar(float level, ref Guid context);
        int GetMasterVolumeLevel(out float levelDb);
        int GetMasterVolumeLevelScalar(out float level);
        int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid context);
        int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        int GetChannelVolumeLevel(uint channel, out float levelDb);
        int GetChannelVolumeLevelScalar(uint channel, out float level);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        int GetPeakValue(out float peak);
        int GetMeteringChannelCount(out uint count);
        int GetChannelsPeakValues(uint count, [In, Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] float[] values);
        int QueryHardwareSupport(out uint mask);
    }

    /// <param name="flow">0 = playback, 1 = microphone.</param>
    /// <param name="role">0 = console, 1 = multimedia, 2 = communications.</param>
    private static T? Activate<T>(int flow = 0, int role = 1) where T : class
    {
        try
        {
            // The enumerator is one shared COM object: create it untyped so every part of the app
            // (this class, AudioSessions) shares the same wrapper and casts by interface.
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(typeof(MMDeviceEnumeratorCom).GUID)!)!;
            if (enumerator.GetDefaultAudioEndpoint(flow, role, out var device) != 0) return null;
            var iid = typeof(T).GUID;
            device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var obj);
            return obj as T;
        }
        catch
        {
            return null;
        }
    }

    private static IAudioEndpointVolume? Endpoint() => Activate<IAudioEndpointVolume>();

    private static IAudioMeterInformation? _meter;
    private static DateTime _meterAt = DateTime.MinValue;
    private static readonly float[] _channels = new float[2];

    /// <summary>
    /// Current output peak (0..1) for left and right, or false if no device.
    /// The device is re-resolved every few seconds so switching speakers/headphones is followed.
    /// </summary>
    public static bool TryGetPeaks(out float left, out float right)
    {
        left = right = 0;
        try
        {
            if (_meter == null || (DateTime.UtcNow - _meterAt).TotalSeconds > 4)
            {
                _meter = Activate<IAudioMeterInformation>();
                _meterAt = DateTime.UtcNow;
            }
            if (_meter == null) return false;
            _meter.GetMeteringChannelCount(out uint count);
            if (count >= 2)
            {
                var buf = count == 2 ? _channels : new float[count];
                _meter.GetChannelsPeakValues(count, buf);
                left = buf[0];
                right = buf[1];
            }
            else
            {
                _meter.GetPeakValue(out left);
                right = left;
            }
            return true;
        }
        catch
        {
            _meter = null;
            return false;
        }
    }

    /// <summary>0..1, or -1 when no playback device.</summary>
    public static float Get()
    {
        var ep = Endpoint();
        if (ep == null) return -1;
        ep.GetMasterVolumeLevelScalar(out float level);
        return level;
    }

    public static void Set(float level)
    {
        var ep = Endpoint();
        if (ep == null) return;
        var ctx = Guid.Empty;
        ep.SetMasterVolumeLevelScalar(Math.Clamp(level, 0f, 1f), ref ctx);
        if (level > 0) ep.SetMute(false, ref ctx);
    }

    public static bool GetMute()
    {
        var ep = Endpoint();
        if (ep == null) return false;
        ep.GetMute(out bool mute);
        return mute;
    }

    public static void SetMute(bool mute)
    {
        var ep = Endpoint();
        if (ep == null) return;
        var ctx = Guid.Empty;
        ep.SetMute(mute, ref ctx);
    }

    private static IAudioEndpointVolume? _watched;
    private static DateTime _watchedAt = DateTime.MinValue;

    /// <summary>Cheap volume read for frequent polling (the device is re-resolved every few seconds).</summary>
    public static bool Peek(out float level, out bool muted)
    {
        level = 0; muted = false;
        try
        {
            if (_watched == null || (DateTime.UtcNow - _watchedAt).TotalSeconds > 3)
            {
                _watched = Endpoint();
                _watchedAt = DateTime.UtcNow;
            }
            if (_watched == null) return false;
            _watched.GetMasterVolumeLevelScalar(out level);
            _watched.GetMute(out muted);
            return true;
        }
        catch { _watched = null; return false; }
    }

    /// <summary>Whether the default microphone is muted (false when there is none).</summary>
    public static bool GetMicMute()
    {
        var ep = Activate<IAudioEndpointVolume>(1, 0);
        if (ep == null) return false;
        ep.GetMute(out bool mute);
        return mute;
    }

    /// <summary>Mutes the default microphone and the default communications microphone.</summary>
    public static bool SetMicMute(bool mute)
    {
        bool any = false;
        var ctx = Guid.Empty;
        foreach (int role in new[] { 0, 2 })
        {
            var ep = Activate<IAudioEndpointVolume>(1, role);
            if (ep == null) continue;
            ep.SetMute(mute, ref ctx);
            any = true;
        }
        return any;
    }
}
