using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace LiquidBar;

/// <summary>
/// Springs taskbar islands between layouts. When an app opens or closes, islands glide
/// and stretch to their new size instead of jumping; new islands grow out of their
/// centre and vanished ones shrink away. As islands pass close to each other the
/// liquid bridges (see <see cref="TaskbarShapes.Bridges"/>) form and snap naturally.
/// </summary>
internal sealed class IslandAnimator
{
    private sealed class Edge
    {
        public double X, V, Target;
        public bool Step(double dt)
        {
            double a = (Target - X) * 240 - V * 26; // a touch under critical damping: slight liquid overshoot
            V += a * dt;
            X += V * dt;
            if (Math.Abs(Target - X) < 0.3 && Math.Abs(V) < 0.3) { X = Target; V = 0; return false; }
            return true;
        }
    }

    private sealed class Island
    {
        public readonly Edge L = new(), R = new();
        public double Top, Bottom;
        public bool Dying;
        public double Center => (L.Target + R.Target) / 2;
    }

    private readonly Dictionary<IntPtr, List<Island>> _bars = new();

    public bool Moving { get; private set; }

    public void Clear(IntPtr taskbar) => _bars.Remove(taskbar);

    public void SetTarget(IntPtr taskbar, IReadOnlyList<Rect> target)
    {
        if (!_bars.TryGetValue(taskbar, out var islands))
        {
            // First layout: no animation.
            _bars[taskbar] = target.Select(r => Make(r, r.Left, r.Right)).ToList();
            return;
        }

        var live = islands.Where(i => !i.Dying).OrderBy(i => i.L.Target).ToList();
        var sortedTarget = target.OrderBy(r => r.Left).ToList();
        if (live.Count == sortedTarget.Count && live.Zip(sortedTarget).All(p =>
                Math.Abs(p.First.L.Target - p.Second.Left) < 0.5 && Math.Abs(p.First.R.Target - p.Second.Right) < 0.5))
            return; // same layout as before: nothing to animate

        var unmatched = islands.Where(i => !i.Dying).ToList();
        var next = new List<Island>();
        foreach (var r in target.OrderBy(r => r.Left))
        {
            double c = (r.Left + r.Right) / 2;
            var best = unmatched.OrderBy(i => Math.Abs(i.Center - c)).FirstOrDefault();
            if (best != null && Math.Abs(best.Center - c) < Math.Max(r.Width, best.R.Target - best.L.Target) * 0.75 + 40)
            {
                unmatched.Remove(best);
                best.L.Target = r.Left; best.R.Target = r.Right; best.Top = r.Top; best.Bottom = r.Bottom;
                next.Add(best);
            }
            else
            {
                next.Add(Make(r, c, c)); // grows out of its centre
            }
        }
        foreach (var gone in unmatched)
        {
            gone.Dying = true;
            double c = (gone.L.X + gone.R.X) / 2;
            gone.L.Target = c; gone.R.Target = c;
            next.Add(gone);
        }
        foreach (var dying in islands.Where(i => i.Dying && !next.Contains(i))) next.Add(dying);
        _bars[taskbar] = next;
        Moving = true;
    }

    private static Island Make(Rect target, double fromL, double fromR)
    {
        var i = new Island { Top = target.Top, Bottom = target.Bottom };
        i.L.X = fromL; i.L.Target = target.Left;
        i.R.X = fromR; i.R.Target = target.Right;
        return i;
    }

    /// <summary>Advance all springs. Returns true while anything is still moving.</summary>
    public bool Step(double dt)
    {
        bool moving = false;
        foreach (var list in _bars.Values)
        {
            foreach (var i in list)
            {
                moving |= i.L.Step(dt);
                moving |= i.R.Step(dt);
            }
            list.RemoveAll(i => i.Dying && i.R.X - i.L.X < 1 && Math.Abs(i.L.V) < 1);
        }
        Moving = moving;
        return moving;
    }

    public List<Rect>? Current(IntPtr taskbar)
    {
        if (!_bars.TryGetValue(taskbar, out var islands)) return null;
        var rects = islands
            .Where(i => i.R.X - i.L.X > 0.5)
            .Select(i => new Rect(i.L.X, i.Top, i.R.X - i.L.X, i.Bottom - i.Top))
            .OrderBy(r => r.Left)
            .ToList();
        return rects.Count > 0 ? rects : null;
    }
}
