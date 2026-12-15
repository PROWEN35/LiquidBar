using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace LiquidBar;

/// <summary>
/// The sticky thread between the taskbar and a music island being pulled off it.
///
/// Modelled on how viscoelastic goo (honey, melted cheese, slime, pressure-sensitive
/// adhesive) behaves when you pull it apart:
///  * Tack: it holds for the first few pixels, then yields and flows.
///  * Volume is conserved, so the thread gets thinner as it gets longer (r ~ 1/sqrt(L)).
///  * Elasto-capillary necking: the middle thins exponentially while it is stretched,
///    faster the faster you pull. A slow pull strings out long; a yank snaps short.
///  * Beads-on-a-string: as the neck gets thin, fluid gathers into a small satellite bead.
///  * Pinch-off at the thinnest point, then both halves recoil. Each free end collects
///    fluid into a bulb as it retracts (Taylor-Culick rim), the taskbar half sinks back
///    into a wobbling dome and the bead falls back as a droplet.
/// Coordinates are the island window's canvas DIPs; y grows downward (the taskbar is below).
/// </summary>
internal sealed class StickyStrand
{
    private const double L0 = 22;        // rest length the volume is measured against
    private const double R0 = 15;        // half-width of the thread's middle at rest
    private const double RBase = 28;     // meniscus foot on the taskbar
    private const double BreakR = 0.9;   // pinches off below this half-width
    private const double MaxLen = 380;   // never strings further than this
    private const double SP = 0.42;      // where the neck concentrates (0 taskbar … 1 card)
    private const double SB = 0.56;      // where the satellite bead forms
    private const int N = 30;            // samples along the thread

    private double _thin = 1;            // necking factor: 1 healthy … 0 pinched
    private double _prevLen = -1;
    private double _bead;
    private Point _mid; private Vector _midV; private bool _midInit;

    // After the break.
    private Point _b0, _c0, _t0;         // the thread's centreline when it snapped
    private double _len0, _rBreak, _tip0;
    private double _low, _lowV, _up, _upV;
    private bool _merged;
    private double _wob, _wobV, _dome;

    // The taskbar's glass edge is dragged up into a tent under the thread, and the island's
    // bottom sags down into it. On the snap the tent drops, overshoots, wobbles, and sends
    // ripples running out along the bar's edge.
    private double _stretch, _stretch0, _tentH, _tentV, _tentX, _age, _wave0;
    private Point _drop; private Vector _dropV; private double _dropR;

    public bool Broken { get; private set; }

    /// <summary>0 … 1: how hard the intact thread pulls the card back toward the taskbar.</summary>
    public double Tension { get; private set; }

    /// <summary>True while the snapped halves are still recoiling.</summary>
    public bool Busy => Broken && (_low > 0.002 || Math.Abs(_lowV) > 0.05 || _up > 0.01 || _dropR > 0 ||
                                   Math.Abs(_tentH) > 0.3 || Math.Abs(_tentV) > 3 || WaveAmp > 0.3);

    private double WaveAmp => _wave0 * Math.Exp(-_age * 2.8);

    public void Reset()
    {
        Broken = false;
        _thin = 1; _prevLen = -1; _bead = 0; _midInit = false; Tension = 0;
        _dropR = 0; _dome = 0; _wob = _wobV = 0;
        _stretch = 0; _tentH = _tentV = 0; _wave0 = 0;
    }

