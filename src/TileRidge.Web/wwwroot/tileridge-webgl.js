// The WebGL2 half of TileRidge's browser backend.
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

// A generation per slot. Slots are reused, so anything that remembers a handle - the vertex
// array cache below - has to be able to tell the buffer it was built against from a different
// buffer that landed in the same slot afterwards.
const epochs = [0];

function put(o) {
  if (free.length) { const i = free.pop(); objs[i] = o; return i; }
  objs.push(o); epochs.push(0); return objs.length - 1;
}
function drop(i) { if (i > 0 && objs[i] !== undefined) { objs[i] = null; epochs[i] = (epochs[i] | 0) + 1; free.push(i); } }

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

// Extension names as WebGL spells them, with no GL_ prefix. Reported so the C# side can decide
// what to offer from the same capability record the desktop uses.
export function extensions() {
  const list = gl.getSupportedExtensions();
  return list ? list.join(' ') : '';
}

// ---- optional graphics-card features ---------------------------------------
//
// Multisampling in WebGL2 is the same work as on the desktop: draw into a multisampled
// renderbuffer and blit-resolve into the canvas. It could instead be asked for as an
// `antialias: true` context attribute, but that is fixed when the context is made, and a switch
// that needs the page reloaded to take effect is not a switch.
let msaaFbo = null, msaaColor = null, msaaDepth = null;
let msaaW = 0, msaaH = 0, msaaSamples = 0, msaaActive = false, msaaReason = '';
let anisoLevel = 8;
let timerExt = null, timerQuery = null, timerLast = -1, timerWanted = false, timerReason = '';
let msaaFailedAt = 0;   // a sample count already proven not to work in this browser
let needsRedraw = false;
let stateChanged = false;


const liveTextures = new Set();

export function applyGpu(samples, anisotropy, timing) {
  dropSceneCache();
  // Anisotropy has to reach textures that already exist, or the switch looks dead until the
  // tile cache turns over.
  const maxA = gl.aniso ? gl.getParameter(gl.aniso.MAX_TEXTURE_MAX_ANISOTROPY_EXT) : 1;
  const wantA = Math.max(1, Math.min(anisotropy, maxA));
  if (gl.aniso && Math.abs(wantA - anisoLevel) > 0.01) {
    anisoLevel = wantA;
    for (const t of liveTextures) {
      gl.bindTexture(gl.TEXTURE_2D, objs[t]);
      gl.texParameterf(gl.TEXTURE_2D, gl.aniso.TEXTURE_MAX_ANISOTROPY_EXT, wantA);
    }
    gl.bindTexture(gl.TEXTURE_2D, null);
  } else if (!gl.aniso) {
    anisoLevel = 1;
  }

  const maxS = gl.getParameter(gl.MAX_SAMPLES) | 0;
  let wantS = samples > 1 ? samples : 0;
  if (wantS !== msaaFailedAt) msaaReason = '';
  if (wantS > maxS && maxS > 0) { wantS = maxS; msaaReason = 'capped to the context maximum of ' + maxS; }
  // A count already proven not to work here is not re-armed every frame: that would allocate,
  // draw into it, fail the resolve and release it on every single frame, with the canvas never
  // drawn into at all.
  if (wantS > 1 && wantS === msaaFailedAt) wantS = 0;
  else if (wantS !== msaaFailedAt) msaaFailedAt = 0;
  if (wantS !== msaaSamples) { releaseMsaa(); msaaSamples = wantS; }

  timerWanted = !!timing;
  if (!timerWanted) {
    // Forget the last reading, or it keeps being reported next to "timing: off".
    timerLast = -1;
    if (timerQuery) { try { if (timerQuery.started) gl.endQuery(timerExt.TIME_ELAPSED_EXT); } catch {} gl.deleteQuery(timerQuery); timerQuery = null; }
  }
  if (timerWanted && !timerExt) {
    timerExt = gl.getExtension('EXT_disjoint_timer_query_webgl2');
    if (!timerExt) {
      timerWanted = false;
      timerReason = 'browser does not expose EXT_disjoint_timer_query_webgl2';
    } else {
      timerReason = '';
    }
  }
  return 1;
}

/// Reported back so the C# side never has to guess what actually happened in here.
export function gpuState() {
  return JSON.stringify({
    anisotropy: gl.aniso ? anisoLevel : 0,
    maxAnisotropy: gl.aniso ? gl.getParameter(gl.aniso.MAX_TEXTURE_MAX_ANISOTROPY_EXT) : 0,
    samples: msaaSamples,
    maxSamples: gl.getParameter(gl.MAX_SAMPLES) | 0,
    msaaReason: msaaReason,
    timing: timerWanted && !!timerExt,
    timerReason: timerReason,
    gpuMs: timerLast,
  });
}

