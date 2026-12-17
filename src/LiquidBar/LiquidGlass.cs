using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;

namespace LiquidBar;

/// <summary>
/// Apple-style Liquid Glass, rendered on the GPU.
///
/// The glass is one signed-distance shape (a rounded card, plus capsules and blobs that
/// melt into it with a smooth minimum, so pull-off threads and droplets are the same
/// material). A pixel shader lenses the real desktop pixels behind it:
///  * near-clear body, no grey fill;
///  * quarter-circle bevel, normals from the bevel's height gradient;
///  * refraction pulls the backdrop toward the centre, strongest at the rim (no colour fringe);
///  * Blinn-Phong highlights from a top-left key light and a faint bottom-right fill,
///    a Fresnel rim and a crisp top-lit edge line;
///  * a soft contact shadow outside.
/// The backdrop is grabbed with GDI from the screen behind the window; the window marks
/// itself WDA_EXCLUDEFROMCAPTURE so it never captures itself.
/// </summary>
internal static class LiquidGlass
{
    public const string Shader = @"
sampler2D bg : register(s0);
sampler2D frostTex : register(s1);   // the same backdrop, 4x smaller: bilinear upsampling = smooth blur
float4 C0   : register(c0);   // bbox x, y, w, h (DIPs): the area this element covers
float4 CARD : register(c1);   // card x, y, w, h
float4 C2   : register(c2);   // card radius, bevel width, refraction px, smooth-min k
float4 C3   : register(c3);   // look (0 glass, 1 chrome, 2 cloud), alpha, dim, frost px
float4 C4   : register(c4);   // time, ready, look on card/islands too (taskbar), 0
float4 B[8] : register(c5);   // blobs: x, y, rx, ry (rx <= 0 off)
float4 CAP[6] : register(c13);// capsules: (ax, ay, ra, on) (bx, by, rb, 0)
float4 BOX[4] : register(c19);// extra rounded boxes (taskbar islands): x, y, w, h (w <= 0 off); radius = C2.x
float4 SRC  : register(c23);  // backdrop source: mode (0 under the pixel, 1 just outside the shape, 2 the strip above the bar, 3+k the strip below the shape squeezed by k), bar top y, margin, music level

float sdBox(float2 p, float2 b, float r) { float2 q = abs(p) - b + r; return length(max(q, 0)) + min(max(q.x, q.y), 0) - r; }
float sdEll(float2 p, float2 r) { r = max(r, 0.5); float k0 = length(p / r); float k1 = length(p / (r * r)); return k0 * (k0 - 1) / max(k1, 1e-4); }
float sdCap(float2 p, float2 a, float2 b, float ra, float rb)
{
    float2 pa = p - a, ba = b - a;
    float h = saturate(dot(pa, ba) / max(dot(ba, ba), 1e-3));
    return length(pa - ba * h) - lerp(ra, rb, h);
}
float smin(float a, float b, float k) { k = max(k, 1e-3); float h = saturate(0.5 + 0.5 * (b - a) / k); return lerp(b, a, h) - k * h * (1 - h); }

float boxD(float4 b, float2 p)
{
    float2 hs = b.zw * 0.5;
    return sdBox(p - b.xy - hs, hs, min(C2.x, min(hs.x, hs.y)));
}

// The content area (card or islands), hard union: used for frost and dimming.
float cardD(float2 p)
{
    float d = CARD.z > 0 ? boxD(CARD, p) : 1e5;
    [loop] for (int i = 0; i < 4; i++) if (BOX[i].z > 0) d = min(d, boxD(BOX[i], p));
    return d;
}

float scene(float2 p)
{
    float k = C2.w;
    float d = CARD.z > 0 ? boxD(CARD, p) : 1e5;
    // Islands melt into each other like liquid when they are close.
    [loop] for (int b = 0; b < 4; b++) if (BOX[b].z > 0) d = smin(d, boxD(BOX[b], p), k);
    [loop] for (int i = 0; i < 3; i++)
    {
        float4 a = CAP[i * 2];
        float4 b = CAP[i * 2 + 1];
        if (a.w > 0) d = smin(d, sdCap(p, a.xy, b.xy, a.z, b.z), k);
    }
    [loop] for (int j = 0; j < 8; j++)
    {
        float4 e = B[j];
        if (e.z > 0) d = smin(d, sdEll(p - e.xy, e.zw), k * 0.75);
    }
    // Music: the surface shivers with the sound (taskbar only; level is 0 elsewhere).
    if (SRC.w > 0.002) d -= SRC.w * 2.6 * sin(p.x * 0.11 - C4.x * 14.0) * (0.6 + 0.4 * sin(p.x * 0.023 + C4.x * 3.0));
    return d;
}

float bevel(float d, float bw) { float t = clamp(-d, 0, bw); return sqrt(max(t * (2 * bw - t), 0)); }

float3 tap(float2 p) { return tex2Dlod(bg, float4(saturate((p - C0.xy) / C0.zw), 0, 0)).rgb; }
float3 ftap(float2 p) { return tex2Dlod(frostTex, float4(saturate((p - C0.xy) / C0.zw), 0, 0)).rgb; }

#if LOOK == 1
// ---- Liquid chrome: a mirror in a photo studio, with a holographic thin-film sheen.
float3 studio(float3 r)
{
    float up = -r.y;
    float v = 0.015;
    v += smoothstep(0.0, 0.95, up) * 0.30;                                     // soft sky above
    v += exp(-pow((up - 0.58) / 0.07, 2)) * 1.7;                               // long softbox overhead
    v += exp(-pow((r.x - 0.62) / 0.08, 2)) * smoothstep(-0.7, 0.3, up) * 1.15; // tall strip light, right
    v += exp(-pow((r.x + 0.78) / 0.11, 2)) * 0.55;                             // fill, left
    v += exp(-pow((up + 0.5) / 0.09, 2)) * 0.22;                               // floor bounce
    return v.xxx;
}
float star(float2 q, float t)
{
    float tw = 0.35 + 0.65 * pow(0.5 + 0.5 * sin(t), 3);
    return tw * (exp(-abs(q.x) / 0.8) * exp(-abs(q.y) / 16) + exp(-abs(q.y) / 0.8) * exp(-abs(q.x) / 16) + exp(-dot(q, q) / 8) * 1.4);
}
float sparkles(float2 p)
{
    float s = 0;
    if (CARD.z > 0 && C4.z > 0.5) s += star(p - float2(CARD.x + CARD.z * 0.15, CARD.y + 2), C4.x * 1.3);
    [loop] for (int i = 0; i < 4; i++)
        if (BOX[i].z > 0) s += star(p - float2(BOX[i].x + BOX[i].z * 0.16, BOX[i].y + 3), C4.x * 1.3 + i * 2.1);
    return s;
}
float3 chrome(float2 p, float d, float3 N, float2 sp)
{
    // A liquid surface: slow ripples bend the reflections.
    float t = C4.x;
    N = normalize(float3(N.xy * 2.4, N.z));                 // chrome reads as strongly curved, blown-glass metal
    N = normalize(N + float3(sin(p.x * 0.05 + t * 0.8) * 0.18, sin(p.y * 0.11 - t * 0.6 + p.x * 0.025) * 0.12, 0));
    float3 R = 2 * N.z * N - float3(0, 0, 1);
    // Classic chrome: bright sky above a sharp dark horizon, darker ground below. The horizon
    // bends with the surface, which is what makes chrome read as liquid metal.
    // Horizon through the middle, rolling along the bar like a liquid surface.
    // Dark polished chrome: the bright sky only catches the upper rim, so white taskbar text
    // and icons stay readable on the dark metal, with reflections rolling along the bar.
    float u = -R.y * 1.3 - 0.95 + sin(R.x * 2.6 + t * 0.35) * 0.10
            + sin(p.x * 0.031 + t * 0.45) * 0.14 + sin(p.x * 0.083 - t * 0.7) * 0.05;
    float sky = lerp(0.70, 1.0, smoothstep(0.02, 0.5, u));
    float ground = lerp(0.07, 0.30, smoothstep(-0.12, -1.3, u)) + 0.10 * pow(0.5 + 0.5 * sin(u * 9 + p.x * 0.02), 6);
    float horizon = smoothstep(-0.05, 0.035, u);            // 0 ground .. 1 sky, crisp
    float v = lerp(ground, sky, horizon);
    v *= 1 - 0.88 * exp(-pow((u + 0.005) / 0.028, 2));        // the thin dark horizon line
    v += exp(-pow((R.x - 0.55) / 0.06, 2)) * 0.6 * horizon;   // a tall strip light
    v += 0.22 * exp(-pow((u + 0.55 - 0.15 * sin(p.x * 0.019 + t * 0.3)) / 0.05, 2));   // a soft reflection line across the dark body
    float3 c = v * float3(0.93, 0.94, 1.0);
    c = lerp(c, tap(sp + N.xy * 12), 0.12);                   // a hint of what is around it
    // Holographic thin-film sheen where light meets dark, like oil on polished silver.
    float edgeBand = exp(-pow((u - 0.02) / 0.09, 2)) * (1 - pow(1 - saturate(N.z), 2));   // not on the steep corners
    float3 iri = 0.5 + 0.5 * cos(6.2832 * (u * 2.2 + R.x * 0.8 + float3(0, 0.33, 0.67)));
    c = lerp(c, c * (0.55 + iri * 0.9), saturate(edgeBand) * 0.4);
    float3 H = normalize(normalize(float3(-0.4, -0.8, 1)) + float3(0, 0, 1));
    c += pow(saturate(dot(N, H)), 300) * 2.5;
    c += smoothstep(1.2, 0.2, -d) * 0.35;                     // crisp lit edge
    return saturate(c);
}
#endif

#if LOOK == 2
// ---- Clouds: billowing cumulus, lit from above with soft self-shadowing.
float hash2(float2 p) { return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453); }
float vnoise(float2 p)
{
    float2 i = floor(p), f = frac(p);
    f = f * f * (3 - 2 * f);
    float a = hash2(i), b = hash2(i + float2(1, 0)), c = hash2(i + float2(0, 1)), e = hash2(i + float2(1, 1));
    return lerp(lerp(a, b, f.x), lerp(c, e, f.x), f.y);
}
float billow(float2 p)
{
    float s = 0, a = 0.55;
    [loop] for (int i = 0; i < 3; i++) { s += a * (1 - abs(vnoise(p) * 2 - 1)); p = p * 2.07 + 9.7; a *= 0.45; }
    return s;
}
float fbm(float2 p)
{
    float s = 0, a = 0.5;
    [loop] for (int i = 0; i < 4; i++) { s += a * vnoise(p); p = p * 2.03 + 17.1; a *= 0.5; }
    return s;
}
#endif

