using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace LiquidBar;

/// <summary>One reading for the game strip.</summary>
internal sealed record GameSample(double? Fps, double? FrameMs, double Cpu, double? Gpu, double? GpuTemp,
    double? VramUsedGb, double RamUsedGb, double DownBps, double UpBps);

/// <summary>
/// System numbers for the game strip: CPU, memory, network, NVIDIA GPU (through the driver's
/// own nvml.dll, no admin needed) and frames per second of the app in front.
/// </summary>
internal sealed class GameStats : IDisposable
{
    private ulong _lastIdle, _lastTotal;
    private long _lastRx, _lastTx;
    private DateTime _lastNet = DateTime.MinValue;
    private readonly FrameCounter _frames = new();

    public FrameCounter Frames => _frames;

    public GameSample Sample(uint foregroundPid)
    {
        double cpu = 0;
        if (Native.GetSystemTimes(out var idle, out var kernel, out var user))
        {
            ulong total = kernel.Value + user.Value;
            ulong dIdle = idle.Value - _lastIdle, dTotal = total - _lastTotal;
            if (_lastTotal != 0 && dTotal > 0) cpu = Math.Clamp(100.0 * (dTotal - dIdle) / dTotal, 0, 100);
            _lastIdle = idle.Value; _lastTotal = total;
        }
        var mem = new Native.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        Native.GlobalMemoryStatusEx(ref mem);

        double down = 0, up = 0;
        var now = DateTime.UtcNow;
        if ((now - _lastNet).TotalMilliseconds >= 900)
        {
            try
            {
                long rx = 0, tx = 0;
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()
                             .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
                {
                    var st = nic.GetIPStatistics();
                    rx += st.BytesReceived; tx += st.BytesSent;
                }
                double secs = (now - _lastNet).TotalSeconds;
                if (_lastNet != DateTime.MinValue && secs > 0) { _down = Math.Max(0, (rx - _lastRx) / secs); _up = Math.Max(0, (tx - _lastTx) / secs); }
                _lastRx = rx; _lastTx = tx; _lastNet = now;
            }
            catch { }
        }
        down = _down; up = _up;

        Nvml.Read(out double? gpu, out double? temp, out double? vram);
        var (fps, ms) = _frames.Rate(foregroundPid);
        return new GameSample(fps, ms, cpu, gpu, temp, vram, (mem.ullTotalPhys - mem.ullAvailPhys) / 1073741824.0, down, up);
    }

    private double _down, _up;

    public void Dispose() => _frames.Dispose();
}

/// <summary>NVIDIA GPU load, temperature and memory through nvml.dll (ships with the driver).</summary>
internal static class Nvml
{
    [StructLayout(LayoutKind.Sequential)] private struct Utilization { public uint Gpu, Memory; }
    [StructLayout(LayoutKind.Sequential)] private struct Memory { public ulong Total, Free, Used; }

    [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")] private static extern int Init();
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] private static extern int Handle(uint index, out IntPtr device);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetUtilizationRates")] private static extern int Util(IntPtr device, out Utilization u);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature")] private static extern int Temp(IntPtr device, int sensor, out uint celsius);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemoryInfo")] private static extern int Mem(IntPtr device, out Memory m);

    private static IntPtr _device;
    private static bool _tried, _ok;

    public static void Read(out double? gpu, out double? temp, out double? vramGb)
    {
        gpu = temp = vramGb = null;
        try
        {
            if (!_tried)
            {
                _tried = true;
                _ok = Init() == 0 && Handle(0, out _device) == 0;
            }
            if (!_ok) return;
            if (Util(_device, out var u) == 0) gpu = u.Gpu;
            if (Temp(_device, 0, out var t) == 0) temp = t;
            if (Mem(_device, out var m) == 0) vramGb = m.Used / 1073741824.0;
        }
        catch { _ok = false; }   // no NVIDIA driver
    }
}

/// <summary>
/// Frames per second from Windows' own present events (DXGI and Direct3D 9) through an ETW
/// session, so nothing is injected into games. Windows only allows this for administrators and
/// members of the "Performance Log Users" group.
/// </summary>
internal sealed class FrameCounter : IDisposable
{
    private static readonly Guid Dxgi = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid D3D9 = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    private const string SessionName = "LiquidBar-Frames";

    private TraceEventSession? _session;
    private readonly ConcurrentDictionary<int, ConcurrentQueue<long>> _presents = new();

    public enum Status { Off, Running, NeedsPermission, Failed }
    public Status State { get; private set; } = Status.Off;

    public void Start()
    {
        if (State == Status.Running) return;
        try
        {
            _session = new TraceEventSession(SessionName) { StopOnDispose = true };
            _session.EnableProvider(Dxgi, TraceEventLevel.Informational, ulong.MaxValue);
            _session.EnableProvider(D3D9, TraceEventLevel.Informational, ulong.MaxValue);
            _session.Source.AllEvents += OnEvent;
            var source = _session.Source;
            var thread = new Thread(() => { try { source.Process(); } catch { } }) { IsBackground = true, Name = "LiquidBar frames" };
            thread.Start();
            State = Status.Running;
        }
        catch (UnauthorizedAccessException) { Stop(); State = Status.NeedsPermission; }
        catch (Exception ex) { App.Log(ex); Stop(); State = Status.Failed; }
    }

    public void Stop()
    {
        try { _session?.Dispose(); } catch { }
        _session = null;
        _presents.Clear();
        if (State == Status.Running) State = Status.Off;
    }

    private void OnEvent(TraceEvent e)
    {
        // DXGI Present start is event 42, Direct3D 9 Present start is event 1.
        bool present = (e.ProviderGuid == Dxgi && (int)e.ID == 42) || (e.ProviderGuid == D3D9 && (int)e.ID == 1);
        if (!present) return;
        var q = _presents.GetOrAdd(e.ProcessID, _ => new ConcurrentQueue<long>());
        q.Enqueue(Environment.TickCount64);
        while (q.Count > 2000 && q.TryDequeue(out _)) { }
    }

    /// <summary>Frames in the last second for a process, and the average frame time.</summary>
    public (double? Fps, double? Ms) Rate(uint pid)
    {
        if (State != Status.Running || !_presents.TryGetValue((int)pid, out var q)) return (null, null);
        long cutoff = Environment.TickCount64 - 1000;
        while (q.TryPeek(out var t) && t < cutoff) q.TryDequeue(out _);
        int n = q.Count;
        if (n < 2) return (null, null);
        return (n, 1000.0 / n);
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Adds the signed-in user to "Performance Log Users" (Windows asks for an administrator's OK).
    /// Takes effect after signing out and back in.
    /// </summary>
    public static bool RequestPermission()
    {
        try
        {
            var group = new SecurityIdentifier("S-1-5-32-559").Translate(typeof(NTAccount)).Value;   // name differs by language
            group = group.Contains('\\') ? group[(group.IndexOf('\\') + 1)..] : group;
            var user = WindowsIdentity.GetCurrent().Name;
            var psi = new System.Diagnostics.ProcessStartInfo("net.exe", $"localgroup \"{group}\" \"{user}\" /add")
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            p?.WaitForExit(15000);
            return p?.ExitCode == 0 || p?.ExitCode == 2;   // 2: already a member
        }
        catch { return false; }   // the user said no to the Windows prompt
    }
}