function releaseMsaa() {
  if (msaaColor) gl.deleteRenderbuffer(msaaColor);
  if (msaaDepth) gl.deleteRenderbuffer(msaaDepth);
  if (msaaFbo) gl.deleteFramebuffer(msaaFbo);
  msaaColor = msaaDepth = msaaFbo = null;
  msaaW = msaaH = 0;
  msaaActive = false;
}
let msaaJustBuilt = false;

function ensureMsaa(w, h) {
  if (msaaFbo && msaaW === w && msaaH === h) return true;
  releaseMsaa();
  msaaFbo = gl.createFramebuffer();
  gl.bindFramebuffer(gl.FRAMEBUFFER, msaaFbo);
  msaaColor = gl.createRenderbuffer();
  gl.bindRenderbuffer(gl.RENDERBUFFER, msaaColor);
  // The format has to match the canvas, not merely be renderable. Resolving a multisampled
  // framebuffer requires identical internal formats, and the canvas was asked for with
  // `alpha: false`, which makes it RGB8 — against RGBA8 the blit fails with INVALID_OPERATION,
  // measured in Chrome. There is no portable query for the default framebuffer's format, so it
  // comes from the attributes the context was created with.
  const colourFormat = gl.getContextAttributes().alpha ? gl.RGBA8 : gl.RGB8;
  gl.renderbufferStorageMultisample(gl.RENDERBUFFER, msaaSamples, colourFormat, w, h);
  gl.framebufferRenderbuffer(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.RENDERBUFFER, msaaColor);
  msaaDepth = gl.createRenderbuffer();
  gl.bindRenderbuffer(gl.RENDERBUFFER, msaaDepth);
  gl.renderbufferStorageMultisample(gl.RENDERBUFFER, msaaSamples, gl.DEPTH_COMPONENT24, w, h);
  gl.framebufferRenderbuffer(gl.FRAMEBUFFER, gl.DEPTH_ATTACHMENT, gl.RENDERBUFFER, msaaDepth);
  const status = gl.checkFramebufferStatus(gl.FRAMEBUFFER);
  if (status !== gl.FRAMEBUFFER_COMPLETE) {
    msaaReason = 'framebuffer incomplete (0x' + status.toString(16) + ') at ' + w + 'x' + h + ' ' + msaaSamples + 'x';
    releaseMsaa();
    msaaFailedAt = msaaSamples;
    msaaSamples = 0;
    stateChanged = true;
    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
    return false;
  }
  msaaW = w; msaaH = h;
  msaaJustBuilt = true;    // so the next resolve is checked for an error, and later ones are not
  return true;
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
                      'uOverlayOpacity','uLightDir','uHillshade','uDaylight',
                      'uLightPos','uLightDirCone','uLightColour','uLightCount',
                      'uVector','uVectorUv','uVectorOpacity',
                      'uGlobe','uGlobeRadius','uGlobeYr','uGlobeInvR',
                      'uNight','uNightUv','uNightOpacity','uSunGeo','uPolarCap',
                      'uData','uDataUv','uDataOpacity','uDataLit'])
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
    const max = Math.max(1, Math.min(anisoLevel, gl.getParameter(gl.aniso.MAX_TEXTURE_MAX_ANISOTROPY_EXT)));
    gl.texParameterf(gl.TEXTURE_2D, gl.aniso.TEXTURE_MAX_ANISOTROPY_EXT, max);
  }
  gl.bindTexture(gl.TEXTURE_2D, null);
  const handle = put(tex);
  liveTextures.add(handle);   // so a later anisotropy change reaches tiles already resident
  return handle;
}
export function deleteTexture(h) { if (h > 0) { liveTextures.delete(h); gl.deleteTexture(objs[h]); drop(h); } }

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
  // Cleared here, not in endFrame: a framebuffer that will not build reports from this function,
  // and clearing at the end of the frame would throw that away before anyone read it.
  needsRedraw = false;
  stateChanged = false;
  if (canvas.width !== pxW || canvas.height !== pxH) { canvas.width = pxW; canvas.height = pxH; }

  if (timerWanted && timerExt && !timerQuery) {
    // Read the previous frame's result before starting another: asking for this frame's would
    // mean waiting for the GPU, which would make the measurement the cost.
    timerQuery = gl.createQuery();
    gl.beginQuery(timerExt.TIME_ELAPSED_EXT, timerQuery);
    timerQuery.started = true;
  }

  msaaActive = msaaSamples > 1 && ensureMsaa(pxW, pxH);
  // Framebuffer 0 is the canvas, which is null here.
  dropSceneCache();
  gl.bindFramebuffer(gl.FRAMEBUFFER, msaaActive ? msaaFbo : null);
  gl.viewport(0, 0, pxW, pxH);
  gl.clearColor(r, g, b, a);
  // Writing has to be on or the depth clear does nothing, and a scene pass can have left it off
  // for a see-through surface.
  gl.depthMask(true);
  gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
}

