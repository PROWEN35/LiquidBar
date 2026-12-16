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
            // Islands only need the same small gap at the screen edges as above and below;
            // the full float margin squeezed the tray island against the clock text.
            double edge = Math.Min(margin, gap * 2);
            var result = new List<Rect>();
            foreach (var r in found)
            {
                double x1 = Math.Max(edge, r.Left - bounds.Left - pad);
                double x2 = Math.Min(w - edge, r.Right - bounds.Left + pad);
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

    /// <summary>
    /// Liquid bridges: neighbouring islands that come close grow a pinched neck between
    /// them, thick when they nearly touch and thinning to nothing as they separate.
    /// Returned as polygons (same coordinate space as the rects).
    /// </summary>
    public static List<Point[]> Bridges(IReadOnlyList<Rect>? rects, double radius)
    {
        var result = new List<Point[]>();
        if (rects == null || rects.Count < 2) return result;
        var sorted = rects.OrderBy(r => r.Left).ToList();
        double reach = Math.Max(24, radius * 2.6 + 10);
        for (int i = 0; i + 1 < sorted.Count; i++)
        {
            Rect a = sorted[i], b = sorted[i + 1];
            double gap = b.Left - a.Right;
            if (gap <= 0 || gap >= reach) continue;
            double k = 1 - gap / reach;                    // 0 far apart … 1 touching
            double top = Math.Max(a.Top, b.Top), bottom = Math.Min(a.Bottom, b.Bottom);
            double h = bottom - top, cy = (top + bottom) / 2;
            double midH = h * Math.Pow(k, 1.4) * 0.92;     // neck thickness in the middle
            if (midH < 2) continue;
            double endH = h * (0.45 + 0.55 * k);
            double x0 = a.Right - radius * 0.9, x1 = b.Left + radius * 0.9, mx = (x0 + x1) / 2;
            // A symmetric quadratic passes halfway between its ends and its control point,
            // so place the control so the curve's middle lands exactly on the neck thickness.
            double endTop = cy - endH / 2, midTop = cy - midH / 2;
            double ctrlTop = 2 * midTop - endTop, ctrlBottom = 2 * (cy + midH / 2) - (cy + endH / 2);
            var pts = new List<Point>(26);
            for (int s = 0; s <= 12; s++) pts.Add(Quad(new Point(x0, endTop), new Point(mx, ctrlTop), new Point(x1, endTop), s / 12.0));
            for (int s = 0; s <= 12; s++) pts.Add(Quad(new Point(x1, cy + endH / 2), new Point(mx, ctrlBottom), new Point(x0, cy + endH / 2), s / 12.0));
            result.Add(pts.ToArray());
        }
        return result;
    }

    private static Point Quad(Point p0, Point p1, Point p2, double t)
    {
        double u = 1 - t;
        return new Point(u * u * p0.X + 2 * u * t * p1.X + t * t * p2.X, u * u * p0.Y + 2 * u * t * p1.Y + t * t * p2.Y);
    }

    public static double Scale(IntPtr hwnd)
    {
        uint dpi = Native.GetDpiForWindow(hwnd);
        return dpi == 0 ? 1 : dpi / 96.0;
    }

    /// <summary>Forget the applied region so the next Apply sets it again (needed after the glass accent changes).</summary>
    public void Invalidate(IntPtr taskbar) => _applied.Remove(taskbar);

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
            if (_applied.Remove(taskbar)) ShellQueue.Post(taskbar, "rgn", () => Native.SetWindowRgn(taskbar, IntPtr.Zero, true));
            return;
        }

        string key = (rects == null ? "full" : string.Join(";", rects.Select(r => $"{r.X:0},{r.Y:0},{r.Width:0},{r.Height:0}")))
                     + $"|{radius:0}|" + (clip is Rect c ? $"{c.X:0},{c.Y:0},{c.Width:0},{c.Height:0}" : "-");
        bool lost = !HasRegion(taskbar); // Explorer drops the region when it resizes the bar
        if (!lost && _applied.TryGetValue(taskbar, out var prev) && prev == key) return;

        // Built on the worker too: a call replaced before it runs never makes its region.
        var copy = rects?.ToList();
        ShellQueue.Post(taskbar, "rgn", () =>
        {
            var region = BuildRegion(copy, radius, clip);
            if (Native.SetWindowRgn(taskbar, region, true) == 0) Native.DeleteObject(region); // on success Windows owns it
        });
        _applied[taskbar] = key;
    }

    private static IntPtr BuildRegion(List<Rect>? rects, double radius, Rect? clip)
    {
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
            foreach (var poly in Bridges(rects, radius))
            {
                var pts = poly.Select(p => new Native.POINT((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToArray();
                var part = Native.CreatePolygonRgn(pts, pts.Length, 2 /* WINDING */);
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
        return region;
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
                    try
                    {
                        var next = FindIslands(hwnd);
                        // While Start or Search is open the taskbar's automation tree briefly reports
                        // nothing, or one element spanning the whole bar. Keep the last good islands
                        // instead of turning the bar into one full-width slab.
                        if (_islands.TryGetValue(hwnd, out var prev) && prev.Count > 0 && Native.GetWindowRect(hwnd, out var bar))
                        {
                            double span(List<Rect> l) => l.Count == 0 ? 0 : l.Max(r => r.Right) - l.Min(r => r.Left);
                            bool collapsed = next.Count == 0 || (span(next) > bar.Width * 0.85 && span(prev) < bar.Width * 0.85);
                            if (collapsed) continue;
                        }
                        _islands[hwnd] = next;
                    }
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
