// Draws the room behind the interface in the manner of Blood's own site: black ground, wine, one crimson, and bone where
// it is wet. The drops (player/fluid.blood) become one liquid surface, the pool below carries their waves, the listener
// is a dummy head, and all of it is printed as rows of small squares whose size is the light.
// Everything comes from the numbers the interface gives for each frame (`ui_room` in web_ui/surface.blood).

/** Numbers for each source, and for each drop. */
const SOURCE = 8, DROP = 8
/** Half the width of the pool and its height in the room, as in player/fluid.blood. */
const POOL_HALF = 2.6, POOL_AT = -1.16

const COMMON = `#version 300 es
precision highp float;
precision highp sampler2D;
uniform vec3 eye, right, up, forward;
/** Middle of the picture and focal length, as parts of half the picture. */
uniform vec4 lens;
uniform vec2 cells;
uniform float away, turned;
const vec3 WINE = vec3(0.2392, 0.0235, 0.0627), RED = vec3(0.8627, 0.1216, 0.2275), BONE = vec3(0.97, 0.951, 0.912);
const float POOL_AT = ${POOL_AT.toFixed(3)}, POOL_HALF = ${POOL_HALF.toFixed(3)};
/** A drop alone has its edge where its mass is the cube of this. */
const float EDGE = 0.585;
float hash(vec2 at) {
  vec3 p = fract(at.xyx * vec3(0.1031, 0.1030, 0.0973));
  p += dot(p, p.yzx + 33.33);
  return fract((p.x + p.y) * p.z);
}
float noise(vec3 p) {
  vec3 i = floor(p), f = fract(p);
  f = f * f * (3.0 - 2.0 * f);
  vec4 k = vec4(i.xy, i.xy + 1.0) + i.z * 37.0;
  vec4 a = vec4(hash(k.xy), hash(k.zy), hash(k.xw), hash(k.zw)), b = vec4(hash(k.xy + 37.0), hash(k.zy + 37.0), hash(k.xw + 37.0), hash(k.zw + 37.0));
  vec4 m = mix(a, b, f.z);
  return mix(mix(m.x, m.y, f.x), mix(m.z, m.w, f.x), f.y);
}
vec4 look(vec3 p) {
  vec3 v = p - eye;
  float depth = dot(v, forward);
  return vec4(lens.x * depth + dot(v, right) * lens.z, lens.y * depth + dot(v, up) * lens.w, depth * 0.98 - 0.02, depth);
}
/** How many cells a unit of the room takes at a depth. */
float scale(float depth) { return lens.w * cells.y * 0.5 / max(depth, 0.05); }
`

const WHOLE = `${COMMON}
void main() { gl_Position = vec4(vec2(gl_VertexID & 1, gl_VertexID >> 1) * 4.0 - 1.0, 0.0, 1.0); }`

/** Each drop adds its mass, with its reach, depth and heat in proportion. Fast ones are drawn long. */
const DROP_VERTEX = `${COMMON}
layout(location = 0) in vec4 place;
layout(location = 1) in vec4 speed;
uniform bool mirrored;
flat out vec4 carried;
out vec2 at;
void main() {
  vec3 p = place.xyz, v = speed.xyz;
  if (mirrored) { p.z = 2.0 * POOL_AT - p.z; v.z = -v.z; }
  vec4 middle = look(p);
  if (place.w <= 0.0 || middle.w < 0.2) { gl_Position = vec4(2.0, 2.0, 2.0, 1.0); return; }
  vec2 flow = vec2(dot(v, right), dot(v, up));
  float fast = length(flow), stretch = 1.0 + min(fast * 0.32, 1.7);
  vec2 along = fast > 1e-3 ? flow / fast : vec2(1.0, 0.0);
  float radius = place.w * scale(middle.w), shown = max(radius, 0.75), reach = shown / sqrt(1.0 - EDGE);
  at = vec2(gl_VertexID & 1, gl_VertexID >> 1) * 2.0 - 1.0;
  vec2 offset = (along * at.x * stretch + vec2(-along.y, along.x) * at.y / sqrt(stretch)) * reach;
  carried = vec4(1.0, reach, middle.w, speed.w) * min(radius / shown, 1.0);
  gl_Position = vec4(middle.xy / middle.w + offset * 2.0 / cells, 0.0, 1.0);
}`
const DROP_FRAGMENT = `${COMMON}
flat in vec4 carried;
in vec2 at;
out vec4 mass;
void main() {
  float q = max(1.0 - dot(at, at), 0.0);
  mass = carried * q * q * q;
}`

