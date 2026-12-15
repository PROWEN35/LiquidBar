using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;

namespace LiquidBar;

/// <summary>Top processes by CPU, for widgets with the "processes" permission (Conky-style).</summary>
internal static class ProcessStats
{
    private static Dictionary<int, TimeSpan> _last = new();
    private static DateTime _lastAt = DateTime.MinValue;

    public static string SnapshotJson(int count = 6)
    {
        var now = DateTime.UtcNow;
        double wall = (now - _lastAt).TotalMilliseconds * Environment.ProcessorCount;
        var current = new Dictionary<int, TimeSpan>();
        var rows = new List<(string Name, double Cpu, double MemMb)>();

        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.Id == 0) continue;
                    var cpu = p.TotalProcessorTime;
                    current[p.Id] = cpu;
                    double pct = 0;
                    if (_lastAt != DateTime.MinValue && wall > 0 && _last.TryGetValue(p.Id, out var prev))
                        pct = Math.Max(0, (cpu - prev).TotalMilliseconds / wall * 100);
                    rows.Add((p.ProcessName, pct, p.WorkingSet64 / 1048576.0));
                }
                catch
                {
                    // Protected/system processes refuse access; skip them.
                }
            }
        }

        _last = current;
        _lastAt = now;

        // Merge same-name processes (browsers spawn dozens).
        var top = rows.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { name = g.Key, cpu = Math.Round(g.Sum(x => x.Cpu), 1), memMb = Math.Round(g.Sum(x => x.MemMb)), count = g.Count() })
            .OrderByDescending(x => x.cpu).ThenByDescending(x => x.memMb)
            .Take(count)
            .ToList();

        return JsonSerializer.Serialize(new
        {
            type = "processes",
            total = rows.Count,
            top,
            host = Environment.MachineName,
            os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
        });
    }
}