// Returns a bitmask — 1: another frame is needed, 2: the reported state changed and must be
// read again. Through the return value rather than further calls, because every crossing costs
// about 4.6 microseconds and this one happens every frame.
export function endFrame() {
  if (msaaActive && msaaFbo) {
    // Identical rectangles and NEAREST: the one form of multisample resolve WebGL2 allows.
    gl.bindFramebuffer(gl.READ_FRAMEBUFFER, msaaFbo);
    gl.bindFramebuffer(gl.DRAW_FRAMEBUFFER, null);
    gl.blitFramebuffer(0, 0, msaaW, msaaH, 0, 0, msaaW, msaaH, gl.COLOR_BUFFER_BIT, gl.NEAREST);
    // Only checked on the frames that could newly fail. getError is a synchronous round trip
    // to the GPU process, which is not something to spend on every frame once it has worked.
    if (msaaJustBuilt) {
      msaaJustBuilt = false;
      const err = gl.getError();
      if (err !== gl.NO_ERROR) {
        msaaReason = 'resolve blit failed (0x' + err.toString(16) + '); multisampling turned off';
        msaaFailedAt = msaaSamples;
        msaaSamples = 0;
        releaseMsaa();
        // The drawing went somewhere we could not copy out of, so the canvas has nothing.
        needsRedraw = true;
        stateChanged = true;
      }
    }
    gl.bindFramebuffer(gl.FRAMEBUFFER, null);
    msaaActive = false;
  }

  if (timerQuery && timerQuery.started) {
    gl.endQuery(timerExt.TIME_ELAPSED_EXT);
    timerQuery.started = false;
    timerQuery.ended = true;
    needsRedraw = true;     // one more frame, to collect what was just measured
  } else if (timerQuery && timerQuery.ended) {
    const disjoint = gl.getParameter(timerExt.GPU_DISJOINT_EXT);
    if (gl.getQueryParameter(timerQuery, gl.QUERY_RESULT_AVAILABLE)) {
      if (!disjoint) timerLast = gl.getQueryParameter(timerQuery, gl.QUERY_RESULT) / 1e6;
      gl.deleteQuery(timerQuery);
      timerQuery = null;
      // Say the state moved, so the reading crosses to C# in this call rather than waiting for
      // the next frame's apply — on a still view there is no next frame, and the measurement
      // would sit here unread. And ask for one more frame, because the stats for the frame just
      // finished were built before this ran: without it the figure arrives but is never shown.
      stateChanged = true;
      needsRedraw = true;
    } else {
      needsRedraw = true;   // not ready yet; keep the frames coming until it is
    }
  }
  return (needsRedraw ? 1 : 0) | (stateChanged ? 2 : 0);
}