/** What is dry: the listener, loudspeakers and channels of the bed, and the mark on a source. Gives light, depth, and 1. */
const BONE_VERTEX = `${COMMON}
layout(location = 0) in vec4 place;
layout(location = 1) in vec4 state;
flat out vec4 what;
out vec2 at;
void main() {
  at = vec2(gl_VertexID & 1, gl_VertexID >> 1) * 2.0 - 1.0;
  what = state;
  gl_Position = look(place.xyz + (right * at.x + up * at.y) * place.w);
  // The mark is in front of everything
  if (state.x == 3.0) gl_Position.z = -gl_Position.w;
}`
const BONE_FRAGMENT = `${COMMON}
flat in vec4 what;
in vec2 at;
out vec4 color;
float blend(float a, float b, float k) {
  float h = max(k - abs(a - b), 0.0) / k;
  return min(a, b) - h * h * k * 0.25;
}
float ball(vec3 p, vec3 r) { float k = length(p / r); return k * (k - 1.0) / max(length(p / (r * r)), 1e-4); }
/** A dummy head as used for binaural recordings, 1 high, its nose along Y. */
float head(vec3 p) {
  p.x = abs(p.x);
  float d = ball(p - vec3(0.0, -0.03, 0.14), vec3(0.285, 0.36, 0.33));
  d = blend(d, ball(p - vec3(0.0, 0.10, -0.12), vec3(0.20, 0.23, 0.24)), 0.14);
  d = blend(d, ball(p - vec3(0.0, 0.335, 0.0), vec3(0.042, 0.075, 0.095)), 0.07);
  d = -blend(-d, ball(p - vec3(0.125, 0.375, 0.09), vec3(0.075, 0.07, 0.05)), 0.06);
  d = blend(d, ball(p - vec3(0.0, 0.31, -0.165), vec3(0.085, 0.04, 0.022)), 0.03);
  vec3 q = p - vec3(0.0, -0.05, 0.0);
  float neck = max(length(q.xy) - 0.155 - 0.05 * smoothstep(-0.38, -0.5, q.z), abs(q.z + 0.32) - 0.18);
  d = blend(d, neck, 0.07);
  vec3 e = p - vec3(0.325, -0.04, 0.03);
  e.y += e.x * 0.7;
  float ear = ball(e, vec3(0.085, 0.05, 0.145));
  ear = -blend(-ear, ball(e - vec3(0.02, 0.05, 0.0), vec3(0.05, 0.04, 0.09)), 0.02);
  return blend(d, ear, 0.03);
}
void main() {
  float light = 0.0, d = length(at);
  if (what.x == 0.0) {
    if (d > 1.0) discard;
    vec3 n = vec3(at, sqrt(1.0 - d * d));
    vec3 q = (right * n.x + up * n.y - forward * n.z) * 2.3 + what.w * 7.0;
    float sea = smoothstep(0.35, 0.7, noise(q) * 0.65 + noise(q * 2.7) * 0.35);
    float sun = max(dot(n, vec3(-0.56, 0.62, 0.55)), 0.0);
    light = (0.05 + 1.05 * pow(sun, 0.8)) * (0.52 + 0.48 * sea) * (0.4 + 1.1 * what.y);
  } else if (what.x == 1.0) {
    float c = cos(turned), s = sin(turned);
    vec3 from = (right * at.x + up * at.y) * 0.62 - forward * 0.8, t = forward;
    from = vec3(c * from.x + s * from.y, c * from.y - s * from.x, from.z);
    t = vec3(c * t.x + s * t.y, c * t.y - s * t.x, t.z);
    float far = 0.0, near = 1.0;
    for (int i = 0; i < 44; i++) {
      near = head(from + t * far);
      if (near < 0.002 || far > 1.6) break;
      far += near * 0.9;
    }
    if (near > 0.012) discard;
    vec3 p = from + t * far;
    vec2 h = vec2(0.006, 0.0);
    vec3 n = normalize(vec3(head(p + h.xyy) - head(p - h.xyy), head(p + h.yxy) - head(p - h.yxy), head(p + h.yyx) - head(p - h.yyx)));
    n = vec3(c * n.x - s * n.y, c * n.y + s * n.x, n.z);
    vec3 v = vec3(dot(n, right), dot(n, up), -dot(n, forward));
    float sun = max(dot(v, normalize(vec3(-0.62, 0.66, 0.42))), 0.0), rim = pow(1.0 - max(v.z, 0.0), 2.5);
    float hollow = clamp(head(p + n * 0.09 - 0.0) / 0.09, 0.0, 1.0);
    light = (0.20 + 0.72 * sun) * (0.35 + 0.65 * hollow) + 0.55 * rim * (0.35 + max(v.x, 0.0)) + 0.22 * pow(max(dot(v, normalize(vec3(-0.35, 0.5, 0.8))), 0.0), 18.0);
  } else if (what.x == 2.0) {
    float side = max(abs(at.x), abs(at.y));
    if (side < 0.62) discard;
    light = 0.62;
  } else {
    // A ring with four ticks
    float pixel = fwidth(at.x), ring = abs(d - 0.66), tick = min(abs(at.x), abs(at.y));
    if (ring > pixel * 0.75 && (tick > pixel * 0.6 || d < 0.66 || d > 0.95)) discard;
    light = what.y;
  }
  color = vec4(light, gl_FragCoord.w > 0.0 ? 1.0 / gl_FragCoord.w : 0.0, what.x == 3.0 ? 1.0 : 0.0, 1.0);
}`