    /// <summary>Advance the simulation. Returns true on the frame the thread snaps.</summary>
    public bool Step(double dt, Point b, Point t, bool pulling)
    {
        if (dt <= 0) return false;
        if (Broken) { StepBroken(dt, b); return false; }

        double L = Dist(b, t);
        if (_prevLen < 0) _prevLen = L;
        double rate = (L - _prevLen) / dt / Math.Max(L, L0);   // strain rate, 1/s
        _prevLen = L;
        double strain = L / L0 - 1;

        if (pulling && strain > 1.5)
        {
            // Rate-dependent: thinning grows faster than linearly with strain rate, so a slow
            // pull strings out long and a yank snaps short. A held stretch slowly creeps and drips.
            double v = Math.Max(0, rate * Math.Max(L, L0));   // pull speed, DIP/s
            _thin *= Math.Exp(-dt * (0.08 + 0.0056 * v * (1 + v / 400)));
        }
        else
            _thin += (1 - _thin) * Math.Min(1, dt * (pulling ? 0.4 : 5)); // heals as it flows back together

        _bead = Smooth(0.62, 0.22, _thin) * Smooth(70, 120, L);
        // How far the bar and the island are being dragged out of shape; viscous, so it lags a little.
        double stretchTo = Math.Clamp((L - L0) / 150, 0, 1) * (0.7 + 0.3 * _thin);
        _stretch += (stretchTo - _stretch) * Math.Min(1, dt * 12);
        Tension = Math.Clamp((L - L0) / 180, 0, 1) * Math.Clamp(_thin * 1.3, 0, 1);

        // The middle is viscous: it lags behind and sags a little when the card swings sideways.
        var target = new Point((b.X + t.X) / 2, (b.Y + t.Y) / 2 + Math.Abs(t.X - b.X) * 0.08);
        if (!_midInit) { _mid = target; _midV = default; _midInit = true; }
        var acc = (target - _mid) * 240 - _midV * 15;
        _midV += acc * dt;
        _mid += _midV * dt;

        if (pulling && (RMid(L) < BreakR || L > MaxLen))
        {
            Break(b, t);
            return true;
        }
        return false;
    }

    private double RMid(double L) => R0 * Math.Sqrt(L0 / Math.Max(L, L0)) * _thin;

    private void Break(Point b, Point t)
    {
        Broken = true;
        Tension = 0;
        _b0 = b; _t0 = t; _c0 = Control(b, t);
        _len0 = Dist(b, t);
        _rBreak = Math.Max(BreakR, RMid(_len0));
        _low = 1; _lowV = 0; _up = 1; _upV = 0; _merged = false;
        _wob = 0; _wobV = 0; _dome = 0;
        _stretch0 = _stretch;
        _tentH = TentHeight(1, _stretch); _tentV = -60;   // the bar's edge lets go and drops
        _tentX = TentX(b, t);
        _age = 0;
        _wave0 = 5 + 15 * _stretch;
        if (_bead > 0.25)
        {
            _drop = Curve(_b0, _c0, _t0, SB);
            _dropV = _midV * 0.35 + new Vector(0, -40);
            _dropR = 2 + 3.2 * _bead;
        }
        else _dropR = 0;
    }

    private void StepBroken(double dt, Point b)
    {
        // Taskbar half: underdamped, so it overshoots into the bar and bounces back up.
        _lowV += (-_low * 200 - _lowV * 6.5) * dt;
        _low += _lowV * dt;
        if (_low <= 0 && !_merged) { _merged = true; _tentV += 90 + Math.Abs(_lowV) * 20; }
        if (_merged) { _low = Math.Max(0, _low); if (_low == 0) _lowV = 0; }

        // Card half: snaps up into the card fast (about 120 ms).
        _upV += (-_up * 700 - _upV * 30) * dt;
        _up = Math.Max(0, _up + _upV * dt);

        // The torn edge of the bar: underdamped, so it dips, rebounds and wobbles flat.
        _tentV += (-_tentH * 240 - _tentV * 9) * dt;
        _tentH += _tentV * dt;
        _age += dt;

        // The satellite bead falls back and is swallowed by the dome.
        if (_dropR > 0)
        {
            _dropV += new Vector(0, 2400) * dt;
            _drop += _dropV * dt;
            if (_drop.Y + _dropR >= b.Y - 2)
            {
                _dropR = 0;
                _tentV += 70;
            }
        }
    }

    /// <summary>Geometry to draw and outlines for the window region. k scales thickness (0.5 resting drip … 1 pulled).</summary>
    public (Geometry? geo, List<Point[]> outlines) Build(Point b, Point t, double tipHalf, double k)
    {
        var outlines = new List<Point[]>();
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };

