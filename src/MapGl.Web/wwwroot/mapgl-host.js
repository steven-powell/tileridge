// Canvas plumbing for the embeddable map: sizing, the frame loop, and input.
//
// Kept separate from mapgl-webgl.js, which is only the rendering backend. This half is what a
// host page touches.

let onFrame = null, onPointer = null, onWheel = null, onKey = null;
let canvas = null, running = false, dirty = true;

// The callbacks arrive as real functions marshalled from C#, so the host page wires nothing.
export function attach(canvasId, frameCb, pointerCb, wheelCb, keyCb) {
  canvas = document.getElementById(canvasId);
  if (!canvas) throw new Error(`MapGl: no element with id "${canvasId}"`);
  onFrame = frameCb; onPointer = pointerCb; onWheel = wheelCb; onKey = keyCb;

  canvas.style.touchAction = 'none';        // let us handle drag, not the browser's panning
  canvas.tabIndex = canvas.tabIndex >= 0 ? canvas.tabIndex : 0;   // so it can take key events

  const pos = e => {
    const r = canvas.getBoundingClientRect();
    return [e.clientX - r.left, e.clientY - r.top];
  };
  canvas.addEventListener('pointerdown', e => {
    canvas.setPointerCapture(e.pointerId); canvas.focus();
    const [x, y] = pos(e); onPointer(0 | (e.button << 8), x, y);
  });
  canvas.addEventListener('pointermove', e => { const [x, y] = pos(e); onPointer(1, x, y); });
  canvas.addEventListener('pointerup', e => {
    try { canvas.releasePointerCapture(e.pointerId); } catch {}
    const [x, y] = pos(e); onPointer(2 | (e.button << 8), x, y);
  });
  canvas.addEventListener('pointercancel', e => { const [x, y] = pos(e); onPointer(2, x, y); });
  canvas.addEventListener('contextmenu', e => e.preventDefault());   // right-drag tilts instead
  canvas.addEventListener('wheel', e => {
    e.preventDefault();
    const [x, y] = pos(e);
    // deltaMode 1 is lines, 2 is pages; normalise everything to notches.
    const scale = e.deltaMode === 1 ? 16 : e.deltaMode === 2 ? 100 : 1;
    onWheel(x, y, (e.deltaY * scale) / 100);
  }, { passive: false });
  canvas.addEventListener('keydown', e => {
    if (onKey(e.key) ) e.preventDefault();
  });

  new ResizeObserver(() => invalidate()).observe(canvas);
  window.addEventListener('resize', invalidate);

  running = true;
  requestAnimationFrame(tick);
  return 1;
}

export function devicePixelRatio() { return window.devicePixelRatio || 1; }

// A HttpClient created inside WebAssembly has no base address, so a relative URL is rejected
// outright. The page knows where it is; C# asks it.
export function baseUri() { return document.baseURI; }
export function invalidate() { dirty = true; }

// Draw only when something asked for it, exactly as the desktop hosts do. An idle map costs
// nothing, which matters more in a browser tab than it does on a desktop.
let last = 0;
function tick(now) {
  if (!running) return;
  if (dirty) {
    dirty = false;
    const dpr = window.devicePixelRatio || 1;
    const w = Math.max(1, Math.round(canvas.clientWidth * dpr));
    const h = Math.max(1, Math.round(canvas.clientHeight * dpr));
    const dt = last ? Math.min((now - last) / 1000, 0.25) : 1 / 60;
    last = now;
    onFrame(w, h, dt);
  }
  requestAnimationFrame(tick);
}

export function stop() { running = false; }
export function setStatus(text) {
  const el = document.getElementById('mapgl-status');
  if (el) el.textContent = text;
}