const LINE_VERTEX = `${COMMON}
layout(location = 0) in vec4 place;
flat out float light;
void main() { light = place.w; gl_Position = look(place.xyz); }`
const LINE_FRAGMENT = `${COMMON}
flat in float light;
out vec4 color;
void main() { color = vec4(light, 1.0 / gl_FragCoord.w, 0.0, 1.0); }`

/** The light on every cell: its ink with the side of its square, and how much of the ground between squares is wet. */
const LIGHT = `${COMMON}
uniform sampler2D liquid, mirror, bone, pool;
layout(location = 0) out vec4 ink;
layout(location = 1) out vec4 film;

float shine(vec3 r, vec3 middle, vec3 spread) { vec3 d = (r - middle) / spread; return exp(-dot(d, d)); }
/** How Blood's site lights its liquid: ruby from the upper left, with a long reflection of a lamp and two at the sides. */
vec4 wet(vec3 n) {
  n.y = -n.y;
  vec3 r = 2.0 * n * n.z - vec3(0.0, 0.0, 1.0);
  float sun = max(0.0, dot(n, vec3(-0.56, -0.77, 0.30)));
  float rim = pow(1.0 - n.z, 2.0);
  float ruby = 0.43 + 0.48 * sun * sun + 0.45 * pow(max(0.0, dot(n.xy, vec2(0.36, 0.91))), 3.0) + 0.31 * rim;
  float gleam = 1.28 * shine(r, vec3(-0.41, -0.78, 0.47), vec3(0.38, 0.109, 0.6)) + 0.42 * shine(r, vec3(-0.46, -0.76, 0.54), vec3(0.68, 0.29, 0.82))
    + 0.91 * shine(r, vec3(-0.88, -0.18, -0.17), vec3(0.095, 0.31, 0.70)) + 0.64 * shine(r, vec3(0.62, 0.63, -0.44), vec3(0.31, 0.11, 0.65)) + rim * sun * 1.4;
  return vec4(mix(vec3(0.97, 0.037, 0.114) * (0.65 + 0.35 * ruby), BONE, smoothstep(0.07, 1.0, gleam)), 0.1 + 0.87 * ruby + 0.42 * gleam);
}
float height(sampler2D of, vec2 uv, float level) { return pow(max(textureLod(of, uv, level).r, 0.0), 1.0 / 3.0); }
vec2 slope(sampler2D of, vec2 uv, float level) {
  vec2 d = exp2(level) / cells;
  return vec2(height(of, uv + vec2(d.x, 0.0), level) - height(of, uv - vec2(d.x, 0.0), level), height(of, uv + vec2(0.0, d.y), level) - height(of, uv - vec2(0.0, d.y), level)) * 0.5;
}
/** The surface of the liquid: its light, and in \`thick\` how far it is above its edge. */
vec4 surface(sampler2D of, vec2 uv, vec4 mass, out float thick) {
  thick = height(of, uv, 0.0) - EDGE;
  if (thick <= 0.0) return vec4(0.0);
  float reach = mass.g / mass.r;
  // Small drops shape the near slope, and the body they make together the wide one
  vec2 lean = slope(of, uv, 0.0) * reach * 0.42 + slope(of, uv, 1.4) * reach * 0.30 + slope(of, uv, 3.0) * 2.1;
  return wet(normalize(vec3(-lean, sqrt(min(thick, 0.55)) * 1.15)));
}
float edgeOfPool(vec2 p) {
  float a = atan(p.y, p.x);
  return 2.02 + 0.16 * sin(a * 3.0 + 0.6) + 0.10 * sin(a * 5.0 - 1.1) + 0.045 * sin(a * 11.0 + 2.0) - length(p);
}
void main() {
  vec2 cell = floor(gl_FragCoord.xy), middle = vec2(cell.x + 0.5 + 0.5 * mod(cell.y, 2.0), cell.y + 0.5), uv = middle / cells, at = uv * 2.0 - 1.0;
  float grain = hash(cell) - 0.5, side = 0.0, fill = 0.0;
  vec3 hue = BONE;

  // Dust far behind
  float star = hash(cell + 71.0);
  if (star > 0.9972) side = (0.35 + 0.5 * hash(cell + 9.0));

  vec3 ray = normalize(forward + right * (at.x - lens.x) / lens.z + up * (at.y - lens.y) / lens.w);
  float down = (POOL_AT - eye.z) / min(ray.z, -1e-4);
  vec3 hit = eye + ray * down;
  float shore = ray.z < -1e-3 ? edgeOfPool(hit.xy) : -1.0;
  if (shore > 0.0) {
    vec2 on = hit.xy / (2.0 * POOL_HALF) + 0.5, d = vec2(1.0 / float(textureSize(pool, 0).x), 0.0);
    vec2 wave = vec2(texture(pool, on + d.xy).r - texture(pool, on - d.xy).r, texture(pool, on + d.yx).r - texture(pool, on - d.yx).r);
    float lip = pow(clamp(1.0 - shore / 0.10, 0.0, 1.0), 2.0);
    vec3 n = normalize(vec3(-wave * 9.0 + normalize(hit.xy) * lip * 1.3, 1.0));
    vec3 r = reflect(ray, n), v = vec3(dot(r, right), dot(r, up), dot(r, forward));
    float gleam = 1.2 * shine(v, vec3(-0.42, 0.86, 0.20), vec3(0.34, 0.12, 0.5)) + 0.7 * shine(v, vec3(0.70, 0.62, 0.35), vec3(0.12, 0.3, 0.5));
    float steep = clamp(length(n.xy) * 2.4, 0.0, 1.0), toward = clamp(dot(n.xy, normalize(-right.xy + forward.xy)) * 2.2, 0.0, 1.0);
    float near = smoothstep(away + 2.6, away - 1.4, down);
    side = 0.17 + 0.10 * near + 0.55 * steep * toward + 0.3 * lip;
    hue = mix(WINE * 1.25, RED * 0.92, clamp(toward * steep * 2.0 + lip * 0.7, 0.0, 1.0));
    // What hangs above is seen in it, broken by the waves
    vec2 bent = uv + vec2(dot(n, right), dot(n.xy, normalize(forward.xy))) * vec2(0.055, 0.085);
    side += min(textureLod(mirror, bent, 5.0).r * 0.12, 0.30);
    float thick;
    vec4 above = surface(mirror, bent, texture(mirror, bent), thick);
    if (thick > 0.0) { side = max(side, above.a * 0.62); hue = mix(hue, above.rgb * 0.72, smoothstep(0.0, 0.1, thick)); }
    gleam *= smoothstep(0.08, 0.45, steep);
    hue = mix(hue, BONE, smoothstep(0.25, 1.0, gleam));
    side += gleam * 0.55;
    // Where the room ends
    vec2 wall = abs(hit.xy);
    if (abs(max(wall.x, wall.y) - 1.0) < down * 0.5 / (lens.w * cells.y * 0.5) / max(-ray.z, 0.2)) { side = max(side, 0.34); hue = mix(hue, RED, 0.6); }
    side *= 0.45 + 0.55 * near;
    fill = smoothstep(0.75, 1.3, side) * 0.8;
  } else {
    // A breath of wine around the liquid
    float breath = textureLod(liquid, uv, 5.0).r * 0.10 + textureLod(liquid, uv, 6.5).r * 0.10;
    if (breath > 0.01 && side == 0.0) { hue = WINE * 1.35; side = min(breath, 0.42); }
  }

  vec4 dry = texelFetch(bone, ivec2(cell), 0);
  if (dry.a > 0.5) {
    hue = BONE;
    side = dry.r;
    fill = dry.r * dry.r * smoothstep(0.75, 1.05, dry.r);
  }

  vec4 mass = texture(liquid, uv);
  float thick, depth = mass.b / max(mass.r, 1e-5);
  vec4 lit = surface(liquid, uv, mass, thick);
  if (thick > 0.0 && dry.b < 0.5 && (dry.a < 0.5 || depth < dry.g)) {
    float over = smoothstep(0.0, 0.10, thick), heat = clamp(mass.a / mass.r, 0.0, 1.0), near = smoothstep(away + 2.0, away - 1.1, depth);
    float light = (lit.a + 0.22 * heat) * (0.55 + 0.45 * near);
    float gloss = smoothstep(0.735, 1.16, light);
    hue = mix(hue, lit.rgb * (0.62 + 0.38 * near), over);
    side = mix(side, light, over);
    fill = mix(fill, mix(min(1.0, light * light) * 0.35, gloss * gloss, smoothstep(0.1, 0.5, thick)), over);
  }
  side = side > 0.03 ? clamp(side + grain * 0.30 * smoothstep(0.03, 0.4, side), 0.0, 1.15) : 0.0;
  ink = vec4(hue, side / 1.15);
  film = vec4(fill, 0.0, 0.0, 1.0);
}`