        if (!Broken)
        {
            double L = Dist(b, t);
            if (k < 0.02 || L < 1) return (null, outlines);
            var c = Control(b, t);
            double rm = RMid(L) * Math.Max(k, 0.5);
            double ell = Math.Clamp(10 / L, 0.03, 0.5);
            double hour = 1.3 * (1 - _thin);
            Add(group, outlines, Ribbon(b, c, t, 0, 1, s =>
            {
                double core = rm * (1 + hour * Sq((s - SP) / 0.32));
                double foot = Math.Max(0, RBase * k - core) * Math.Exp(-s / ell);
                double cap = Math.Max(0, tipHalf * k - core) * Math.Exp(-(1 - s) / ell);
                double bead = _bead * (2.2 + rm) * Math.Exp(-Sq((s - SB) / 0.05));
                return core + foot + cap + bead;
            }));
            var tb = TentX(b, t);
            double sig = 24 + 40 * _stretch;
            Add(group, outlines, Bump(tb, b.Y - 2, TentHeight(k, _stretch), sig, -1));
            // The island's bottom sags down into the thread.
            double sag = k * (2 + 15 * _stretch);
            Add(group, outlines, Bump(t.X + (b.X - t.X) * 0.06, t.Y + 1, sag, Math.Min(tipHalf * 0.85 + 12 * _stretch, 60), +1));
            return (group, outlines);
        }

        // Taskbar half: a stub from the foot up to its retracting free end, which carries a bulb.
        if (_low > 0.002)
        {
            double end = SP * _low;
            double stubLen = _len0 * end;
            double ell = Math.Clamp(16 / Math.Max(stubLen, 1), 0.04, 0.9) * end;
            double grow = 1 - _low;
            double core = _rBreak + (R0 * 0.55 - _rBreak) * grow;
            Add(group, outlines, Ribbon(_b0, _c0, _t0, 0, end, s =>
                core + Math.Max(0, RBase * k - core) * Math.Exp(-s / Math.Max(ell, 1e-3))));
            var tip = Curve(_b0, _c0, _t0, end);
            AddCircle(group, outlines, tip, _rBreak + 1.2 + 5 * grow);
        }

        // The bar's torn edge wobbling flat, with ripples running out both ways.
        {
            double sig = 24 + 40 * _stretch0;
            double amp = WaveAmp, dist = 40 + 240 * _age, ws = 12 + 18 * _age;
            double tent = _tentH;
            var pts = Profile(_tentX, b.Y - 2, sig * 3 + dist + ws * 3, -1, x =>
                tent * Math.Exp(-x * x / (2 * sig * sig)) +
                amp * (Math.Exp(-Sq(x - dist) / (2 * ws * ws)) + Math.Exp(-Sq(x + dist) / (2 * ws * ws))));
            if (pts != null) Add(group, outlines, pts);
        }

        // Card half: hangs from the card and snaps up into it.
        if (_up > 0.01)
        {
            var dir = _b0 - _t0;
            if (dir.Length > 0) dir.Normalize();
            double len = _len0 * (1 - SP) * _up;
            var end = t + dir * len;
            var mid = new Point((t.X + end.X) / 2, (t.Y + end.Y) / 2);
            double core = _rBreak + (R0 * 0.5 - _rBreak) * (1 - _up);
            double ell = Math.Clamp(14 / Math.Max(len, 1), 0.04, 0.9);
            Add(group, outlines, Ribbon(end, mid, t, 0, 1, s =>
                core + Math.Max(0, tipHalf * k - core) * Math.Exp(-(1 - s) / ell)));
            AddCircle(group, outlines, end, _rBreak + 1.2 + 4 * (1 - _up));
            double sag = (2 + 15 * _stretch0) * _up;
            if (sag > 0.4) Add(group, outlines, Bump(t.X, t.Y + 1, sag, Math.Min(tipHalf * 0.85 + 12 * _stretch0, 60), +1));
        }

