// Shared GLSL for LiquidBar's desktop widgets: shading an inflated 3D surface as liquid chrome,
// soft cumulus cloud or bright glass. A widget supplies, per pixel: the signed distance to the
// edge in pixels (d < 0 inside) and the surface normal N (from a rounded height field).
// Coordinates: p in pixels with y pointing UP (gl_FragCoord).
window.LB_MATERIALS_GLSL = `
uniform float uT;
uniform int uMat;          // 0 glass, 1 chrome, 2 cloud

float hash2(vec2 p) { return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453); }
float vnoise(vec2 p) {
  vec2 i = floor(p), f = fract(p); f = f * f * (3.0 - 2.0 * f);
  float a = hash2(i), b = hash2(i + vec2(1, 0)), c = hash2(i + vec2(0, 1)), e = hash2(i + vec2(1, 1));
  return mix(mix(a, b, f.x), mix(c, e, f.x), f.y);
}
float billow(vec2 p) {
  float s = 0.0, a = 0.55;
  for (int i = 0; i < 4; i++) { s += a * (1.0 - abs(vnoise(p) * 2.0 - 1.0)); p = p * 2.07 + 9.7; a *= 0.45; }
  return s;
}

// Mirror chrome in a studio: bright sky, sharp dark horizon that rolls across the surface,
// darker ground, a strip light, and a holographic sheen where light meets dark.
vec3 chrome(vec2 p, vec3 N) {
  float t = uT;
  N = normalize(N + vec3(sin(p.x * 0.03 + t * 0.7) * 0.08, sin(p.y * 0.05 - t * 0.5) * 0.06, 0.0));
  vec3 R = 2.0 * N.z * N - vec3(0, 0, 1);
  float u = R.y * 1.35 + 0.06 + sin(R.x * 2.6 + t * 0.35) * 0.10 + sin(p.x * 0.012 + t * 0.45) * 0.12;
  float sky = mix(0.62, 1.0, smoothstep(0.02, 0.7, u));
  float ground = mix(0.03, 0.40, smoothstep(-0.12, -1.1, u));
  float hor = smoothstep(-0.05, 0.035, u);
  float v = mix(ground, sky, hor);
  v *= 1.0 - 0.85 * exp(-pow((u + 0.005) / 0.03, 2.0));
  v += 0.55 * exp(-pow((R.x - 0.55) / 0.06, 2.0)) * hor;
  vec3 c = v * vec3(0.93, 0.94, 1.0);
  float band = exp(-pow((u - 0.02) / 0.10, 2.0)) + pow(1.0 - N.z, 3.0) * 0.5;
  vec3 iri = 0.5 + 0.5 * cos(6.2832 * (u * 2.2 + R.x * 0.8 + vec3(0.0, 0.33, 0.67)));
  c = mix(c, c * (0.45 + iri * 1.1), clamp(band, 0.0, 1.0) * 0.5);
  vec3 H = normalize(normalize(vec3(-0.4, 0.8, 1.0)) + vec3(0, 0, 1));
  c += pow(max(dot(N, H), 0.0), 260.0) * 2.4;
  return clamp(c, 0.0, 1.0);
}

// Glass: bright, slightly lavender, see-through body with a crisp rim and highlights.
vec4 glass(vec3 N, float d) {
  float fres = pow(1.0 - N.z, 2.0);
  vec3 H = normalize(normalize(vec3(-0.4, 0.8, 1.0)) + vec3(0, 0, 1));
  float spec = pow(max(dot(N, H), 0.0), 120.0) * 1.6 + pow(max(dot(N, normalize(vec3(0.5, -0.6, 1.0) + vec3(0,0,1))), 0.0), 40.0) * 0.35;
  float rim = smoothstep(1.6, 0.2, -d);
  float top = clamp(0.5 + N.y * 0.8, 0.0, 1.0);
  vec3 col = mix(vec3(0.70, 0.72, 0.95), vec3(1.0), top * 0.6 + fres * 0.5) + spec + rim * 0.6;
  float a = clamp(0.22 + fres * 0.65 + rim * 0.7 + spec, 0.0, 1.0);
  return vec4(clamp(col, 0.0, 1.0), a);
}

// Cumulus cloud: lumpy bulging outline, grey body, bright tops catching the light.
vec4 cloud(vec2 p, vec3 N, float d, float scale, float amp) {
  vec2 q = p * scale + vec2(uT * 0.02, 0.0);
  float bl = billow(q);
  float dc = d - (bl * amp - amp * 0.25);
  float a = smoothstep(2.0, -4.0, dc);
  float b1 = billow(q + vec2(0.0, 0.18));
  float lit = clamp(0.55 + (bl - b1) * 1.8, 0.0, 1.0);
  float topLight = smoothstep(-0.25, 0.85, N.y);
  float rimNear = smoothstep(-9.0, 1.0, dc);
  float shade = clamp(0.40 + (lit - 0.5) * 0.35 + topLight * rimNear * 0.55 + topLight * 0.15, 0.0, 1.0);
  return vec4(mix(vec3(0.16, 0.17, 0.19), vec3(0.98), shade), a);
}

// Final colour (premultiplied) for a pixel at distance d with normal N. glowSrc: 0..1 nearness
// to the shape for the soft outer glow.
vec4 material(vec2 p, vec3 N, float d, float cover, float glowSrc, float cloudScale, float cloudAmp) {
  if (uMat == 2) {
    vec4 c = cloud(p, N, d, cloudScale, cloudAmp);
    return vec4(c.rgb * c.a, c.a);
  }
  float glow = glowSrc * (uMat == 1 ? 0.30 : 0.45);
  vec3 gcol = uMat == 1 ? vec3(0.85, 0.86, 1.0) : vec3(0.80, 0.82, 1.0);
  if (uMat == 1) {
    vec3 c = chrome(p, N);
    vec3 outc = c * cover + gcol * glow * (1.0 - cover);
    return vec4(outc, cover + glow * (1.0 - cover));
  }
  vec4 g = glass(N, d);
  float a = g.a * cover;
  return vec4(g.rgb * a + gcol * glow * (1.0 - a), a + glow * (1.0 - a));
}
`;
