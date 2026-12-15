using System;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LiquidBar;

/// <summary>Picks a vibrant accent from album art (hue histogram weighted by saturation).</summary>
internal static class AlbumColors
{
    public static readonly Color Fallback = Color.FromRgb(0x8E, 0xA8, 0xFF);

    public static Color Vibrant(BitmapSource? src)
    {
        if (src == null || src.PixelWidth == 0) return Fallback;
        try
        {
            var small = new TransformedBitmap(src, new ScaleTransform(24.0 / src.PixelWidth, 24.0 / src.PixelHeight));
            var bgra = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth, h = bgra.PixelHeight;
            var px = new byte[w * h * 4];
            bgra.CopyPixels(px, w * 4, 0);

            const int buckets = 18;
            var weight = new double[buckets];
            var r = new double[buckets];
            var g = new double[buckets];
            var b = new double[buckets];
            for (int i = 0; i < px.Length; i += 4)
            {
                double bb = px[i] / 255.0, gg = px[i + 1] / 255.0, rr = px[i + 2] / 255.0;
                ToHsv(rr, gg, bb, out var hue, out var sat, out var val);
                if (val < 0.18) continue;
                double wgt = sat * sat * val;
                int k = (int)(hue / 360 * buckets) % buckets;
                weight[k] += wgt;
                r[k] += rr * wgt;
                g[k] += gg * wgt;
                b[k] += bb * wgt;
            }

            int best = 0;
            for (int k = 1; k < buckets; k++) if (weight[k] > weight[best]) best = k;
            if (weight[best] < 1.5) return Fallback; // greyscale art

            ToHsv(r[best] / weight[best], g[best] / weight[best], b[best] / weight[best], out var hh, out var ss, out var vv);
            // Normalise so every accent reads well on dark glass.
            return FromHsv(hh, Math.Clamp(ss, 0.45, 0.85), Math.Clamp(vv, 0.78, 1.0));
        }
        catch
        {
            return Fallback;
        }
    }

    public static Color Deep(Color c)
    {
        ToHsv(c.R / 255.0, c.G / 255.0, c.B / 255.0, out var h, out var s, out _);
        return FromHsv(h, Math.Min(1, s * 0.9 + 0.1), 0.22);
    }

    public static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    private static void ToHsv(double r, double g, double b, out double h, out double s, out double v)
    {
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        v = max;
        s = max == 0 ? 0 : d / max;
        if (d == 0) h = 0;
        else if (max == r) h = 60 * (((g - b) / d) % 6);
        else if (max == g) h = 60 * ((b - r) / d + 2);
        else h = 60 * ((r - g) / d + 4);
        if (h < 0) h += 360;
    }

    private static Color FromHsv(double h, double s, double v)
    {
        double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0d),
            < 120 => (x, c, 0d),
            < 180 => (0d, c, x),
            < 240 => (0d, x, c),
            < 300 => (x, 0d, c),
            _ => (c, 0d, x),
        };
        return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }
}