// One call per frame. `tiles` is an array of TileDrawRecord: 3 uint32 handles then 13 floats,
// 64 bytes each, laid out by the C# struct.
export function drawTiles(frame, tiles, count) {
  dropSceneCache();
  if (!program || count === 0) return 0;

  const f = new Float32Array(frame.slice().buffer);        // 16 matrix floats then 21 scalars
  const raw = tiles.slice();
  // Twenty floats a record, matching TileDrawRecord field for field. A field added anywhere but
  // the end would shift every one after it, which is why they are only ever appended.
  const ints = new Uint32Array(raw.buffer, raw.byteOffset, count * 20);
  const flts = new Float32Array(raw.buffer, raw.byteOffset, count * 20);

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
  gl.uniform1i(u.uVector, 2);
  gl.uniform1i(u.uNight, 3);
  gl.uniform1i(u.uData, 4);
  gl.uniformMatrix4fv(u.uViewProj, false, f.subarray(0, 16));
  gl.uniform1f(u.uOpacity, f[16]);
  gl.uniform1f(u.uOverlayOpacity, f[17]);
  uploadLights(u);
  gl.uniform1f(u.uHillshade, f[18]);
  gl.uniform3f(u.uLightDir, f[19], f[20], f[21]);
  gl.uniform1f(u.uFadeStart, f[22]);
  gl.uniform1f(u.uFadeEnd, f[23]);
  // Appended in TileFrameUniforms, so each reads one past the end of what used to be here.
  gl.uniform1f(u.uDaylight, f[24]);
  gl.uniform1f(u.uVectorOpacity, f[25]);
  gl.uniform1f(u.uGlobe, f[26]);
  gl.uniform1f(u.uGlobeRadius, f[27]);
  gl.uniform1f(u.uGlobeYr, f[28]);
  gl.uniform1f(u.uGlobeInvR, f[29]);
  gl.uniform3f(u.uSunGeo, f[30], f[31], f[32]);
  gl.uniform1f(u.uNightOpacity, f[33]);
  gl.uniform3f(u.uPolarCap, f[34], f[35], f[36]);
  gl.uniform1f(u.uDataOpacity, f[37]);
  gl.uniform1f(u.uDataLit, f[38]);

  let drawn = 0;
  for (let i = 0; i < count; i++) {
    const o = i * 28;
    const tex = ints[o], ov = ints[o + 1], hb = ints[o + 2], vec = ints[o + 16], ni = ints[o + 20], da = ints[o + 24];
    if (!tex) continue;

    gl.activeTexture(gl.TEXTURE0); gl.bindTexture(gl.TEXTURE_2D, objs[tex]);
    gl.activeTexture(gl.TEXTURE1); gl.bindTexture(gl.TEXTURE_2D, ov ? objs[ov] : blankOverlay);
    gl.activeTexture(gl.TEXTURE2); gl.bindTexture(gl.TEXTURE_2D, vec ? objs[vec] : blankOverlay);
    gl.activeTexture(gl.TEXTURE3); gl.bindTexture(gl.TEXTURE_2D, ni ? objs[ni] : blankOverlay);
    gl.activeTexture(gl.TEXTURE4); gl.bindTexture(gl.TEXTURE_2D, da ? objs[da] : blankOverlay);

    gl.bindBuffer(gl.ARRAY_BUFFER, hb ? objs[hb] : flatHeights);
    gl.vertexAttribPointer(terrainAttrib, terrainStride, gl.FLOAT, false, terrainStride * 4, 0);

    gl.uniform4f(u.uTileRect, flts[o + 3], flts[o + 4], flts[o + 5], flts[o + 6]);
    gl.uniform3f(u.uColorUv, flts[o + 7], flts[o + 8], flts[o + 9]);
    gl.uniform3f(u.uOverlayUv, flts[o + 10], flts[o + 11], flts[o + 12]);
    gl.uniform1f(u.uUnitsPerMetre, flts[o + 13]);
    gl.uniform1f(u.uSkirtDepth, flts[o + 14]);
    gl.uniform1f(u.uBaseHeight, flts[o + 15]);
    gl.uniform3f(u.uVectorUv, flts[o + 17], flts[o + 18], flts[o + 19]);
    gl.uniform3f(u.uNightUv, flts[o + 21], flts[o + 22], flts[o + 23]);
    gl.uniform3f(u.uDataUv, flts[o + 25], flts[o + 26], flts[o + 27]);

    gl.drawElements(gl.TRIANGLES, indexCount, gl.UNSIGNED_SHORT, 0);
    drawn++;
  }

  gl.bindVertexArray(null);
  gl.activeTexture(gl.TEXTURE4); gl.bindTexture(gl.TEXTURE_2D, null);
  gl.activeTexture(gl.TEXTURE3); gl.bindTexture(gl.TEXTURE_2D, null);
  gl.activeTexture(gl.TEXTURE1); gl.bindTexture(gl.TEXTURE_2D, null);
  gl.activeTexture(gl.TEXTURE0); gl.bindTexture(gl.TEXTURE_2D, null);
  gl.bindBuffer(gl.ARRAY_BUFFER, null);
  return drawn;
}

// ---- solid models: vehicles, people, extruded buildings ----------------------------------
//
// One program, one vertex array. A mesh is a pair of buffers with an index count; an instance
// buffer is per-object data read with an attribute divisor, which is core in WebGL2 and needs no
// extension. The attribute layout has to match the C# SceneInstance struct exactly: three floats
// of position, then yaw, scale and three of colour, 32 bytes in all.

let sceneProgram = null;

// Everything below exists because the engine raises a scene pass per tile - one for each building
// tile's mesh, each road surface, each patch of water, each kind of tree - and every one of those
// crossings used to re-send the whole frame: the program, the draw state, two dozen uniforms and
// the lights, of which only the anchor differs between one tile and the next. Measured over New
// York: 128 scene passes a frame, 296 draws, and about 9,000 GL calls, of which 4,353 were nothing
// but re-pointing the same nine vertex attributes.
//
// The cache is deliberately narrow: it holds only for a run of consecutive scene passes, and
// anything else that touches GL state - a new frame, the tiles, the sky, the weather - drops it.
// That way no assumption outlives the only stretch of the frame it is known to be true for.
let sceneFresh = false;        // program, draw state, lights and palette are already set
let sceneSent = null;          // the frame floats as last sent, for setting only what moved

