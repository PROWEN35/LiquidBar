using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;

namespace LiquidBar;

/// <summary>
/// Taskbar shapes: Floating (one inset rounded bar) and Islands (the taskbar split
/// into rounded segments around each cluster of buttons, like KDE "panel islands").
/// Shapes are applied with SetWindowRgn, so the gaps are truly empty and clicks in
/// them reach the desktop.
/// </summary>
internal sealed class TaskbarShapes : IDisposable
{
    private readonly ConcurrentDictionary<IntPtr, List<Rect>> _islands = new();
    private readonly Dictionary<IntPtr, string> _applied = new();
    private readonly CancellationTokenSource _cts = new();
    private volatile bool _scanning;
    private IntPtr[] _scanTargets = Array.Empty<IntPtr>();

    public TaskbarShapes()
    {
        Task.Run(ScanLoop);
    }

    /// <summary>Shape rectangles relative to the taskbar window, in physical pixels. Null = no shape.</summary>
    public List<Rect>? Compute(IntPtr taskbar, Native.RECT bounds, TaskbarShape shape, AppSettings s)
    {
        if (shape == TaskbarShape.Full || bounds.Width <= bounds.Height) return null;
        double scale = Scale(taskbar);
        double w = bounds.Width, h = bounds.Height;
        double gap = Math.Round(Math.Min(4 * scale, h * 0.08));
        double margin = Math.Round(s.FloatMargin * scale);

        if (shape == TaskbarShape.Islands && _islands.TryGetValue(taskbar, out var found) && found.Count > 0)
        {
            double pad = Math.Round(8 * scale);
            var result = new List<Rect>();
            foreach (var r in found)
            {
                double x1 = Math.Max(margin, r.Left - bounds.Left - pad);
                double x2 = Math.Min(w - margin, r.Right - bounds.Left + pad);
                if (x2 - x1 > 4) result.Add(new Rect(x1, gap, x2 - x1, h - 2 * gap));
            }
            if (result.Count > 0) return MergeOverlaps(result);
        }

        return new List<Rect> { new(margin, gap, Math.Max(10, w - 2 * margin), h - 2 * gap) };
    }

    public static double Radius(IntPtr taskbar, IReadOnlyList<Rect>? rects, AppSettings s)
    {
        if (rects == null || rects.Count == 0) return 0;
        double r = s.CornerRadius * Scale(taskbar);
        return Math.Min(r, rects.Min(x => x.Height) / 2);
    }

    public static double Scale(IntPtr hwnd)
    {
        uint dpi = Native.GetDpiForWindow(hwnd);
        return dpi == 0 ? 1 : dpi / 96.0;
    }

    public void Apply(IntPtr taskbar, List<Rect>? rects, double radius)
    {
        Apply(taskbar, rects, radius, null);
    }

    /// <param name="clip">
    /// Optional window-relative rect the taskbar must stay inside (its own monitor). An
    /// auto-hidden taskbar slides mostly onto the neighbouring screen; clipping keeps only
    /// the sliver on its own screen, which is all Windows needs to slide it back in.
    /// </param>
    public void Apply(IntPtr taskbar, List<Rect>? rects, double radius, Rect? clip)
    {
        if (rects == null && clip == null)
        {
            if (_applied.Remove(taskbar)) Native.SetWindowRgn(taskbar, IntPtr.Zero, true);
            return;
        }

        string key = (rects == null ? "full" : string.Join(";", rects.Select(r => $"{r.X:0},{r.Y:0},{r.Width:0},{r.Height:0}")))
                     + $"|{radius:0}|" + (clip is Rect c ? $"{c.X:0},{c.Y:0},{c.Width:0},{c.Height:0}" : "-");
        bool lost = !HasRegion(taskbar); // Explorer drops the region when it resizes the bar
        if (!lost && _applied.TryGetValue(taskbar, out var prev) && prev == key) return;

        IntPtr region;
        if (rects != null)
        {
            region = Native.CreateRectRgn(0, 0, 0, 0);
            int d = (int)Math.Round(radius * 2);
            foreach (var r in rects)
            {
                var part = Native.CreateRoundRectRgn((int)r.Left, (int)r.Top, (int)r.Right + 1, (int)r.Bottom + 1, d, d);
                Native.CombineRgn(region, region, part, Native.RGN_OR);
                Native.DeleteObject(part);
            }
        }
        else
        {
            region = Native.CreateRectRgn(-10000, -10000, 10000, 10000);
        }

        if (clip is Rect cr)
        {
            // Keep a full-width 4px band on the screen edge so the mouse can still
            // bring the hidden taskbar back, even where islands leave gaps.
            if (rects != null && cr.Width > 0 && cr.Height > 0)
            {
                double bandTop = cr.Top <= 0.5 ? cr.Top : cr.Bottom - 4;
                var band = Native.CreateRectRgn((int)cr.Left, (int)bandTop, (int)cr.Right, (int)(bandTop + 4));
                Native.CombineRgn(region, region, band, Native.RGN_OR);
                Native.DeleteObject(band);
            }
            var clipRgn = Native.CreateRectRgn((int)cr.Left, (int)cr.Top, (int)cr.Right, (int)cr.Bottom);
            Native.CombineRgn(region, region, clipRgn, 1 /* RGN_AND */);
            Native.DeleteObject(clipRgn);
        }

        if (Native.SetWindowRgn(taskbar, region, true) == 0) Native.DeleteObject(region); // on success Windows owns it
        _applied[taskbar] = key;
    }