/** The print: a square in the middle of each cell, every other row moved by half. */
const PRINT = `${COMMON}
uniform sampler2D ink, film;
uniform float grain;
out vec4 color;
void main() {
  vec2 p = gl_FragCoord.xy / grain;
  float shift = 0.5 * mod(floor(p.y), 2.0);
  vec2 cell = vec2(floor(p.x - shift), floor(p.y));
  ivec2 at = ivec2(max(cell, 0.0));
  vec4 mark = texelFetch(ink, at, 0);
  float side = mark.a * 1.15 * grain;
  vec2 d = abs(p - cell - vec2(0.5 + shift, 0.5)) * grain;
  vec2 inside = clamp(0.5 * side - d + 0.5, 0.0, min(1.0, side));
  color = vec4(mix(vec3(0.0392), mark.rgb, max(inside.x * inside.y, texelFetch(film, at, 0).r)), 1.0);
}`

export class Room {
  /** Answers null where the browser cannot draw it. */
  static on(canvas) {
    const gl = canvas.getContext("webgl2", { antialias: false, alpha: false, powerPreference: "high-performance" })
    if (!gl || !gl.getExtension("EXT_color_buffer_float") && !gl.getExtension("EXT_color_buffer_half_float")) return null
    return new Room(canvas, gl)
  }