function dropSceneCache() { sceneFresh = false; sceneSent = null; }

// One vertex array per mesh-and-instance-buffer pair, which is what a draw actually needs. Held on
// the mesh, so deleting a mesh takes its arrays with it, and stamped with the instance buffer's
// generation, so a recycled handle cannot be mistaken for the buffer the array was built against.
function sceneVaoFor(mesh, bufferHandle) {
  let cached = mesh.vaos && mesh.vaos.get(bufferHandle);
  if (cached) {
    if (cached.epoch === (epochs[bufferHandle] | 0)) return cached.vao;
    gl.deleteVertexArray(cached.vao);
    mesh.vaos.delete(bufferHandle);
  }

  const vaoNew = gl.createVertexArray();
  gl.bindVertexArray(vaoNew);

  const STRIDE = 36;             // bytes per SceneInstance: 5 floats, then rgba
  const MESH_STRIDE = 40;        // position, normal, ground, style, wall bay and storey
  gl.bindBuffer(gl.ARRAY_BUFFER, mesh.vbo);
  for (const [name, size, offset] of [['aPos', 3, 0], ['aNormal', 3, 12], ['aGround', 1, 24],
                                      ['aStyle', 1, 28], ['aWall', 2, 32]]) {
    gl.enableVertexAttribArray(sa[name]);
    gl.vertexAttribPointer(sa[name], size, gl.FLOAT, false, MESH_STRIDE, offset);
    gl.vertexAttribDivisor(sa[name], 0);
  }
  gl.bindBuffer(gl.ARRAY_BUFFER, objs[bufferHandle]);
  for (const [name, size, offset] of [['iPos', 3, 0], ['iYaw', 1, 12], ['iScale', 1, 16],
                                      ['iColor', 4, 20]]) {
    gl.enableVertexAttribArray(sa[name]);
    gl.vertexAttribPointer(sa[name], size, gl.FLOAT, false, STRIDE, offset);
    gl.vertexAttribDivisor(sa[name], 1);
  }
  // The element buffer belongs to the vertex array, so the draw needs no further binding.
  gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, mesh.ebo);

  if (!mesh.vaos) mesh.vaos = new Map();
  mesh.vaos.set(bufferHandle, { vao: vaoNew, epoch: epochs[bufferHandle] | 0 });
  return vaoNew;
}

// Which frame floats each scene uniform reads, so a pass can send the ones that moved and leave
// the rest. The ranges are half-open and must match drawScene's indices exactly; both are pinned
// against the C# struct by WebUniformLayoutTests.
let sceneUniformPlan = null;
function sceneUniforms() {
  if (sceneUniformPlan) return sceneUniformPlan;
  sceneUniformPlan = [
    [0, 16, f => gl.uniformMatrix4fv(su.uViewProj, false, f.subarray(0, 16))],
    [16, 18, f => gl.uniform2f(su.uAnchor, f[16], f[17])],
    [18, 19, f => gl.uniform1f(su.uUnitsPerMetre, f[18])],
    [19, 20, f => gl.uniform1f(su.uGroundUnitsPerMetre, f[19])],
    [36, 37, f => gl.uniform1f(su.uLitByLamps, f[36])],
    [20, 23, f => gl.uniform3f(su.uLightDir, f[20], f[21], f[22])],
    [23, 24, f => gl.uniform1f(su.uFadeStart, f[23])],
    [24, 25, f => gl.uniform1f(su.uFadeEnd, f[24])],
    [25, 26, f => gl.uniform1f(su.uBaseShadeMetres, f[25])],
    [26, 27, f => gl.uniform1f(su.uDaylight, f[26])],
    // f[27] is ReceivesShadows, which WebGL cannot act on: it has no ray query.
    [28, 29, f => gl.uniform1f(su.uStyleColouring, f[28])],
    [29, 32, f => gl.uniform3f(su.uEye, f[29], f[30], f[31])],
    [32, 33, f => gl.uniform1f(su.uReflections, f[32])],
    [33, 36, f => gl.uniform3f(su.uSky, f[33], f[34], f[35])],
    [37, 38, f => gl.uniform1f(su.uSkyStrength, f[37])],
    [38, 39, f => gl.uniform1f(su.uSkyHaze, f[38])],
    [39, 42, f => gl.uniform3f(su.uSunDir, f[39], f[40], f[41])],
  ];
  return sceneUniformPlan;
}
// Eight rgb triples, one per building style. Set when it changes rather than every frame: it
// changes when someone moves a colour picker, and not otherwise.
let stylePalette = null;
// Strength of the procedural facade, set alongside the other graphics-card switches.
let facadeDetail = 0;
const su = {};          // scene uniform locations by name
const sa = {};          // scene attribute locations by name
const meshes = [null];  // { vbo, ebo, count }