    private static bool HasRegion(IntPtr hwnd)
    {
        var tmp = Native.CreateRectRgn(0, 0, 0, 0);
        int type = Native.GetWindowRgn(hwnd, tmp);
        Native.DeleteObject(tmp);
        return type != 0;
    }

    public void ClearAll()
    {
        foreach (var hwnd in _applied.Keys.ToList()) Native.SetWindowRgn(hwnd, IntPtr.Zero, true);
        _applied.Clear();
    }

    public static void ClearRegions(IEnumerable<IntPtr> taskbars)
    {
        foreach (var hwnd in taskbars) Native.SetWindowRgn(hwnd, IntPtr.Zero, true);
    }

    /// <summary>Turns island scanning on or off and sets which taskbars to scan.</summary>
    public void SetScanning(bool on, IEnumerable<IntPtr> taskbars)
    {
        _scanning = on;
        _scanTargets = taskbars.ToArray();
        if (!on) _islands.Clear();
    }

    private async Task ScanLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            if (_scanning)
            {
                foreach (var hwnd in _scanTargets)
                {
                    try { _islands[hwnd] = FindIslands(hwnd); }
                    catch { /* UIA can fail while Explorer restarts */ }
                }
            }
            try { await Task.Delay(1200, _cts.Token); } catch { return; }
        }
    }

    /// <summary>Clusters the taskbar's buttons (UI Automation) into horizontal groups.</summary>
    private static List<Rect> FindIslands(IntPtr taskbar)
    {
        if (!Native.GetWindowRect(taskbar, out var bar)) return new();
        double scale = Scale(taskbar);
        var root = AutomationElement.FromHandle(taskbar);
        var condition = new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.SplitButton));

        var rects = new List<Rect>();
        foreach (AutomationElement el in root.FindAll(TreeScope.Descendants, condition))
        {
            Rect r;
            try { r = el.Current.BoundingRectangle; } catch { continue; }
            if (r.IsEmpty || r.Width < 2 || r.Height < 2) continue;
            if (r.Width > bar.Width * 0.6 || r.Height > bar.Height * 1.2) continue; // containers, not buttons
            if (r.Right <= bar.Left || r.Left >= bar.Right || r.Bottom <= bar.Top || r.Top >= bar.Bottom) continue;
            if (r.Width < 14 * scale && r.Right >= bar.Right - 2) continue; // "show desktop" sliver
            rects.Add(r);
        }

        rects.Sort((a, b) => a.Left.CompareTo(b.Left));
        double joinGap = 24 * scale;
        var groups = new List<Rect>();
        foreach (var r in rects)
        {
            if (groups.Count > 0 && r.Left - groups[^1].Right <= joinGap)
                groups[^1] = Rect.Union(groups[^1], r);
            else
                groups.Add(r);
        }
        return groups;
    }

    private static List<Rect> MergeOverlaps(List<Rect> rects)
    {
        rects.Sort((a, b) => a.Left.CompareTo(b.Left));
        var merged = new List<Rect>();
        foreach (var r in rects)
        {
            if (merged.Count > 0 && r.Left <= merged[^1].Right) merged[^1] = Rect.Union(merged[^1], r);
            else merged.Add(r);
        }
        return merged;
    }

    public void Dispose()
    {
        _cts.Cancel();
        ClearAll();
    }
}