        if (_dropR > 0) AddCircle(group, outlines, _drop, _dropR);
        return (group.Children.Count > 0 ? group : null, outlines);
    }

    // ---------------------------------------------------------------- geometry helpers

    private static double TentHeight(double k, double stretch) => k * (4 + 46 * stretch);
    private static double TentX(Point b, Point t) => b.X + (t.X - b.X) * 0.18;   // leans toward the pull

    /// <summary>A Gaussian bump on a horizontal edge: up (dir -1, the taskbar) or down (dir +1, the island).</summary>
    private static Point[] Bump(double cx, double y, double h, double sigma, int dir) =>
        Profile(cx, y, sigma * 3, dir, x => h * Math.Exp(-x * x / (2 * sigma * sigma))) ?? new[] { new Point(cx, y), new Point(cx + 1, y), new Point(cx, y + 1) };

    private static Point[]? Profile(double cx, double y, double half, int dir, Func<double, double> height)
    {
        const int M = 40;
        var pts = new List<Point>(M + 3);
        double max = 0;
        for (int i = 0; i <= M; i++)
        {
            double x = -half + 2 * half * i / M;
            double hgt = Math.Max(0, height(x));
            max = Math.Max(max, hgt);
            pts.Add(new Point(cx + x, y + dir * hgt));
        }
        if (max < 0.3) return null;
        // Close the shape a few pixels inside the edge so it merges with the bar / island.
        pts.Add(new Point(cx + half, y - dir * 4));
        pts.Add(new Point(cx - half, y - dir * 4));
        return pts.ToArray();
    }

    private Point Control(Point b, Point t)
    {
        var m = _midInit ? _mid : new Point((b.X + t.X) / 2, (b.Y + t.Y) / 2);
        // A quadratic through b, t whose midpoint (s = 0.5) is the lagging middle.
        return new Point(2 * m.X - (b.X + t.X) / 2, 2 * m.Y - (b.Y + t.Y) / 2);
    }

    private static Point Curve(Point p0, Point p1, Point p2, double s)
    {
        double u = 1 - s;
        return new Point(u * u * p0.X + 2 * u * s * p1.X + s * s * p2.X, u * u * p0.Y + 2 * u * s * p1.Y + s * s * p2.Y);
    }

    private static Vector Tangent(Point p0, Point p1, Point p2, double s)
    {
        var v = 2 * (1 - s) * (p1 - p0) + 2 * s * (p2 - p1);
        if (v.Length < 1e-6) v = p2 - p0;
        if (v.Length < 1e-6) v = new Vector(0, -1);
        v.Normalize();
        return v;
    }

    /// <summary>Closed outline of a thread along the curve between s0 and s1 with half-width r(s).</summary>
    private static Point[] Ribbon(Point p0, Point p1, Point p2, double s0, double s1, Func<double, double> r)
    {
        var left = new Point[N + 1];
        var right = new Point[N + 1];
        for (int i = 0; i <= N; i++)
        {
            double s = s0 + (s1 - s0) * i / N;
            var p = Curve(p0, p1, p2, s);
            var tg = Tangent(p0, p1, p2, s);
            var n = new Vector(-tg.Y, tg.X);
            double w = Math.Max(0.35, r(s));
            left[i] = p + n * w;
            right[i] = p - n * w;
        }
        var pts = new Point[(N + 1) * 2];
        for (int i = 0; i <= N; i++) { pts[i] = left[i]; pts[(N + 1) * 2 - 1 - i] = right[i]; }
        return pts;
    }

    private static void Add(GeometryGroup g, List<Point[]> outlines, Point[] pts)
    {
        var fig = new PathFigure { StartPoint = pts[0], IsClosed = true, IsFilled = true };
        fig.Segments.Add(new PolyLineSegment(pts[1..], true));
        var geo = new PathGeometry { FillRule = FillRule.Nonzero };
        geo.Figures.Add(fig);
        g.Children.Add(geo);
        outlines.Add(pts);
    }

    private static void AddCircle(GeometryGroup g, List<Point[]> outlines, Point c, double r)
    {
        g.Children.Add(new EllipseGeometry(c, r, r));
        outlines.Add(EllipsePts(c, r, r));
    }

    private static Point[] EllipsePts(Point c, double rx, double ry)
    {
        var pts = new Point[16];
        for (int i = 0; i < 16; i++)
        {
            double a = i * Math.PI * 2 / 16;
            pts[i] = new Point(c.X + Math.Cos(a) * rx, c.Y + Math.Sin(a) * ry);
        }
        return pts;
    }

    private static double Dist(Point a, Point b) => (a - b).Length;
    private static double Sq(double x) => x * x;
    private static double Smooth(double e0, double e1, double x)
    {
        double t = Math.Clamp((x - e0) / (e1 - e0), 0, 1);
        return t * t * (3 - 2 * t);
    }
}