// ---- weather -----------------------------------------------------------------------------
// One instanced quad a particle, every position worked out in the shader from the instance
// index. The only buffer is the four corners, so turning the intensity up costs an instance
// count and nothing else: no allocation, and no interop crossing a frame.
let weatherProgram = null, weatherVao = null, weatherQuad = null;
const wu = {};

export function createWeatherProgram(vsSrc, fsSrc, quad) {
  const p = gl.createProgram();
  gl.attachShader(p, compile(gl.VERTEX_SHADER, vsSrc));
  gl.attachShader(p, compile(gl.FRAGMENT_SHADER, fsSrc));
  gl.linkProgram(p);
  if (!gl.getProgramParameter(p, gl.LINK_STATUS)) {
    throw new Error('weather program link failed: ' + gl.getProgramInfoLog(p));
  }
  weatherProgram = p;
  for (const n of ['uViewProj', 'uBoxOrigin', 'uBoxSize', 'uPhase', 'uAlong',
                   'uHalfWidthNdc', 'uBrightness']) {
    wu[n] = gl.getUniformLocation(p, n);
  }
  weatherVao = gl.createVertexArray();
  gl.bindVertexArray(weatherVao);
  weatherQuad = gl.createBuffer();
  gl.bindBuffer(gl.ARRAY_BUFFER, weatherQuad);
  gl.bufferData(gl.ARRAY_BUFFER, new Float32Array(quad.slice().buffer), gl.STATIC_DRAW);
  const aCorner = gl.getAttribLocation(p, 'aCorner');
  gl.enableVertexAttribArray(aCorner);
  gl.vertexAttribPointer(aCorner, 2, gl.FLOAT, false, 8, 0);
  gl.vertexAttribDivisor(aCorner, 0);
  gl.bindVertexArray(null);
}

