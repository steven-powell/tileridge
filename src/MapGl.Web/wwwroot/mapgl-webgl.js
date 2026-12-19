// The WebGL2 half of MapGl's browser backend.
//
// Everything the renderer does per tile happens here, in one call per frame. A crossing from
// WebAssembly into JavaScript costs about 4.6 microseconds (see docs/web-spikes.md), and the
// renderer touches roughly thirteen GL calls per tile across up to 220 tiles, so doing it the
// obvious way would burn an entire 60 fps budget on interop alone.
//
// Handles: GL objects live in a table here and cross as integers. Slot 0 is reserved as "none",
// so 0 reads as a null object on either side. Freed slots are reused, because the tile caches
// create and delete constantly.

let gl = null;
let canvas = null;
const objs = [null];
const free = [];

function put(o) {
  if (free.length) { const i = free.pop(); objs[i] = o; return i; }
  objs.push(o); return objs.length - 1;
}
function drop(i) { if (i > 0 && objs[i] !== undefined) { objs[i] = null; free.push(i); } }

// Program state, set up once.
let program = null, vao = null, gridVbo = null, ebo = null, flatHeights = null, blankOverlay = null;
let indexCount = 0, terrainAttrib = -1, terrainStride = 3;
const u = {};   // uniform locations by name

export function init(canvasId) {
  canvas = document.getElementById(canvasId);
  if (!canvas) return 0;
  gl = canvas.getContext('webgl2', { alpha: false, depth: true, antialias: false, preserveDrawingBuffer: false });
  if (!gl) return 0;
  // Anisotropy is an extension in WebGL; asking for it here is what makes the parameter legal.
  gl.aniso = gl.getExtension('EXT_texture_filter_anisotropic');
  return 1;
}

export function getParam(p) { const v = gl.getParameter(p); return v === null ? '' : String(v); }
export function getParamInt(p) { const v = gl.getParameter(p); return v == null ? 0 : (v | 0); }
export function maxAnisotropy() {
  return gl.aniso ? gl.getParameter(gl.aniso.MAX_TEXTURE_MAX_ANISOTROPY_EXT) : 1;
}
export function depthBits() {
  // There is no default-framebuffer attachment query in WebGL; the context was asked for depth,
  // and the spec guarantees at least 16 bits when it is granted.
  return gl.getContextAttributes().depth ? 16 : 0;
}

function compile(type, src) {
  const s = gl.createShader(type);
  gl.shaderSource(s, src);
  gl.compileShader(s);
  if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) {
    const log = gl.getShaderInfoLog(s);
    gl.deleteShader(s);
    throw new Error('shader compile failed: ' + log + '\n--- source ---\n' + src);
  }
  return s;
}

