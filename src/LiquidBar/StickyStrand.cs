using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace LiquidBar;

/// <summary>
/// The thread of sticky water between the taskbar and a music island being pulled off it.
///
/// Modelled on how a sticky liquid (sugar water, syrup, slime) behaves when pulled apart:
///  * Tack: it holds for the first few pixels, then yields and flows.
///  * Volume is conserved, so the thread gets thinner as it gets longer (r ~ 1/sqrt(L)).
///  * Necking: the middle thins while it is stretched, faster the faster you pull, so a
///    slow pull strings out long and a yank snaps short.
///  * Rayleigh-Plateau: surface tension makes ripples travel along the thread; as it thins
///    they grow into a row of beads (beads-on-a-string).
///  * Pinch-off at the thinnest point. Both halves recoil with a bulb on the free end, every
///    bead becomes a falling droplet, and each droplet splashes (a small crown of droplets
///    bounces up) and sends ripples along the bar.
///  * The bar's surface is dragged up into a mound under the thread and the island's bottom
///    sags into it; on the snap the mound drops, rebounds and wobbles flat.
/// Coordinates are the island window's canvas DIPs; y grows downward (the taskbar is below).
/// </summary>
internal sealed class StickyStrand
{
    private const double L0 = 22;        // rest length the volume is measured against
    private const double R0 = 14;        // half-width of the thread's middle at rest
    private const double RBase = 28;     // meniscus foot on the taskbar
    private const double BreakR = 0.8;   // pinches off below this half-width
    private const double MaxLen = 380;   // never strings further than this
    private const double SP = 0.42;      // where the neck concentrates (0 taskbar … 1 card)
    private const double Gravity = 2400; // DIP/s²
    private const int N = 44;            // samples along the thread

    private sealed class Drop { public Point P; public Vector V; public double R; public bool Splashes, Bounced; public double Life = 1; }
    private sealed class Ripple { public double X, Age, Amp; }

    private double _thin = 1;            // necking factor: 1 healthy … 0 pinched
    private double _prevLen = -1;
    private double _time;
    private Point _mid; private Vector _midV; private bool _midInit;

    // After the break.
    private Point _b0, _c0, _t0;         // the thread's centreline when it snapped
    private double _len0, _rBreak;
    private double _low, _lowV, _up, _upV;
    private bool _merged;
    private readonly List<Drop> _drops = new();
    private readonly List<Ripple> _ripples = new();

    // The bar's mound and the island's sag.
    private double _stretch, _stretch0, _tentH, _tentV, _tentX;

    public bool Broken { get; private set; }

    /// <summary>Water, liquid chrome (heavy, mirror-bright, droplets bounce) or cartoon cloud (puffs that float off).</summary>
    public PullLook Look { get; set; } = PullLook.Water;
    private bool Cloud => Look == PullLook.Cloud;
    private bool Chrome => Look == PullLook.Chrome;

    /// <summary>0 … 1: how hard the intact thread pulls the card back toward the taskbar.</summary>
    public double Tension { get; private set; }

    /// <summary>True while the snapped halves, droplets and ripples are still moving.</summary>
    public bool Busy => Broken && (_low > 0.002 || Math.Abs(_lowV) > 0.05 || _up > 0.01 || _drops.Count > 0 ||
                                   Math.Abs(_tentH) > 0.3 || Math.Abs(_tentV) > 3 || _ripples.Any(r => Amp(r) > 0.3));

    public void Reset()
    {
        Broken = false;
        _thin = 1; _prevLen = -1; _midInit = false; Tension = 0;
        _stretch = 0; _tentH = _tentV = 0;
        _drops.Clear(); _ripples.Clear();
    }