export function drawWeather(weather, count) {
  dropSceneCache();
  if (!weatherProgram || count === 0) return 0;
  const f = new Float32Array(weather.slice().buffer);   // 16 matrix floats then four vec4s

  gl.enable(gl.DEPTH_TEST);
  gl.depthFunc(gl.LEQUAL);
  // Read the depth buffer so a drop behind a tower is hidden, but do not write it: one drop
  // must not mask the next.
  gl.depthMask(false);
  gl.enable(gl.BLEND);
  gl.blendFuncSeparate(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA, gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
  gl.disable(gl.CULL_FACE);

  gl.useProgram(weatherProgram);
  gl.bindVertexArray(weatherVao);
  gl.uniformMatrix4fv(wu.uViewProj, false, f.subarray(0, 16));
  gl.uniform3f(wu.uBoxOrigin, f[16], f[17], f[18]);
  gl.uniform3f(wu.uBoxSize, f[20], f[21], f[22]);
  gl.uniform3f(wu.uPhase, f[24], f[25], f[26]);
  gl.uniform3f(wu.uAlong, f[28], f[29], f[30]);
  gl.uniform2f(wu.uHalfWidthNdc, f[19], f[23]);
  gl.uniform1f(wu.uBrightness, f[27]);

  gl.drawArraysInstanced(gl.TRIANGLES, 0, 6, count);

  gl.bindVertexArray(null);
  gl.depthMask(true);
  return count;
}

let skyProgram = null, skyVao = null;
const sku = {};

export function createSkyProgram(vsSrc, fsSrc) {
  const p = gl.createProgram();
  gl.attachShader(p, compile(gl.VERTEX_SHADER, vsSrc));
  gl.attachShader(p, compile(gl.FRAGMENT_SHADER, fsSrc));
  gl.linkProgram(p);
  if (!gl.getProgramParameter(p, gl.LINK_STATUS)) {
    throw new Error('sky program link failed: ' + gl.getProgramInfoLog(p));
  }
  skyProgram = p;
  for (const n of ['uForward', 'uRight', 'uUp', 'uSunDir', 'uDaylight', 'uHaze', 'uSunDisc']) {
    sku[n] = gl.getUniformLocation(p, n);
  }
  // Nothing is bound to it, but WebGL2 still needs a vertex array object bound to draw at all.
  skyVao = gl.createVertexArray();
}

export function drawSky(sky) {
  dropSceneCache();
  if (!skyProgram) return 0;
  const f = new Float32Array(sky.slice().buffer);   // four vec4: forward, right, up, sun

  // Neither tested nor written: this pass stands in for the clear, so nothing is yet in front
  // of it and nothing after it should be occluded by a triangle at the far plane.
  gl.disable(gl.DEPTH_TEST);
  gl.depthMask(false);
  gl.disable(gl.BLEND);
  gl.disable(gl.CULL_FACE);

  gl.useProgram(skyProgram);
  gl.bindVertexArray(skyVao);
  gl.uniform3f(sku.uForward, f[0], f[1], f[2]);
  gl.uniform3f(sku.uRight, f[4], f[5], f[6]);
  gl.uniform3f(sku.uUp, f[8], f[9], f[10]);
  gl.uniform3f(sku.uSunDir, f[12], f[13], f[14]);
  gl.uniform1f(sku.uDaylight, f[3]);
  gl.uniform1f(sku.uHaze, f[7]);
  gl.uniform1f(sku.uSunDisc, f[11]);

  gl.drawArrays(gl.TRIANGLES, 0, 3);

  gl.bindVertexArray(null);
  gl.depthMask(true);
  gl.enable(gl.DEPTH_TEST);
  return 1;
}

export function createSceneProgram(vsSrc, fsSrc) {
  dropSceneCache();
  const p = gl.createProgram();
  gl.attachShader(p, compile(gl.VERTEX_SHADER, vsSrc));
  gl.attachShader(p, compile(gl.FRAGMENT_SHADER, fsSrc));
  gl.linkProgram(p);
  if (!gl.getProgramParameter(p, gl.LINK_STATUS)) {
    throw new Error('scene program link failed: ' + gl.getProgramInfoLog(p));
  }
  sceneProgram = p;
  for (const n of ['uViewProj', 'uAnchor', 'uUnitsPerMetre', 'uGroundUnitsPerMetre',
                   'uLightDir', 'uFadeStart', 'uFadeEnd', 'uBaseShadeMetres', 'uDaylight',
                   'uLightPos', 'uLightDirCone', 'uLightColour', 'uLightCount', 'uLitByLamps',
                   'uStylePalette', 'uStyleColouring', 'uFacadeDetail',
                   'uEye', 'uReflections', 'uSky',
                   'uSkyStrength', 'uSkyHaze', 'uSunDir']) {
    su[n] = gl.getUniformLocation(p, n);
  }
  for (const n of ['aPos', 'aNormal', 'aGround', 'aStyle', 'aWall', 'iPos', 'iYaw', 'iScale', 'iColor']) {
    sa[n] = gl.getAttribLocation(p, n);
  }
  return 1;
}

export function setFacadeDetail(strength) {
  dropSceneCache();
  facadeDetail = strength;
}

let mapLights = new Float32Array(0);
let mapLightCount = 0;

export function setLights(lights, count) {
  dropSceneCache();
  // Bytes on the wire, floats here, same as the palette.
  mapLights = new Float32Array(lights.slice().buffer);
  mapLightCount = count;
}

// Three vec4 a light, uploaded into whichever program is current. A program built before the
// lights existed reports null for every one of these and is left alone.
function uploadLights(u) {
  if (!u || u.uLightCount === null || u.uLightCount === undefined) return;
  gl.uniform1i(u.uLightCount, mapLightCount);
  if (mapLightCount === 0) return;
  const n = mapLightCount;
  const pos = new Float32Array(n * 4);
  const dir = new Float32Array(n * 4);
  const col = new Float32Array(n * 4);
  for (let i = 0; i < n; i++) {
    const at = i * 12;
    pos[i * 4] = mapLights[at]; pos[i * 4 + 1] = mapLights[at + 1];
    pos[i * 4 + 2] = mapLights[at + 2]; pos[i * 4 + 3] = mapLights[at + 3];
    dir[i * 4] = mapLights[at + 4]; dir[i * 4 + 1] = mapLights[at + 5];
    dir[i * 4 + 2] = mapLights[at + 6]; dir[i * 4 + 3] = mapLights[at + 7];
    col[i * 4] = mapLights[at + 8]; col[i * 4 + 1] = mapLights[at + 9];
    col[i * 4 + 2] = mapLights[at + 10]; col[i * 4 + 3] = mapLights[at + 11];
  }
  gl.uniform4fv(u.uLightPos, pos);
  gl.uniform4fv(u.uLightDirCone, dir);
  gl.uniform4fv(u.uLightColour, col);
}

export function setStylePalette(rgb) {
  dropSceneCache();
  // Bytes on the wire, floats here: the interop only marshals a byte view.
  stylePalette = new Float32Array(rgb.slice().buffer);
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
  if (m.vaos) { for (const e of m.vaos.values()) gl.deleteVertexArray(e.vao); m.vaos = null; }
  gl.deleteBuffer(m.vbo);
  gl.deleteBuffer(m.ebo);
  meshes[h] = null;
  dropSceneCache();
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
export function deleteInstances(h) {
  if (h <= 0) return;
  // Any vertex array built against this buffer goes with it. The generation stamp alone is not
  // enough: it only notices when the same mesh is later drawn with the same slot number, and a
  // mesh that outlives thousands of instance buffers - every tree mesh does - would otherwise
  // hold a dead array, and the buffer behind it, for each one.
  for (const m of meshes) {
    if (!m || !m.vaos) continue;
    const e = m.vaos.get(h);
    if (e) { gl.deleteVertexArray(e.vao); m.vaos.delete(h); }
  }
  gl.deleteBuffer(objs[h]);
  drop(h);
  dropSceneCache();
}

/// How many vertex arrays the scene pass is holding. Exported so a check can watch it settle
/// rather than climb.
export function sceneVaoCount() {
  let n = 0;
  for (const m of meshes) if (m && m.vaos) n += m.vaos.size;
  return n;
}

// `draws` is an array of SceneDrawRecord: mesh handle, instance buffer handle, instance count.
export function drawScene(frame, draws, count) {
  if (!sceneProgram || count === 0) return 0;

  const f = new Float32Array(frame.slice().buffer);   // 16 matrix floats then the scalars
  const d = new Uint32Array(draws.slice().buffer);

  if (!sceneFresh) {
    gl.enable(gl.DEPTH_TEST);
    gl.depthFunc(gl.LEQUAL);
    gl.depthMask(true);
    gl.enable(gl.BLEND);
    gl.blendFuncSeparate(gl.SRC_ALPHA, gl.ONE_MINUS_SRC_ALPHA, gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
    gl.enable(gl.CULL_FACE);       // solids have an inside that should never be drawn
    gl.cullFace(gl.BACK);
    gl.frontFace(gl.CCW);
    gl.useProgram(sceneProgram);
    uploadLights(su);
    if (stylePalette) gl.uniform3fv(su.uStylePalette, stylePalette);
    gl.uniform1f(su.uFacadeDetail, facadeDetail);
    for (const [, , send] of sceneUniforms()) send(f);
    sceneSent = f.slice();
    sceneSent.depthMask = true;
    sceneFresh = true;
  } else {
    // Only what moved since the last pass. Between two building tiles that is the anchor alone,
    // which is the whole reason this is here.
    for (const [from, to, send] of sceneUniforms()) {
      let moved = false;
      for (let i = from; i < to; i++) if (f[i] !== sceneSent[i]) { moved = true; break; }
      if (moved) { send(f); for (let i = from; i < to; i++) sceneSent[i] = f[i]; }
    }
  }

  let drawn = 0;
  for (let i = 0; i < count; i++) {
    // Four words per record, not three: mesh, instance buffer, count, and whether these are
    // see-through. The last is a bool in C#, which Sequential layout pads out to a whole word.
    const mesh = meshes[d[i * 4]];
    const instanceBuffer = d[i * 4 + 1];
    const instances = d[i * 4 + 2];
    const translucent = (d[i * 4 + 3] & 0xFF) !== 0;
    if (!mesh || instances === 0 || instanceBuffer === 0) continue;

    gl.bindVertexArray(sceneVaoFor(mesh, instanceBuffer));

    // A see-through thing reads the depth buffer but does not write it, or it would hide
    // whatever is drawn after it. Back faces stay culled: a draped shape carries every triangle
    // in both windings, so without culling each of its pixels would blend twice.
    if (sceneSent.depthMask !== !translucent) {
      gl.depthMask(!translucent);
      sceneSent.depthMask = !translucent;
    }

    gl.drawElementsInstanced(gl.TRIANGLES, mesh.count, gl.UNSIGNED_INT, 0, instances);
    drawn += instances;
  }

  gl.bindVertexArray(null);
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
  for (const m of meshes) {
    if (!m) continue;
    if (m.vaos) for (const e of m.vaos.values()) gl.deleteVertexArray(e.vao);
    gl.deleteBuffer(m.vbo); gl.deleteBuffer(m.ebo);
  }
  meshes.length = 1;
  sceneProgram = null;
  dropSceneCache();
  sceneUniformPlan = null;
}
