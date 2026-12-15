// Tiny WebGL2 fragment-shader runner shared by the shader widgets (copied into each pack).
// Uniforms: T (seconds), R (canvas px), M (mouse 0..1). Output premultiplied RGBA to O.
function runShader(fs, opts = {}) {
  const scale = opts.scale ?? 0.75, fps = opts.fps ?? 60;
  const c = document.getElementById('c');
  const gl = c.getContext('webgl2', { alpha: true, premultipliedAlpha: true, antialias: false });
  if (!gl) { document.body.style.color = '#fff'; document.body.textContent = 'WebGL2 is not available'; return; }
  const compile = (type, src) => {
    const s = gl.createShader(type);
    gl.shaderSource(s, src); gl.compileShader(s);
    if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(s));
    return s;
  };
  const prog = gl.createProgram();
  gl.attachShader(prog, compile(gl.VERTEX_SHADER, '#version 300 es\nin vec2 p;void main(){gl_Position=vec4(p,0.,1.);}'));
  gl.attachShader(prog, compile(gl.FRAGMENT_SHADER,
    '#version 300 es\nprecision highp float;\nuniform float T;uniform vec2 R;uniform vec2 M;out vec4 O;\n' + fs));
  gl.linkProgram(prog); gl.useProgram(prog);
  const buf = gl.createBuffer();
  gl.bindBuffer(gl.ARRAY_BUFFER, buf);
  gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 3, -1, -1, 3]), gl.STATIC_DRAW);
  const loc = gl.getAttribLocation(prog, 'p');
  gl.enableVertexAttribArray(loc); gl.vertexAttribPointer(loc, 2, gl.FLOAT, false, 0, 0);
  const uT = gl.getUniformLocation(prog, 'T'), uR = gl.getUniformLocation(prog, 'R'), uM = gl.getUniformLocation(prog, 'M');
  let mx = 0.5, my = 0.5;
  addEventListener('mousemove', e => { mx = e.clientX / innerWidth; my = 1 - e.clientY / innerHeight; });
  function fit() {
    const r = c.getBoundingClientRect(), d = (devicePixelRatio || 1) * scale;
    c.width = Math.max(1, r.width * d | 0); c.height = Math.max(1, r.height * d | 0);
    gl.viewport(0, 0, c.width, c.height);
  }
  addEventListener('resize', fit); fit();
  const t0 = performance.now();
  let last = 0;
  (function frame(now) {
    requestAnimationFrame(frame);
    if (document.hidden || now - last < 1000 / fps - 2) return;
    last = now;
    gl.uniform1f(uT, (now - t0) / 1000);
    gl.uniform2f(uR, c.width, c.height);
    gl.uniform2f(uM, mx, my);
    gl.clearColor(0, 0, 0, 0); gl.clear(gl.COLOR_BUFFER_BIT);
    gl.drawArrays(gl.TRIANGLES, 0, 3);
  })(t0);
}