  constructor(canvas, gl) {
    this.canvas = canvas
    this.gl = gl
    this.start()
    canvas.addEventListener("webglcontextlost", (event) => event.preventDefault())
    canvas.addEventListener("webglcontextrestored", () => this.start())
  }

  start() {
    const { gl } = this
    this.programs = {
      drops: this.program(DROP_VERTEX, DROP_FRAGMENT), bones: this.program(BONE_VERTEX, BONE_FRAGMENT), lines: this.program(LINE_VERTEX, LINE_FRAGMENT),
      light: this.program(WHOLE, LIGHT), print: this.program(WHOLE, PRINT)
    }
    this.nothing = gl.createVertexArray()
    this.drops = this.batch(2, 1)
    this.bones = this.batch(2, 1)
    this.lines = this.batch(1, 0)
    this.pool = gl.createTexture()
    this.poolSide = 0
    this.targets = null
    this.size = ""
    this.told = null
  }

  program(vertex, fragment) {
    const { gl } = this
    const program = gl.createProgram()
    const shaders = [[gl.VERTEX_SHADER, vertex], [gl.FRAGMENT_SHADER, fragment]].map(([type, source]) => {
      const shader = gl.createShader(type)
      gl.shaderSource(shader, source)
      gl.compileShader(shader)
      gl.attachShader(program, shader)
      return shader
    })
    gl.linkProgram(program)
    if (!gl.getProgramParameter(program, gl.LINK_STATUS) && !gl.isContextLost()) {
      throw new Error(shaders.map((shader) => gl.getShaderInfoLog(shader)).join("\n") || gl.getProgramInfoLog(program))
    }
    const places = {}
    for (let i = 0; i < gl.getProgramParameter(program, gl.ACTIVE_UNIFORMS); i++) {
      const { name } = gl.getActiveUniform(program, i)
      places[name] = gl.getUniformLocation(program, name)
    }
    return { program, places }
  }