export function createResources(vsSrc, fsSrc, gridData, indexData, stride) {
  const vs = compile(gl.VERTEX_SHADER, vsSrc);
  const fs = compile(gl.FRAGMENT_SHADER, fsSrc);
  program = gl.createProgram();
  gl.attachShader(program, vs); gl.attachShader(program, fs);
  gl.linkProgram(program);
  if (!gl.getProgramParameter(program, gl.LINK_STATUS))
    throw new Error('program link failed: ' + gl.getProgramInfoLog(program));
  gl.deleteShader(vs); gl.deleteShader(fs);

  terrainStride = stride;
  vao = gl.createVertexArray();
  gl.bindVertexArray(vao);

  const grid = gridData.slice();            // MemoryView proxy -> real bytes
  gridVbo = gl.createBuffer();
  gl.bindBuffer(gl.ARRAY_BUFFER, gridVbo);
  gl.bufferData(gl.ARRAY_BUFFER, grid, gl.STATIC_DRAW);
  const gridAttrib = gl.getAttribLocation(program, 'aGrid');
  gl.enableVertexAttribArray(gridAttrib);
  gl.vertexAttribPointer(gridAttrib, 3, gl.FLOAT, false, 3 * 4, 0);

  const idx = indexData.slice();
  ebo = gl.createBuffer();
  gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, ebo);
  gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, idx, gl.STATIC_DRAW);
  indexCount = idx.byteLength / 2;          // unsigned short indices

  terrainAttrib = gl.getAttribLocation(program, 'aTerrain');
  gl.enableVertexAttribArray(terrainAttrib);

  // A tile with no elevation still reads aTerrain, and one with no overlay still samples
  // uOverlay; give both something harmless rather than branching in the shader.
  flatHeights = gl.createBuffer();
  gl.bindBuffer(gl.ARRAY_BUFFER, flatHeights);
  gl.bufferData(gl.ARRAY_BUFFER, new Float32Array((grid.byteLength / 12) * terrainStride), gl.STATIC_DRAW);

  blankOverlay = gl.createTexture();
  gl.bindTexture(gl.TEXTURE_2D, blankOverlay);
  gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, 1, 1, 0, gl.RGBA, gl.UNSIGNED_BYTE, new Uint8Array(4));
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.NEAREST);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.NEAREST);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);

  gl.bindVertexArray(null);
  gl.bindTexture(gl.TEXTURE_2D, null);
  gl.bindBuffer(gl.ARRAY_BUFFER, null);

  for (const name of ['uTileRect','uColorUv','uOverlayUv','uViewProj','uUnitsPerMetre','uSkirtDepth',
                      'uBaseHeight','uFadeStart','uFadeEnd','uTexture','uOverlay','uOpacity',
                      'uOverlayOpacity','uLightDir','uHillshade'])
    u[name] = gl.getUniformLocation(program, name);
  return 1;
}

export function createTexture(w, h, pixels) {
  const tex = gl.createTexture();
  gl.bindTexture(gl.TEXTURE_2D, tex);
  gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, w, h, 0, gl.RGBA, gl.UNSIGNED_BYTE, pixels.slice());
  // Clamp to edge, or the wrap seam shows as a bright line along every tile border.
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
  // Mipmaps matter most when tilted: distant tiles are minified hard and shimmer without them.
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
  gl.generateMipmap(gl.TEXTURE_2D);
  if (gl.aniso) {
    const max = Math.min(8, gl.getParameter(gl.aniso.MAX_TEXTURE_MAX_ANISOTROPY_EXT));
    gl.texParameterf(gl.TEXTURE_2D, gl.aniso.TEXTURE_MAX_ANISOTROPY_EXT, max);
  }
  gl.bindTexture(gl.TEXTURE_2D, null);
  return put(tex);
}
export function deleteTexture(h) { if (h > 0) { gl.deleteTexture(objs[h]); drop(h); } }

export function createBuffer(data) {
  const b = gl.createBuffer();
  gl.bindBuffer(gl.ARRAY_BUFFER, b);
  gl.bufferData(gl.ARRAY_BUFFER, data.slice(), gl.DYNAMIC_DRAW);
  gl.bindBuffer(gl.ARRAY_BUFFER, null);
  return put(b);
}
export function updateBuffer(h, data) {
  if (h <= 0) return;
  gl.bindBuffer(gl.ARRAY_BUFFER, objs[h]);
  gl.bufferData(gl.ARRAY_BUFFER, data.slice(), gl.DYNAMIC_DRAW);
  gl.bindBuffer(gl.ARRAY_BUFFER, null);
}
export function deleteBuffer(h) { if (h > 0) { gl.deleteBuffer(objs[h]); drop(h); } }

export function beginFrame(pxW, pxH, r, g, b, a) {
  if (canvas.width !== pxW || canvas.height !== pxH) { canvas.width = pxW; canvas.height = pxH; }
  gl.bindFramebuffer(gl.FRAMEBUFFER, null);   // framebuffer 0 is the canvas, which is null here
  gl.viewport(0, 0, pxW, pxH);
  gl.clearColor(r, g, b, a);
  gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
}