// Where to read the backdrop. The glass shows up in screenshots and screen sharing, so its own
// pixels are in the captured image: read only what is outside the shape (or above the bar).
float2 srcPoint(float2 p, float d, float2 grad)
{
    if (SRC.x > 2.5) return float2(p.x, SRC.y + SRC.z + (SRC.y - p.y) * (SRC.x - 3));   // strip below, squeezed (top-edge island)
    if (SRC.x > 1.5) return float2(p.x, SRC.y - SRC.z - (p.y - SRC.y) * 0.8);
    if (SRC.x > 0.5) return p + grad * (max(-d, 0) + SRC.z);
    return p;
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 p = C0.xy + uv * C0.zw;
    float d = scene(p);
    float alpha = C3.y;
#if LOOK == 2
    float margin = 24;   // billows reach past the shape
#else
    float margin = 0.5;
#endif

    if (d > margin)
    {
#if LOOK == 1
        // Chrome glows softly and twinkles.
        float gl = (exp(-d / 4.0) * 0.30 + exp(-d / 15.0) * 0.13) * alpha;
        float sp = saturate(sparkles(p)) * alpha;
        return float4(saturate(float3(0.86, 0.87, 1.0) * gl + sp), saturate(gl + sp));
#elif LOOK == 2
        return float4(0, 0, 0, 0);
#else
        // Soft contact shadow under the glass.
        float ds = max(scene(p - float2(0, 7)), 0);
        float sh = (exp(-ds * ds / 400.0) * 0.20 + exp(-ds / 2.5) * 0.10) * alpha;
        return float4(0, 0, 0, sh);
#endif
    }
    if (C4.y < 0.5) return float4(0, 0, 0, 0);   // no backdrop yet: draw nothing rather than black

    float bw = C2.y;
    float h  = bevel(d, bw);
    float sx = scene(p + float2(1, 0)), sy = scene(p + float2(0, 1));
    float hx = bevel(sx, bw);
    float hy = bevel(sy, bw);
    float2 grad = float2(sx - d, sy - d);
    grad = grad / max(length(grad), 1e-4);            // points out of the shape
    float2 sp = srcPoint(p, d, grad);
    float2 g = float2(hx - h, hy - h);            // height gradient, points inward
    float3 N = normalize(float3(-g * 1.15, 1));     // N.xy points outward on the bevel
    float edge = 1 - saturate(-d / bw);            // 1 at the rim, 0 on the flat top
    float3 V = float3(0, 0, 1);

    // Lensing: pull the backdrop toward the centre, strongest on the rim. No colour fringe.
    float2 off = -N.xy * C2.z;
    float3 col = tap(sp + off);

    float cardW = 1 - smoothstep(2, 16, cardD(p));      // 1 on the card, 0 on threads / drops

    // Frost under the card so its text stays readable (Apple's regular glass); threads stay clear.
    float fr = C3.w * cardW;
    if (fr > 0.01)
    {
        float2 q = sp + off;
        float3 f = ftap(q) * 0.4 + (ftap(q + float2(3, 1)) + ftap(q - float2(3, 1)) + ftap(q + float2(-1, 3)) + ftap(q - float2(-1, 3))) * 0.15;
        col = lerp(col, f, saturate(fr));
    }

    // Vibrancy: Apple glass reads slightly brighter and more saturated than what is behind it.
    float lum = dot(col, float3(0.299, 0.587, 0.114));
    col = lerp(lum.xxx, col, 1.18) * 1.04;

    // Dim under the card's text, more over bright backdrops so white text always reads.
    col *= 1 - (C3.z + 0.28 * smoothstep(0.45, 0.85, lum)) * cardW;

    // Lights: key from the top-left, faint fill from the bottom-right (y grows downward).
    float3 L1 = normalize(float3(-0.45, -0.8, 1.0));
    float3 L2 = normalize(float3(0.5, 0.7, 1.0));
    float spec = pow(saturate(dot(N, normalize(L1 + V))), 80) * 0.95
               + pow(saturate(dot(N, normalize(L2 + V))), 50) * 0.30;
    float fres = pow(1 - saturate(N.z), 3);
    float topLit = saturate(0.35 - N.y * 0.9 - N.x * 0.25);
    float rimLine = smoothstep(1.7, 0.3, -d) * (0.25 + 0.75 * topLit);
    float innerGlow = smoothstep(7, 0, -d) * 0.05;

    float3 glass = col;
    glass = lerp(glass, float3(1, 1, 1), fres * 0.22);
    glass += spec + rimLine * 0.55 + innerGlow;

    // Where the material applies: everywhere on the taskbar, only the threads on the music island.
    float lookW = 1 - cardW * (1 - C4.z);


    float3 outc = glass;
    float a = saturate(0.5 - d) * alpha;
#if LOOK == 1
    float3 ch = chrome(p, d, N, sp) + sparkles(p);
    outc = lerp(glass, ch, lookW);
#elif LOOK == 2
    float t = C4.x;
    // Big, soft cumulus lumps (low frequency), so a thin bar reads as a bank of cloud, not static.
    float2 q = p * 0.028 + float2(t * 0.02, 0);
    float bl = billow(q);
    float dc = d - (bl * 15 - 5);                      // lumps bulge out past the shape
    float ca = smoothstep(4, -6, dc);                  // soft, fluffy edge
    float b1 = billow(q + float2(0.0, -0.18));         // a step toward the light (up)
    float lit = saturate(0.55 + (bl - b1) * 1.8);      // lumps facing up catch the light
    // Like a cumulus photo: grey bodies, bright billowing tops catching the sun. Keeps white
    // taskbar text and icons readable on top of it.
    float topLight = smoothstep(0.25, -0.85, N.y);                 // the upper rim faces the light
    float rimNear = smoothstep(-9, 1, dc);                          // close to the cloud's outline
    float det = fbm(p * 0.07 + t * 0.03);
    float body = 0.34 + (lit - 0.5) * 0.30 + (det - 0.5) * 0.12;    // soft lumpy grey interior
    float shade = saturate(body + topLight * rimNear * 0.62 + topLight * 0.12);
    float3 cl = lerp(float3(0.13, 0.14, 0.16), float3(0.97, 0.97, 0.98), shade);
    outc = lerp(glass, cl, lookW);
    a = lerp(saturate(0.5 - d), ca, lookW) * alpha;
#endif
    outc *= 1 + SRC.w * 0.15;                           // and pulses a little brighter
    return float4(saturate(outc) * a, a);
}
";

    // ---------------------------------------------------------------- compile

    [ComImport, Guid("8BA5FB08-5195-40e2-AC58-0D989C3A0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3DBlob
    {
        [PreserveSig] IntPtr GetBufferPointer();
        [PreserveSig] UIntPtr GetBufferSize();
    }

    [DllImport("d3dcompiler_47.dll")]
    private static extern int D3DCompile(byte[] src, UIntPtr size, string? name, IntPtr defines, IntPtr include,
        [MarshalAs(UnmanagedType.LPStr)] string entry, [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1, uint flags2, out ID3DBlob? code, out ID3DBlob? errors);

    private static readonly PixelShader?[] _shaders = new PixelShader?[3];
    private static readonly bool[] _tried = new bool[3];
    public static string? Error { get; private set; }

    /// <summary>The glass shader, or null if this machine can't build it (then the old look is kept).</summary>
    public static PixelShader? Compile() => Compile(PullLook.Water);

    /// <summary>The shader for a material: glass (water), liquid chrome or clouds. Glass is used if the others fail.</summary>
    public static PixelShader? Compile(PullLook look)
    {
        int i = (int)look;
        if (_tried[i]) return _shaders[i] ?? (i == 0 ? null : Compile(PullLook.Water));
        _tried[i] = true;
        try
        {
            var red = i > 0 && Environment.GetEnvironmentVariable("LIQUIDBAR_REDTEST") == "1" ? "#define REDTEST 1\n" : "";
            var src = Encoding.ASCII.GetBytes("#define LOOK " + i + "\n" + red + Shader);
            int hr = D3DCompile(src, (UIntPtr)src.Length, "glass", IntPtr.Zero, IntPtr.Zero, "main", "ps_3_0",
                1u << 15 /* OPTIMIZATION_LEVEL3 */, 0, out var code, out var errors);
            if (hr < 0 || code == null)
            {
                Error = errors != null ? Marshal.PtrToStringAnsi(errors.GetBufferPointer()) : $"hr 0x{hr:X8}";
                App.Log(new Exception($"Glass shader ({look}): " + Error));
                return i == 0 ? null : Compile(PullLook.Water);
            }
            var bytes = new byte[(int)code.GetBufferSize()];
            Marshal.Copy(code.GetBufferPointer(), bytes, 0, bytes.Length);
            if (Environment.GetEnvironmentVariable("LIQUIDBAR_DEBUG_GLASS") == "1")
                App.Log(new Exception($"dbg compiled {look}: {bytes.Length} bytes"));
            var ps = new PixelShader();
            ps.SetStreamSource(new MemoryStream(bytes));
            _shaders[i] = ps;
            return ps;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            App.Log(ex);
            return i == 0 ? null : Compile(PullLook.Water);
        }
    }

    // ---------------------------------------------------------------- capture exclusion

    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    public const uint WDA_NONE = 0, WDA_EXCLUDEFROMCAPTURE = 0x11;

    /// <summary>Hide a window from screen capture (including our own backdrop grabs).</summary>
    public static bool Exclude(IntPtr hwnd, bool exclude = true) =>
        hwnd != IntPtr.Zero && SetWindowDisplayAffinity(hwnd, exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
}

/// <summary>The glass shader as a WPF effect; constants are Point4D registers.</summary>
internal sealed class GlassEffect : ShaderEffect
{
    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(GlassEffect), 0, SamplingMode.Bilinear);
    public static readonly DependencyProperty FrostProperty = RegisterPixelShaderSamplerProperty("Frost", typeof(GlassEffect), 1, SamplingMode.Bilinear);
    private static readonly DependencyProperty[] Regs = new DependencyProperty[24];

    static GlassEffect()
    {
        for (int i = 0; i < Regs.Length; i++)
            Regs[i] = DependencyProperty.Register("C" + i, typeof(Point4D), typeof(GlassEffect),
                new UIPropertyMetadata(new Point4D(), PixelShaderConstantCallback(i)));
    }

    public GlassEffect(PixelShader shader)
    {
        PixelShader = shader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(FrostProperty);
        for (int i = 0; i < Regs.Length; i++) UpdateShaderValue(Regs[i]);
    }

    public Brush Input { get => (Brush)GetValue(InputProperty); set => SetValue(InputProperty, value); }

    /// <summary>Switch material (each look is its own compiled shader).</summary>
    public void Use(PixelShader? ps)
    {
        if (ps == null || ReferenceEquals(PixelShader, ps)) return;
        PixelShader = ps;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(FrostProperty);
        for (int i = 0; i < Regs.Length; i++) UpdateShaderValue(Regs[i]);
    }

    public static double Now => Environment.TickCount64 / 1000.0 % 1000;
    public Brush Frost { get => (Brush)GetValue(FrostProperty); set => SetValue(FrostProperty, value); }

    public void Set(int register, double x, double y, double z, double w)
    {
        var v = new Point4D(x, y, z, w);
        if ((Point4D)GetValue(Regs[register]) != v) SetValue(Regs[register], v);
    }
}

/// <summary>
/// Grabs the screen pixels behind a glass window on a background thread (GDI BitBlt; the
/// window itself is excluded from capture), about 40 times a second.
/// </summary>
internal sealed class BackdropCapture : IDisposable
{
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    private readonly Thread _thread;
    private readonly object _lock = new();
    private volatile bool _run = true, _paused;
    private Int32Rect _want;
    private bool _hasWant;
    private int _inFlight;

    /// <summary>Called on the capture thread with BGRA pixels for the requested screen rect.</summary>
    public event Action<byte[], byte[], int, int, Int32Rect>? Frame;

    public BackdropCapture()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "LiquidGlass backdrop", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    public void Request(Int32Rect screenRect) { lock (_lock) { _want = screenRect; _hasWant = screenRect.Width > 0 && screenRect.Height > 0; } }
    public void Stop() { lock (_lock) _hasWant = false; }
    public bool Paused { get => _paused; set => _paused = value; }

    /// <summary>The UI thread calls this once it has consumed a frame.</summary>
    public void Consumed() => Interlocked.Exchange(ref _inFlight, 0);

    private void Loop()
    {
        IntPtr memDc = IntPtr.Zero, dib = IntPtr.Zero, bits = IntPtr.Zero;
        int bw = 0, bh = 0;
        var sw = new System.Diagnostics.Stopwatch();
        while (_run)
        {
            Int32Rect r; bool has;
            lock (_lock) { r = _want; has = _hasWant; }
            if (!has || _paused || Volatile.Read(ref _inFlight) != 0) { Thread.Sleep(8); continue; }
            sw.Restart();
            try
            {
                if (r.Width != bw || r.Height != bh || memDc == IntPtr.Zero)
                {
                    if (dib != IntPtr.Zero) DeleteObject(dib);
                    if (memDc == IntPtr.Zero) { var sdc0 = GetDC(IntPtr.Zero); memDc = CreateCompatibleDC(sdc0); ReleaseDC(IntPtr.Zero, sdc0); }
                    var bi = new BITMAPINFOHEADER { biSize = 40, biWidth = r.Width, biHeight = -r.Height, biPlanes = 1, biBitCount = 32 };
                    dib = CreateDIBSection(memDc, ref bi, 0, out bits, IntPtr.Zero, 0);
                    SelectObject(memDc, dib);
                    bw = r.Width; bh = r.Height;
                }
                var sdc = GetDC(IntPtr.Zero);
                BitBlt(memDc, 0, 0, r.Width, r.Height, sdc, r.X, r.Y, 0x00CC0020 /* SRCCOPY */);
                ReleaseDC(IntPtr.Zero, sdc);
                var buf = new byte[r.Width * r.Height * 4];
                Marshal.Copy(bits, buf, 0, buf.Length);
                // GDI leaves alpha at 0; the shader only reads RGB, but make it opaque for safety.
                for (int i = 3; i < buf.Length; i += 4) buf[i] = 255;
                // A 4x smaller copy, box-filtered then lightly blurred: the shader's frost.
                int sw2 = Math.Max(1, r.Width / 4), sh2 = Math.Max(1, r.Height / 4);
                var small = new byte[sw2 * sh2 * 4];
                for (int y = 0; y < sh2; y++)
                    for (int x = 0; x < sw2; x++)
                    {
                        int b0 = 0, g0 = 0, r0 = 0;
                        for (int yy = 0; yy < 4; yy++)
                        {
                            int row = ((y * 4 + yy) * r.Width + x * 4) * 4;
                            for (int xx = 0; xx < 4; xx++) { int o = row + xx * 4; b0 += buf[o]; g0 += buf[o + 1]; r0 += buf[o + 2]; }
                        }
                        int so = (y * sw2 + x) * 4;
                        small[so] = (byte)(b0 >> 4); small[so + 1] = (byte)(g0 >> 4); small[so + 2] = (byte)(r0 >> 4); small[so + 3] = 255;
                    }
                BoxBlur(small, sw2, sh2);
                BoxBlur(small, sw2, sh2);
                Interlocked.Exchange(ref _inFlight, 1);
                Frame?.Invoke(buf, small, sw2, sh2, r);
            }
            catch { Thread.Sleep(50); }
            int wait = 24 - (int)sw.ElapsedMilliseconds;
            if (wait > 0) Thread.Sleep(wait);
        }
        if (dib != IntPtr.Zero) DeleteObject(dib);
        if (memDc != IntPtr.Zero) DeleteDC(memDc);
    }

    private static void BoxBlur(byte[] px, int w, int h)
    {
        var tmp = new byte[px.Length];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int c = 0; c < 3; c++)
                {
                    int s = 0, n = 0;
                    for (int d = -1; d <= 1; d++) { int xx = x + d; if (xx < 0 || xx >= w) continue; s += px[(y * w + xx) * 4 + c]; n++; }
                    tmp[(y * w + x) * 4 + c] = (byte)(s / n);
                }
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                for (int c = 0; c < 3; c++)
                {
                    int s = 0, n = 0;
                    for (int d = -1; d <= 1; d++) { int yy = y + d; if (yy < 0 || yy >= h) continue; s += tmp[(yy * w + x) * 4 + c]; n++; }
                    px[(y * w + x) * 4 + c] = (byte)(s / n);
                }
    }

    public void Dispose() => _run = false;
}