    /// <summary>Advance the simulation. Returns true on the frame the thread snaps.</summary>
    public bool Step(double dt, Point b, Point t, bool pulling)
    {
        if (dt <= 0) return false;
        _time += dt;
        if (Broken) { StepBroken(dt, b); return false; }

        double L = Dist(b, t);
        if (_prevLen < 0) _prevLen = L;
        double rate = (L - _prevLen) / dt / Math.Max(L, L0);   // strain rate, 1/s
        _prevLen = L;
        double strain = L / L0 - 1;

        if (pulling && strain > 1.5)
        {
            // Rate-dependent: thinning grows faster than linearly with pull speed, so a slow
            // pull strings out long and a yank snaps short. A held stretch slowly drips.
            double v = Math.Max(0, rate * Math.Max(L, L0));   // pull speed, DIP/s
            _thin *= Math.Exp(-dt * (0.1 + 0.006 * v * (1 + v / 400)));
        }
        else
            _thin += (1 - _thin) * Math.Min(1, dt * (pulling ? 0.4 : 5)); // flows back together

        // How far the bar and the island are being dragged out of shape; lags a little.
        double stretchTo = Math.Clamp((L - L0) / 150, 0, 1) * (0.7 + 0.3 * _thin);
        _stretch += (stretchTo - _stretch) * Math.Min(1, dt * 12);
        Tension = Math.Clamp((L - L0) / 180, 0, 1) * Math.Clamp(_thin * 1.3, 0, 1);

        // The middle lags behind and sags when the card swings sideways.
        var target = new Point((b.X + t.X) / 2, (b.Y + t.Y) / 2 + Math.Abs(t.X - b.X) * 0.08);
        if (!_midInit) { _mid = target; _midV = default; _midInit = true; }
        var acc = (target - _mid) * 240 - _midV * 13;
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

    // Rayleigh-Plateau ripples: travelling waves along the thread that grow into beads as it thins.
    private double WaveCount(double L) => Math.Clamp(L / 46, 1, 7);
    private double WaveAmp => (Cloud ? 0.4 : 1) * (0.05 + 0.75 * Smooth(0.75, 0.15, _thin));
    private double Wave(double s, double L) => Math.Sin(2 * Math.PI * (s * WaveCount(L) - _time * 0.55));

    private void Break(Point b, Point t)
    {
        Broken = true;
        Tension = 0;
        _b0 = b; _t0 = t; _c0 = Control(b, t);
        _len0 = Dist(b, t);
        _rBreak = Math.Max(BreakR, RMid(_len0));
        _low = 1; _lowV = 0; _up = 1; _upV = 0; _merged = false;
        _stretch0 = _stretch;
        _tentH = TentHeight(1, _stretch); _tentV = -80;   // the bar's surface lets go and drops
        _tentX = TentX(b, t);
        _ripples.Clear();
        _ripples.Add(new Ripple { X = _tentX, Amp = (Cloud ? 0.5 : 1) * (5 + 15 * _stretch) });

        // Every bead on the thread becomes a droplet.
        _drops.Clear();
        double wa = WaveAmp;
        if (wa > 0.25)
        {
            double n = WaveCount(_len0), rm = RMid(_len0);
            for (int i = 0; i < 400; i++)
            {
                double s = i / 400.0;
                if (s < 0.12 || s > 0.9 || Math.Abs(s - SP) < 0.06) continue;
                double prev = Wave(s - 0.0025, _len0), here = Wave(s, _len0), next = Wave(s + 0.0025, _len0);
                if (here > prev && here >= next && here > 0.9)
                {
                    double r = Math.Clamp(1.2 + rm * 2 * wa + 3.6 * Smooth(0.7, 0.2, _thin), 1.6, 5.5);
                    _drops.Add(new Drop
                    {
                        P = Curve(_b0, _c0, _t0, s),
                        V = Cloud ? new Vector(_midV.X * 0.3 + Math.Sin(s * 40) * 30, -30 - 40 * s)
                                  : _midV * 0.3 + new Vector(0, s > SP ? -70 * (s - SP) : 0),
                        R = Cloud ? r * 2 + 4.5 : r, Splashes = Look == PullLook.Water,
                    });
                }
            }
        }
    }

    private void StepBroken(double dt, Point b)
    {
        // Taskbar half: underdamped, so it overshoots into the bar and bounces back up.
        _lowV += (-_low * 220 - _lowV * 6) * dt;
        _low += _lowV * dt;
        if (_low <= 0 && !_merged) { _merged = true; _tentV += 90 + Math.Abs(_lowV) * 20; _ripples.Add(new Ripple { X = _b0.X, Amp = 4 }); }
        if (_merged) { _low = Math.Max(0, _low); if (_low == 0) _lowV = 0; }

        // Card half: snaps up into the card fast (about 120 ms).
        _upV += (-_up * 700 - _upV * 30) * dt;
        _up = Math.Max(0, _up + _upV * dt);

        // The bar's surface: water is bouncy, so it dips, rebounds and wobbles flat.
        double tk = Chrome ? 320 : Cloud ? 150 : 240, tc = Chrome ? 8 : Cloud ? 13 : 7;   // chrome is heavy and springy; cloud is soft
        _tentV += (-_tentH * tk - _tentV * tc) * dt;
        _tentH += _tentV * dt;
        foreach (var r in _ripples) r.Age += dt;
        _ripples.RemoveAll(r => Amp(r) < 0.2);

        // Droplets fall; each one splashes into the bar.
        var landed = new List<Drop>();
        foreach (var d in _drops)
        {
            if (Cloud)
            {
                // Cloud puffs drift up, slow down and pop.
                d.V += new Vector(0, -70) * dt;
                d.V *= Math.Exp(-dt * 1.6);
                d.P += d.V * dt;
                d.Life -= dt * 0.8;
                continue;
            }
            d.V += new Vector(0, Chrome ? Gravity * 1.35 : Gravity) * dt;
            d.P += d.V * dt;
            if (d.P.Y + d.R >= b.Y - 2 && d.V.Y > 0) landed.Add(d);
        }
        _drops.RemoveAll(d => d.Life <= 0);
        foreach (var d in landed)
        {
            if (Chrome && !d.Bounced && d.R > 1.6)
            {
                // Mercury beads bounce once before they merge.
                d.Bounced = true;
                d.P = new Point(d.P.X, b.Y - 2 - d.R);
                d.V = new Vector(d.V.X * 0.7 + (d.P.X > _tentX ? 50 : -50), -d.V.Y * 0.34);
                _ripples.Add(new Ripple { X = d.P.X, Amp = d.R * 0.6 });
                continue;
            }
            _drops.Remove(d);
            _ripples.Add(new Ripple { X = d.P.X, Amp = d.R * 1.3 });
            _tentV += d.R * 8;
            if (d.Splashes && d.R > 2.2)
                for (int side = -1; side <= 1; side += 2)
                    _drops.Add(new Drop
                    {
                        P = new Point(d.P.X + side * d.R * 0.6, b.Y - 4),
                        V = new Vector(side * (70 + d.R * 12), -(150 + d.R * 20)),
                        R = Math.Max(1.1, d.R * 0.38), Splashes = false,
                    });
        }
    }

    private static double Amp(Ripple r) => r.Amp * Math.Exp(-r.Age * 2.6);

    /// <summary>
    /// Geometry to draw (liquid body and its highlights) and outlines for the window region.
    /// k scales thickness (0.5 resting drip … 1 pulled).
    /// </summary>
    public (Geometry? body, Geometry? shine, List<Point[]> outlines) Build(Point b, Point t, double tipHalf, double k)
    {
        var outlines = new List<Point[]>();
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        var shine = new GeometryGroup { FillRule = FillRule.Nonzero };

        if (!Broken)
        {
            double L = Dist(b, t);
            if (k < 0.02 || L < 1) return (null, null, outlines);
            var c = Control(b, t);
            double rm = RMid(L) * Math.Max(k, 0.5);
            double ell = Math.Clamp(10 / L, 0.03, 0.5);
            double hour = 1.3 * (1 - _thin);
            double wa = WaveAmp;
            Func<double, double> radius = s =>
            {
                double core = rm * (1 + hour * Sq((s - SP) / 0.32));
                // Ripples fade out toward the feet and vanish at the pinch point.
                double env = Smooth(0.05, 0.2, s) * Smooth(0.95, 0.8, s) * Smooth(0.0, 0.08, Math.Abs(s - SP));
                double w = Wave(s, L);
                core *= 1 + wa * env * w;
                // Beads: the crests swell into drops that stay round while the thread between them thins.
                core += env * Smooth(0.7, 0.2, _thin) * Math.Pow(Math.Max(0, w), 4) * 3.6;
                double foot = Math.Max(0, RBase * k - core) * Math.Exp(-s / ell);
                double cap = Math.Max(0, tipHalf * k - core) * Math.Exp(-(1 - s) / ell);
                return Math.Max(0.4, core) + foot + cap;
            };
            Thread(group, shine, outlines, b, c, t, 0, 1, radius, 0.12, 0.88);

            double sig = 24 + 40 * _stretch;
            var tx = TentX(b, t);
            double tentH = TentHeight(k, _stretch);
            Edge(group, shine, outlines, tx, b.Y - 2, sig * 3, -1, x => tentH * Gauss(x, sig) + Surface(x, tx, 1.2 * _stretch));
            // The island's bottom sags down into the thread.
            double sag = k * (2 + 15 * _stretch);
            double sagW = Math.Min(tipHalf * 0.85 + 12 * _stretch, 60);
            Edge(group, shine, outlines, t.X + (b.X - t.X) * 0.06, t.Y + 1, sagW * 3, +1, x => sag * Gauss(x, sagW));
            return (group, shine, outlines);
        }

        // Taskbar half: a stub from the foot up to its retracting free end, which carries a bulb.
        if (_low > 0.002)
        {
            double end = SP * _low;
            double stubLen = _len0 * end;
            double ell = Math.Clamp(16 / Math.Max(stubLen, 1), 0.04, 0.9) * end;
            double grow = 1 - _low;
            double core = _rBreak + (R0 * 0.55 - _rBreak) * grow;
            Func<double, double> radius = s => core + Math.Max(0, RBase * k - core) * Math.Exp(-s / Math.Max(ell, 1e-3));
            Thread(group, shine, outlines, _b0, _c0, _t0, 0, end, radius, end * 0.15, end * 0.9);
            AddDrop(group, shine, outlines, Curve(_b0, _c0, _t0, end), _rBreak + 1.2 + 5 * grow);
        }

        // The bar's surface wobbling flat, with ripples running out from the snap and every splash.
        {
            double sig = 24 + 40 * _stretch0;
            double lo = _tentX - sig * 3, hi = _tentX + sig * 3;
            foreach (var r in _ripples)
            {
                double dist = 30 + 230 * r.Age, ws = 10 + 16 * r.Age;
                lo = Math.Min(lo, r.X - dist - ws * 3);
                hi = Math.Max(hi, r.X + dist + ws * 3);
            }
            double tent = _tentH;
            double cx = (lo + hi) / 2;
            Edge(group, shine, outlines, cx, b.Y - 2, (hi - lo) / 2, -1, x =>
            {
                double X = cx + x;
                double h = tent * Gauss(X - _tentX, sig);
                foreach (var r in _ripples)
                {
                    double dist = 30 + 230 * r.Age, ws = 10 + 16 * r.Age, a = Amp(r);
                    h += a * (Gauss(X - r.X - dist, ws) + Gauss(X - r.X + dist, ws) + 0.6 * Gauss(X - r.X, 8) * Math.Exp(-r.Age * 9));
                }
                return h;
            }, 90);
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
            Func<double, double> radius = s => core + Math.Max(0, tipHalf * k - core) * Math.Exp(-(1 - s) / ell);
            Thread(group, shine, outlines, end, mid, t, 0, 1, radius, 0.1, 0.85);
            AddDrop(group, shine, outlines, end, _rBreak + 1.2 + 4 * (1 - _up));
            double sag = (2 + 15 * _stretch0) * _up;
            double sagW = Math.Min(tipHalf * 0.85 + 12 * _stretch0, 60);
            if (sag > 0.4) Edge(group, shine, outlines, t.X, t.Y + 1, sagW * 3, +1, x => sag * Gauss(x, sagW));
        }

        foreach (var d in _drops) AddDrop(group, shine, outlines, d.P, d.R * (Cloud ? Math.Min(1, d.Life / 0.3) : 1), d.V);
        return (group.Children.Count > 0 ? group : null, shine.Children.Count > 0 ? shine : null, outlines);
    }

    // ---------------------------------------------------------------- Liquid Glass scene

    public readonly record struct GlassBlob(double X, double Y, double Rx, double Ry);
    public readonly record struct GlassCap(Point A, double Ra, Point B, double Rb);

    /// <summary>
    /// Describe the thread as signed-distance primitives for the glass shader: capsules for the
    /// thread and stubs, ellipses for the bar's bulge, bulbs, beads, droplets and ripples. The
    /// shader melts them into the card with a smooth minimum, so it is all one piece of glass.
    /// Most important pieces first (the host keeps 3 capsules and 8 blobs).
    /// </summary>
    public void Scene(Point b, Point t, double tipHalf, double k, List<GlassBlob> blobs, List<GlassCap> caps)
    {
        if (!Broken)
        {
            double L = Dist(b, t);
            if (k < 0.02 || L < 1) return;
            var c = Control(b, t);
            double rm = Math.Max(0.9, RMid(L) * Math.Max(k, 0.5));
            var m = Curve(b, c, t, SP);
            caps.Add(new GlassCap(b, rm * 1.6 + 2, m, rm));
            caps.Add(new GlassCap(m, rm, t, Math.Min(tipHalf * k, rm * 1.8 + 3)));
            double tentH = TentHeight(k, _stretch);
            if (tentH > 0.5) blobs.Add(new GlassBlob(TentX(b, t), b.Y, 22 + 40 * _stretch, tentH));
            double wa = WaveAmp;
            if (wa > 0.3)
            {
                double n = WaveCount(L);
                for (int i = 0; i < 300 && blobs.Count < 6; i++)
                {
                    double s = i / 300.0;
                    if (s < 0.12 || s > 0.9 || Math.Abs(s - SP) < 0.06) continue;
                    double prev = Wave(s - 0.0033, L), here = Wave(s, L), next = Wave(s + 0.0033, L);
                    if (here > prev && here >= next && here > 0.85)
                    {
                        var p = Curve(b, c, t, s);
                        double r = rm * (1 + wa) + 3.2 * Smooth(0.7, 0.2, _thin);
                        blobs.Add(new GlassBlob(p.X, p.Y, r, r));
                    }
                }
            }
            return;
        }

        if (_low > 0.002)
        {
            double end = SP * _low, grow = 1 - _low;
            var tip = Curve(_b0, _c0, _t0, end);
            double core = _rBreak + (R0 * 0.55 - _rBreak) * grow;
            caps.Add(new GlassCap(_b0, core + 3, tip, core));
            double br = _rBreak + 1.2 + 5 * grow;
            blobs.Add(new GlassBlob(tip.X, tip.Y, br, br));
        }
        if (_up > 0.01)
        {
            var dir = _b0 - _t0;
            if (dir.Length > 0) dir.Normalize();
            var end = t + dir * (_len0 * (1 - SP) * _up);
            double core = _rBreak + (R0 * 0.5 - _rBreak) * (1 - _up);
            caps.Add(new GlassCap(t, Math.Min(tipHalf, core + 4), end, core));
            double br = _rBreak + 1.2 + 4 * (1 - _up);
            blobs.Add(new GlassBlob(end.X, end.Y, br, br));
        }
        if (_tentH > 0.4) blobs.Add(new GlassBlob(_tentX, b.Y, 22 + 40 * _stretch0, _tentH));
        foreach (var d in _drops)
        {
            double r = d.R * (Cloud ? Math.Min(1, d.Life / 0.3) * 1.2 : 1);
            double st = Cloud ? 1 : 1 + Math.Min(0.6, d.V.Length / 1400);
            blobs.Add(new GlassBlob(d.P.X, d.P.Y, r / Math.Sqrt(st), r * st));
        }
        foreach (var r in _ripples)
        {
            double a = Amp(r);
            if (a < 0.5) continue;
            double dist = 30 + 230 * r.Age, ws = 10 + 16 * r.Age;
            blobs.Add(new GlassBlob(r.X + dist, b.Y, ws * 1.3, a));
            blobs.Add(new GlassBlob(r.X - dist, b.Y, ws * 1.3, a));
        }
    }

    // ---------------------------------------------------------------- look-aware builders

    /// <summary>A thread along the curve: a smooth liquid ribbon, or a chain of cloud puffs.</summary>
    private void Thread(GeometryGroup g, GeometryGroup shine, List<Point[]> outlines, Point p0, Point p1, Point p2,
                        double s0, double s1, Func<double, double> r, double shineFrom, double shineTo)
    {
        if (!Cloud)
        {
            Add(g, outlines, Ribbon(p0, p1, p2, s0, s1, r));
            Streak(shine, p0, p1, p2, shineFrom, shineTo, r);
            return;
        }
        double s = s0;
        for (int i = 0; i < 90 && s <= s1 + 1e-6; i++)
        {
            var p = Curve(p0, p1, p2, s);
            // Clouds never get stringy: chunky balls of varied size, thinning only a little at the pinch.
            double rr = Math.Min(15, 5.5 + r(s) * 1.25) * (1 + 0.28 * Math.Sin(i * 2.7 + 0.6));
            Puff(g, shine, outlines, p, rr);
            double speed = Math.Max(1, (2 * (1 - s) * (p1 - p0) + 2 * s * (p2 - p1)).Length);
            s += Math.Max(4, rr * 0.95) / speed;
        }
    }

    /// <summary>A raised edge (the bar's surface, the island's sag): a smooth profile, or a row of cloud puffs.</summary>
    private void Edge(GeometryGroup g, GeometryGroup shine, List<Point[]> outlines, double cx, double y, double half, int dir,
                      Func<double, double> height, int m = 44)
    {
        if (!Cloud)
        {
            var pts = Profile(cx, y, half, dir, height, m);
            if (pts != null) Add(g, outlines, pts);
            return;
        }
        int i = 0;
        for (double x = -half; x <= half; i++)
        {
            double h = height(x);
            if (h < 1.2) { x += 6; continue; }
            double rr = Math.Min(22, 5 + h * 0.45) * (1 + 0.22 * Math.Sin(i * 2.1 + 1.3));
            Puff(g, shine, outlines, new Point(cx + x, y + dir * (h - rr * 0.8)), rr);
            x += Math.Max(6, rr * 0.9);   // spaced so each ball bulges out of the outline
        }
    }

    /// <summary>One cloud ball. Its highlight sits up and to the left; the outline ring is drawn by the host.</summary>
    private static void Puff(GeometryGroup g, GeometryGroup shine, List<Point[]> outlines, Point c, double r)
    {
        g.Children.Add(new EllipseGeometry(c, r, r));
        if (r > 2.6) shine.Children.Add(new EllipseGeometry(new Point(c.X - r * 0.22, c.Y - r * 0.26), r * 0.62, r * 0.56));
        var pts = new Point[12];
        for (int i = 0; i < 12; i++)
        {
            double a = i * Math.PI * 2 / 12;
            pts[i] = new Point(c.X + Math.Cos(a) * (r + 2.6), c.Y + Math.Sin(a) * (r + 2.6));
        }
        outlines.Add(pts);
    }

    // ---------------------------------------------------------------- geometry helpers

    private static double TentHeight(double k, double stretch) => k * (4 + 46 * stretch);
    private static double TentX(Point b, Point t) => b.X + (t.X - b.X) * 0.18;   // leans toward the pull
    private static double Gauss(double x, double sigma) => Math.Exp(-x * x / (2 * sigma * sigma));

    /// <summary>Small capillary ripples on the lifted water surface while it is being pulled.</summary>
    private double Surface(double x, double cx, double amp) =>
        amp * Gauss(x, 70) * Math.Sin(x / 7 - _time * 9);

    private static Point[]? Profile(double cx, double y, double half, int dir, Func<double, double> height, int m = 44)
    {
        var pts = new List<Point>(m + 3);
        double max = 0;
        for (int i = 0; i <= m; i++)
        {
            double x = -half + 2 * half * i / m;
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

    /// <summary>The bright specular streak a lit cylinder of water shows on one side.</summary>
    private static void Streak(GeometryGroup g, Point p0, Point p1, Point p2, double s0, double s1, Func<double, double> r)
    {
        if (s1 - s0 < 0.02) return;
        const int M = 30;
        var a = new Point[M + 1];
        var b = new Point[M + 1];
        for (int i = 0; i <= M; i++)
        {
            double s = s0 + (s1 - s0) * i / M;
            var p = Curve(p0, p1, p2, s);
            var tg = Tangent(p0, p1, p2, s);
            var n = new Vector(-tg.Y, tg.X);
            if (n.X > 0) n = -n;                 // light comes from the upper left
            double w = Math.Max(0.35, r(s));
            double taper = Math.Sin(Math.PI * i / M);
            double half = Math.Min(1.4, w * 0.16) * taper;
            var c = p + n * (w * 0.5);
            a[i] = c + n * half;
            b[i] = c - n * half;
        }
        var fig = new PathFigure { StartPoint = a[0], IsClosed = true, IsFilled = true };
        fig.Segments.Add(new PolyLineSegment(a[1..], true));
        fig.Segments.Add(new PolyLineSegment(b.Reverse(), true));
        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        g.Children.Add(geo);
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

    /// <summary>A water drop: stretched along its velocity when falling fast, with a highlight.</summary>
    private void AddDrop(GeometryGroup g, GeometryGroup shine, List<Point[]> outlines, Point c, double r, Vector v = default)
    {
        if (r < 0.3) return;
        if (Cloud)
        {
            // A little cartoon puff: three overlapping balls.
            Puff(g, shine, outlines, c, r);
            Puff(g, shine, outlines, c + new Vector(r * 0.85, r * 0.25), r * 0.72);
            Puff(g, shine, outlines, c + new Vector(-r * 0.8, r * 0.3), r * 0.66);
            return;
        }
        double speed = v.Length;
        double stretch = 1 + Math.Min(0.6, speed / 1400);
        double rx = r / Math.Sqrt(stretch), ry = r * stretch;
        double angle = speed > 1 ? Math.Atan2(v.X, v.Y) * 180 / Math.PI : 0;
        var e = new EllipseGeometry(c, rx, ry) { Transform = new RotateTransform(-angle, c.X, c.Y) };
        g.Children.Add(e);
        var pts = new Point[16];
        double a0 = -angle * Math.PI / 180, ca = Math.Cos(a0), sa = Math.Sin(a0);
        for (int i = 0; i < 16; i++)
        {
            double a = i * Math.PI * 2 / 16, x = Math.Cos(a) * rx, y = Math.Sin(a) * ry;
            pts[i] = new Point(c.X + x * ca - y * sa, c.Y + x * sa + y * ca);
        }
        outlines.Add(pts);
        if (r > 1.2) shine.Children.Add(new EllipseGeometry(new Point(c.X - r * 0.32, c.Y - r * 0.36), r * 0.26, r * 0.2));
    }

    private static double Dist(Point a, Point b) => (a - b).Length;
    private static double Sq(double x) => x * x;
    private static double Smooth(double e0, double e1, double x)
    {
        double t = Math.Clamp((x - e0) / (e1 - e0), 0, 1);
        return t * t * (3 - 2 * t);
    }
}