// One call per frame. `tiles` is an array of TileDrawRecord: 3 uint32 handles then 13 floats,
// 64 bytes each, laid out by the C# struct.
export function drawTiles(frame, tiles, count) {
  if (!program || count === 0) return 0;

  const f = new Float32Array(frame.slice().buffer);        // 16 matrix floats then 8 scalars
  const raw = tiles.slice();
  const ints = new Uint32Array(raw.buffer, raw.byteOffset, count * 16);
  const flts = new Float32Array(raw.buffer, raw.byteOffset, count * 16);

  gl.enable(gl.DEPTH_TEST);
  gl.depthFunc(gl.LEQUAL);
  gl.depthMask(true);
  gl.enable(gl.BLEND);
  gl.blendFuncSeparate(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA, gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
  gl.disable(gl.CULL_FACE);        // skirts are visible from either side

  gl.useProgram(program);
  gl.bindVertexArray(vao);
  gl.uniform1i(u.uTexture, 0);
  gl.uniform1i(u.uOverlay, 1);
  gl.uniformMatrix4fv(u.uViewProj, false, f.subarray(0, 16));
  gl.uniform1f(u.uOpacity, f[16]);
  gl.uniform1f(u.uOverlayOpacity, f[17]);
  gl.uniform1f(u.uHillshade, f[18]);
  gl.uniform3f(u.uLightDir, f[19], f[20], f[21]);
  gl.uniform1f(u.uFadeStart, f[22]);
  gl.uniform1f(u.uFadeEnd, f[23]);

  let drawn = 0;
  for (let i = 0; i < count; i++) {
    const o = i * 16;
    const tex = ints[o], ov = ints[o + 1], hb = ints[o + 2];
    if (!tex) continue;

    gl.activeTexture(gl.TEXTURE0); gl.bindTexture(gl.TEXTURE_2D, objs[tex]);
    gl.activeTexture(gl.TEXTURE1); gl.bindTexture(gl.TEXTURE_2D, ov ? objs[ov] : blankOverlay);

    gl.bindBuffer(gl.ARRAY_BUFFER, hb ? objs[hb] : flatHeights);
    gl.vertexAttribPointer(terrainAttrib, terrainStride, gl.FLOAT, false, terrainStride * 4, 0);

    gl.uniform4f(u.uTileRect, flts[o + 3], flts[o + 4], flts[o + 5], flts[o + 6]);
    gl.uniform3f(u.uColorUv, flts[o + 7], flts[o + 8], flts[o + 9]);
    gl.uniform3f(u.uOverlayUv, flts[o + 10], flts[o + 11], flts[o + 12]);
    gl.uniform1f(u.uUnitsPerMetre, flts[o + 13]);
    gl.uniform1f(u.uSkirtDepth, flts[o + 14]);
    gl.uniform1f(u.uBaseHeight, flts[o + 15]);

    gl.drawElements(gl.TRIANGLES, indexCount, gl.UNSIGNED_SHORT, 0);
    drawn++;
  }

  gl.bindVertexArray(null);
  gl.bindTexture(gl.TEXTURE_2D, null);
  gl.bindBuffer(gl.ARRAY_BUFFER, null);
  return drawn;
}

// ---- solid models: vehicles, people, extruded buildings ----------------------------------
//
// One program, one vertex array. A mesh is a pair of buffers with an index count; an instance
// buffer is per-object data read with an attribute divisor, which is core in WebGL2 and needs no
// extension. The attribute layout has to match the C# SceneInstance struct exactly: three floats
// of position, then yaw, scale and three of colour, 32 bytes in all.

let sceneProgram = null, sceneVao = null;
const su = {};          // scene uniform locations by name
const sa = {};          // scene attribute locations by name
const meshes = [null];  // { vbo, ebo, count }

export function createSceneProgram(vsSrc, fsSrc) {
  const p = gl.createProgram();
  gl.attachShader(p, compile(gl.VERTEX_SHADER, vsSrc));
  gl.attachShader(p, compile(gl.FRAGMENT_SHADER, fsSrc));
  gl.linkProgram(p);
  if (!gl.getProgramParameter(p, gl.LINK_STATUS)) {
    throw new Error('scene program link failed: ' + gl.getProgramInfoLog(p));
  }
  sceneProgram = p;
  sceneVao = gl.createVertexArray();
  for (const n of ['uViewProj', 'uAnchor', 'uUnitsPerMetre', 'uGroundUnitsPerMetre',
                   'uLightDir', 'uFadeStart', 'uFadeEnd', 'uBaseShadeMetres']) {
    su[n] = gl.getUniformLocation(p, n);
  }
  for (const n of ['aPos', 'aNormal', 'aGround', 'iPos', 'iYaw', 'iScale', 'iColor']) {
    sa[n] = gl.getAttribLocation(p, n);
  }
  return 1;
}

export function createMesh(vertices, indices, indexCount) {
  const vbo = gl.createBuffer();
  gl.bindBuffer(gl.ARRAY_BUFFER, vbo);
  // .slice() is not optional: a MemoryView arrives as a proxy object, and handing that straight
  // to bufferData uploads the right number of zero bytes without complaining.
  gl.bufferData(gl.ARRAY_BUFFER, vertices.slice(), gl.STATIC_DRAW);

  const ebo = gl.createBuffer();
  gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, ebo);
  gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, indices.slice(), gl.STATIC_DRAW);

  gl.bindBuffer(gl.ARRAY_BUFFER, null);
  gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, null);

  meshes.push({ vbo, ebo, count: indexCount });
  return meshes.length - 1;
}