  /** Numbers that shaders read four by four, `parts` times for each thing. */
  batch(parts, divisor) {
    const { gl } = this
    const array = gl.createVertexArray(), buffer = gl.createBuffer()
    gl.bindVertexArray(array)
    gl.bindBuffer(gl.ARRAY_BUFFER, buffer)
    for (let i = 0; i < parts; i++) {
      gl.enableVertexAttribArray(i)
      gl.vertexAttribPointer(i, 4, gl.FLOAT, false, parts * 16, i * 16)
      gl.vertexAttribDivisor(i, divisor)
    }
    return {
      array,
      fill(numbers) {
        gl.bindBuffer(gl.ARRAY_BUFFER, buffer)
        gl.bufferData(gl.ARRAY_BUFFER, numbers, gl.STREAM_DRAW)
        this.count = numbers.length / parts / 4
      }
    }
  }

  texture(format, width, height, levels, filter) {
    const { gl } = this
    const texture = gl.createTexture()
    gl.bindTexture(gl.TEXTURE_2D, texture)
    gl.texStorage2D(gl.TEXTURE_2D, levels, format, width, height)
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, levels > 1 ? gl.LINEAR_MIPMAP_LINEAR : filter)
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, filter)
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE)
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE)
    return texture
  }

  frame(...textures) {
    const { gl } = this
    const frame = gl.createFramebuffer()
    gl.bindFramebuffer(gl.FRAMEBUFFER, frame)
    textures.forEach((texture, i) => gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0 + i, gl.TEXTURE_2D, texture, 0))
    gl.drawBuffers(textures.map((_, i) => gl.COLOR_ATTACHMENT0 + i))
    return frame
  }

  /** Cells are whole pixels wide, so the picture may be a little larger than its place. */
  resize(width, height, scale) {
    const size = `${width} ${height} ${scale}`
    if (size === this.size) return
    this.size = size
    const { gl, canvas } = this
    this.grain = scale > 1.6 ? 5 : 3
    const cells = this.cells = [Math.ceil(width * scale / this.grain) + 1, Math.ceil(height * scale / this.grain)]
    canvas.width = cells[0] * this.grain
    canvas.height = cells[1] * this.grain
    this.shown = [canvas.width / scale, canvas.height / scale]
    canvas.style.width = `${this.shown[0]}px`
    canvas.style.height = `${this.shown[1]}px`
    for (const { textures, frame, depth } of Object.values(this.targets ?? {})) {
      textures.forEach((texture) => gl.deleteTexture(texture))
      gl.deleteFramebuffer(frame)
      if (depth) gl.deleteRenderbuffer(depth)
    }
    const levels = Math.min(8, 1 + Math.floor(Math.log2(Math.max(...cells))))
    const target = (...textures) => ({ textures, frame: this.frame(...textures) })
    this.targets = {
      liquid: target(this.texture(gl.RGBA16F, ...cells, levels, gl.LINEAR)), mirror: target(this.texture(gl.RGBA16F, ...cells, levels, gl.LINEAR)),
      bone: target(this.texture(gl.RGBA16F, ...cells, 1, gl.NEAREST)), light: target(this.texture(gl.RGBA8, ...cells, 1, gl.NEAREST), this.texture(gl.RGBA8, ...cells, 1, gl.NEAREST))
    }
    const depth = this.targets.bone.depth = gl.createRenderbuffer()
    gl.bindRenderbuffer(gl.RENDERBUFFER, depth)
    gl.renderbufferStorage(gl.RENDERBUFFER, gl.DEPTH_COMPONENT16, ...cells)
    gl.bindFramebuffer(gl.FRAMEBUFFER, this.targets.bone.frame)
    gl.framebufferRenderbuffer(gl.FRAMEBUFFER, gl.DEPTH_ATTACHMENT, gl.RENDERBUFFER, depth)
  }

  /** @param {Float32Array} numbers what `ui_room` gives */
  draw(numbers, width, height, scale) {
    const { gl } = this
    if (gl.isContextLost() || !(width > 0 && height > 0)) return
    // Nothing changed, so what is there still holds
    const told = numbers.subarray(0, 12 + numbers[8] * SOURCE + numbers[9] * 3)
    const size = `${width} ${height} ${scale}`
    if (size === this.size && told.length === this.told?.length && told.every((x, i) => x === this.told[i])) return
    this.told = told.slice()
    this.resize(width, height, scale)
    const [yaw, pitch, distance, middleX, middleY, focal, , head] = numbers
    this.fill(numbers)

    const cosPitch = Math.cos(pitch), sinPitch = Math.sin(pitch), cosYaw = Math.cos(yaw), sinYaw = Math.sin(yaw)
    const forward = [-sinYaw * cosPitch, cosYaw * cosPitch, -sinPitch]
    const right = [cosYaw, sinYaw, 0]
    const up = [right[1] * forward[2], -right[0] * forward[2], right[0] * forward[1] - right[1] * forward[0]]
    const [shownX, shownY] = this.shown
    const use = ({ program, places }) => {
      gl.useProgram(program)
      gl.uniform3f(places.eye ?? null, ...forward.map((x) => -x * distance))
      gl.uniform3f(places.right ?? null, ...right)
      gl.uniform3f(places.up ?? null, ...up)
      gl.uniform3f(places.forward ?? null, ...forward)
      gl.uniform4f(places.lens ?? null, middleX / shownX * 2 - 1, 1 - middleY / shownY * 2, focal / shownX * 2, focal / shownY * 2)
      gl.uniform2f(places.cells ?? null, ...this.cells)
      gl.uniform1f(places.away ?? null, distance)
      gl.uniform1f(places.turned ?? null, head * Math.PI / 180)
      return places
    }
    const { liquid, mirror, bone, light } = this.targets
    gl.viewport(0, 0, ...this.cells)
    gl.clearColor(0, 0, 0, 0)

    gl.enable(gl.BLEND)
    gl.blendFunc(gl.ONE, gl.ONE)
    gl.bindVertexArray(this.drops.array)
    let places = use(this.programs.drops)
    for (const [target, mirrored] of [[liquid, 0], [mirror, 1]]) {
      gl.bindFramebuffer(gl.FRAMEBUFFER, target.frame)
      gl.clear(gl.COLOR_BUFFER_BIT)
      gl.uniform1i(places.mirrored, mirrored)
      gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, this.drops.count)
    }
    gl.disable(gl.BLEND)

    gl.bindFramebuffer(gl.FRAMEBUFFER, bone.frame)
    gl.enable(gl.DEPTH_TEST)
    gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT)
    use(this.programs.lines)
    gl.bindVertexArray(this.lines.array)
    gl.drawArrays(gl.LINES, 0, this.lines.count)
    use(this.programs.bones)
    gl.bindVertexArray(this.bones.array)
    gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, this.bones.count)
    gl.disable(gl.DEPTH_TEST)

    gl.bindVertexArray(this.nothing)
    const read = (places, textures) => Object.entries(textures).forEach(([name, texture], i) => {
      gl.activeTexture(gl.TEXTURE0 + i)
      gl.bindTexture(gl.TEXTURE_2D, texture)
      gl.uniform1i(places[name], i)
    })
    gl.activeTexture(gl.TEXTURE0)
    for (const { textures: [texture] } of [liquid, mirror]) {
      gl.bindTexture(gl.TEXTURE_2D, texture)
      gl.generateMipmap(gl.TEXTURE_2D)
    }
    gl.bindFramebuffer(gl.FRAMEBUFFER, light.frame)
    read(use(this.programs.light), { liquid: liquid.textures[0], mirror: mirror.textures[0], bone: bone.textures[0], pool: this.pool })
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 3)

    gl.bindFramebuffer(gl.FRAMEBUFFER, null)
    gl.viewport(0, 0, this.canvas.width, this.canvas.height)
    places = use(this.programs.print)
    read(places, { ink: light.textures[0], film: light.textures[1] })
    gl.uniform1f(places.grain, this.grain)
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 3)
  }

  /** Sort the numbers into what is wet, what is dry, and the waves. */
  fill(numbers) {
    const { gl } = this
    const [sources, speakers, drops, side] = numbers.subarray(8, 12)
    const atSpeakers = 12 + sources * SOURCE, atDrops = atSpeakers + speakers * 3, atPool = atDrops + drops * DROP
    const cores = [], bones = [0, 0, 0, 0.30, 1, 0, 0, 0], lines = []
    for (let i = 0; i < sources; i++) {
      const [x, y, z, level, spread, solid, chosen] = numbers.subarray(12 + i * SOURCE, 12 + (i + 1) * SOURCE)
      if (solid) bones.push(x, y, z, 0.055 + 0.035 * level, 0, level, 0, i)
      else cores.push(x, y, z, 0.075 + 0.05 * level + 0.05 * spread, 0, 0, 0, level)
      if (!chosen) continue
      bones.push(x, y, z, 0.30 + 0.05 * level, 3, chosen > 1 ? 1 : 0.6, 0, 0)
      lines.push(x, y, z, 0.55, x, y, POOL_AT, 0.55)
    }
    for (let i = 0; i < speakers; i++) bones.push(...numbers.subarray(atSpeakers + i * 3, atSpeakers + i * 3 + 3), 0.05, 2, 0, 0, 0)
    const liquid = new Float32Array(drops * DROP + cores.length)
    liquid.set(numbers.subarray(atDrops, atPool))
    liquid.set(cores, drops * DROP)
    this.drops.fill(liquid)
    this.bones.fill(new Float32Array(bones))
    this.lines.fill(new Float32Array(lines))

    gl.activeTexture(gl.TEXTURE0)
    gl.bindTexture(gl.TEXTURE_2D, this.pool)
    if (side !== this.poolSide || !side) {
      this.poolSide = side
      gl.deleteTexture(this.pool)
      this.pool = this.texture(gl.R16F, side || 1, side || 1, 1, gl.LINEAR)
    }
    if (side) gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, 0, side, side, gl.RED, gl.FLOAT, numbers.subarray(atPool, atPool + side * side))
  }
}
