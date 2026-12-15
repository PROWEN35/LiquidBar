using System;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;

namespace LiquidBar;

/// <summary>Read-only system numbers sent to widgets that declare the "system" permission.</summary>
internal static class SystemStats
{
    private static ulong _lastIdle, _lastTotal;
    private static long _lastRx, _lastTx;
    private static DateTime _lastNet = DateTime.MinValue;

    public static string SnapshotJson()
    {
        double cpu = 0;
        if (Native.GetSystemTimes(out var idle, out var kernel, out var user))
        {
            ulong total = kernel.Value + user.Value; // kernel time includes idle
            ulong dIdle = idle.Value - _lastIdle, dTotal = total - _lastTotal;
            if (_lastTotal != 0 && dTotal > 0) cpu = Math.Clamp(100.0 * (dTotal - dIdle) / dTotal, 0, 100);
            _lastIdle = idle.Value;
            _lastTotal = total;
        }

        var mem = new Native.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        Native.GlobalMemoryStatusEx(ref mem);

        var power = SystemInformation.PowerStatus;
        bool hasBattery = power.BatteryChargeStatus != BatteryChargeStatus.NoSystemBattery &&
                          power.BatteryChargeStatus != BatteryChargeStatus.Unknown;

        double freeGb = 0, totalGb = 0;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
            freeGb = drive.AvailableFreeSpace / 1e9;
            totalGb = drive.TotalSize / 1e9;
        }
        catch { }

        double down = 0, up = 0;
        try
        {
            long rx = 0, tx = 0;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()
                         .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
            {
                var st = nic.GetIPStatistics();
                rx += st.BytesReceived;
                tx += st.BytesSent;
            }
            var now = DateTime.UtcNow;
            double secs = (now - _lastNet).TotalSeconds;
            if (_lastNet != DateTime.MinValue && secs > 0)
            {
                down = Math.Max(0, (rx - _lastRx) / secs);
                up = Math.Max(0, (tx - _lastTx) / secs);
            }
            _lastRx = rx;
            _lastTx = tx;
            _lastNet = now;
        }
        catch { }

        return JsonSerializer.Serialize(new
        {
            type = "system",
            cpu = Math.Round(cpu, 1),
            memUsed = mem.ullTotalPhys - mem.ullAvailPhys,
            memTotal = mem.ullTotalPhys,
            memPercent = mem.dwMemoryLoad,
            battery = new
            {
                present = hasBattery,
                percent = (int)Math.Round(power.BatteryLifePercent * 100),
                charging = power.PowerLineStatus == PowerLineStatus.Online,
            },
            disk = new { freeGb = Math.Round(freeGb, 1), totalGb = Math.Round(totalGb, 1) },
            net = new { downBps = Math.Round(down), upBps = Math.Round(up) },
            uptimeSec = Environment.TickCount64 / 1000,
        });
    }
}