export function deleteMesh(h) {
  const m = meshes[h];
  if (!m) return;
  gl.deleteBuffer(m.vbo);
  gl.deleteBuffer(m.ebo);
  meshes[h] = null;
}

export function createInstances(data) {
  const b = gl.createBuffer();
  gl.bindBuffer(gl.ARRAY_BUFFER, b);
  gl.bufferData(gl.ARRAY_BUFFER, data.slice(), gl.DYNAMIC_DRAW);
  gl.bindBuffer(gl.ARRAY_BUFFER, null);
  return put(b);
}
export function updateInstances(h, data) {
  if (h <= 0) return;
  gl.bindBuffer(gl.ARRAY_BUFFER, objs[h]);
  gl.bufferData(gl.ARRAY_BUFFER, data.slice(), gl.DYNAMIC_DRAW);
  gl.bindBuffer(gl.ARRAY_BUFFER, null);
}
export function deleteInstances(h) { if (h > 0) { gl.deleteBuffer(objs[h]); drop(h); } }

// `draws` is an array of SceneDrawRecord: mesh handle, instance buffer handle, instance count.
export function drawScene(frame, draws, count) {
  if (!sceneProgram || count === 0) return 0;

  const f = new Float32Array(frame.slice().buffer);   // 16 matrix floats then 10 scalars
  const d = new Uint32Array(draws.slice().buffer);

  gl.enable(gl.DEPTH_TEST);
  gl.depthFunc(gl.LEQUAL);
  gl.depthMask(true);
  gl.enable(gl.BLEND);
  gl.blendFuncSeparate(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA, gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
  gl.enable(gl.CULL_FACE);       // solids have an inside that should never be drawn
  gl.cullFace(gl.BACK);
  gl.frontFace(gl.CCW);

  gl.useProgram(sceneProgram);
  gl.bindVertexArray(sceneVao);

  gl.uniformMatrix4fv(su.uViewProj, false, f.subarray(0, 16));
  gl.uniform2f(su.uAnchor, f[16], f[17]);
  gl.uniform1f(su.uUnitsPerMetre, f[18]);
  gl.uniform1f(su.uGroundUnitsPerMetre, f[19]);
  gl.uniform3f(su.uLightDir, f[20], f[21], f[22]);
  gl.uniform1f(su.uFadeStart, f[23]);
  gl.uniform1f(su.uFadeEnd, f[24]);
  gl.uniform1f(su.uBaseShadeMetres, f[25]);

  let drawn = 0;
  const STRIDE = 32;             // bytes per SceneInstance
  const MESH_STRIDE = 28;        // bytes per mesh vertex: position, normal, ground height
  for (let i = 0; i < count; i++) {
    const mesh = meshes[d[i * 3]];
    const instanceBuffer = d[i * 3 + 1];
    const instances = d[i * 3 + 2];
    if (!mesh || instances === 0 || instanceBuffer === 0) continue;

    gl.bindBuffer(gl.ARRAY_BUFFER, mesh.vbo);
    gl.enableVertexAttribArray(sa.aPos);
    gl.vertexAttribPointer(sa.aPos, 3, gl.FLOAT, false, MESH_STRIDE, 0);
    gl.vertexAttribDivisor(sa.aPos, 0);
    gl.enableVertexAttribArray(sa.aNormal);
    gl.vertexAttribPointer(sa.aNormal, 3, gl.FLOAT, false, MESH_STRIDE, 12);
    gl.vertexAttribDivisor(sa.aNormal, 0);
    gl.enableVertexAttribArray(sa.aGround);
    gl.vertexAttribPointer(sa.aGround, 1, gl.FLOAT, false, MESH_STRIDE, 24);
    gl.vertexAttribDivisor(sa.aGround, 0);

    gl.bindBuffer(gl.ARRAY_BUFFER, objs[instanceBuffer]);
    gl.enableVertexAttribArray(sa.iPos);
    gl.vertexAttribPointer(sa.iPos, 3, gl.FLOAT, false, STRIDE, 0);
    gl.vertexAttribDivisor(sa.iPos, 1);
    gl.enableVertexAttribArray(sa.iYaw);
    gl.vertexAttribPointer(sa.iYaw, 1, gl.FLOAT, false, STRIDE, 12);
    gl.vertexAttribDivisor(sa.iYaw, 1);
    gl.enableVertexAttribArray(sa.iScale);
    gl.vertexAttribPointer(sa.iScale, 1, gl.FLOAT, false, STRIDE, 16);
    gl.vertexAttribDivisor(sa.iScale, 1);
    gl.enableVertexAttribArray(sa.iColor);
    gl.vertexAttribPointer(sa.iColor, 3, gl.FLOAT, false, STRIDE, 20);
    gl.vertexAttribDivisor(sa.iColor, 1);

    gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, mesh.ebo);
    gl.drawElementsInstanced(gl.TRIANGLES, mesh.count, gl.UNSIGNED_INT, 0, instances);
    drawn += instances;
  }

  gl.disable(gl.CULL_FACE);
  gl.bindVertexArray(null);
  gl.bindBuffer(gl.ARRAY_BUFFER, null);
  gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, null);
  return drawn;
}

export function dispose() {
  if (!gl) return;
  if (program) gl.deleteProgram(program);
  if (vao) gl.deleteVertexArray(vao);
  for (const o of objs) { if (o) { try { gl.deleteTexture(o); } catch {} try { gl.deleteBuffer(o); } catch {} } }
  objs.length = 1; free.length = 0;
  program = vao = null;

  // The solid-model program keeps its own buffers outside `objs`, so they are released here too.
  if (sceneProgram) gl.deleteProgram(sceneProgram);
  if (sceneVao) gl.deleteVertexArray(sceneVao);
  for (const m of meshes) { if (m) { gl.deleteBuffer(m.vbo); gl.deleteBuffer(m.ebo); } }
  meshes.length = 1;
  sceneProgram = sceneVao = null;
}
