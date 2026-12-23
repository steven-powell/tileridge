// Canvas plumbing for the embeddable map: sizing, the frame loop, and input.
//
// Kept separate from tileridge-webgl.js, which is only the rendering backend. This half is what a
// host page touches.

let onFrame = null, onPointer = null, onWheel = null, onPinch = null;
let canvas = null, running = false, dirty = true;

// Fingers currently on the glass, by their pointer id, and the gap between the first two. Two
// fingers mean a pinch, which the map reads as a zoom about the point between them; while that
// is happening the ordinary drag has to stop, or the map pans as well as zooming.
const touches = new Map();
let pinchGap = 0;

// Which modifier keys were held, in the order TileRidge.Scene.MapModifierKeys declares them.
const mods = e => (e.shiftKey ? 1 : 0) | (e.ctrlKey ? 2 : 0) | (e.altKey ? 4 : 0) | (e.metaKey ? 8 : 0);

// The callbacks arrive as real functions marshalled from C#, so the host page wires nothing.
export function attach(canvasId, frameCb, pointerCb, wheelCb, pinchCb) {
  canvas = document.getElementById(canvasId);
  if (!canvas) throw new Error(`TileRidge: no element with id "${canvasId}"`);
  onFrame = frameCb; onPointer = pointerCb; onWheel = wheelCb; onPinch = pinchCb || null;

  canvas.style.touchAction = 'none';        // let us handle drag, not the browser's panning
  canvas.tabIndex = canvas.tabIndex >= 0 ? canvas.tabIndex : 0;   // so a click can focus it

  const pos = e => {
    const r = canvas.getBoundingClientRect();
    return [e.clientX - r.left, e.clientY - r.top];
  };
  // phase | button << 8 | clicks << 16 | modifiers << 24, because the bridge takes three
  // arguments and two of them are the position.
  const packed = (phase, e, clicks) =>
    (phase & 0xFF) | ((e.button & 0xFF) << 8) | (((clicks || 0) & 0xFF) << 16) | ((mods(e) & 0xFF) << 24);

  const gap = () => {
    const [a, b] = [...touches.values()];
    return Math.hypot(a[0] - b[0], a[1] - b[1]);
  };
  const midpoint = () => {
    const [a, b] = [...touches.values()];
    return [(a[0] + b[0]) / 2, (a[1] + b[1]) / 2];
  };

  canvas.addEventListener('pointerdown', e => {
    // Guarded, and not as a formality. Capture throws for a pointer the browser does not know
    // about, and it is the first statement in the handler: when it threw, the rest of this -
    // the touch bookkeeping, the press itself - never ran at all, and the map simply did not
    // respond. Everything below is the point of the handler; capture is a convenience.
    try { canvas.setPointerCapture(e.pointerId); } catch {}
    canvas.focus();
    const [x, y] = pos(e);
    if (e.pointerType === 'touch') {
      touches.set(e.pointerId, [x, y]);
      if (touches.size === 2) {
        // The finger that was dragging gives it up: from here the gesture is a pinch.
        pinchGap = gap();
        onPointer(packed(2, e, 0), x, y);
        return;
      }
    }
    if (touches.size < 2) onPointer(packed(0, e, e.detail), x, y);
  });
  canvas.addEventListener('pointermove', e => {
    const [x, y] = pos(e);
    if (e.pointerType === 'touch' && touches.has(e.pointerId)) {
      touches.set(e.pointerId, [x, y]);
      if (touches.size === 2) {
        const now = gap();
        if (onPinch && pinchGap > 1 && now > 1) {
          const [mx, my] = midpoint();
          onPinch(mx, my, pinchGap / now);
        }
        pinchGap = now;
        return;
      }
    }
    if (touches.size < 2) onPointer(packed(1, e, 0), x, y);
  });
  canvas.addEventListener('pointerup', e => {
    try { canvas.releasePointerCapture(e.pointerId); } catch {}
    const [x, y] = pos(e);
    const wasPinching = touches.size >= 2;
    touches.delete(e.pointerId);
    if (touches.size < 2) pinchGap = 0;
    if (!wasPinching) onPointer(packed(2, e, e.detail), x, y);
  });
  canvas.addEventListener('pointercancel', e => {
    const [x, y] = pos(e);
    touches.delete(e.pointerId);
    if (touches.size < 2) pinchGap = 0;
    onPointer(2, x, y);
  });
  canvas.addEventListener('contextmenu', e => e.preventDefault());   // right-drag tilts instead
  canvas.addEventListener('wheel', e => {
    e.preventDefault();
    const [x, y] = pos(e);
    // deltaMode 1 is lines, 2 is pages; normalise everything to notches.
    const scale = e.deltaMode === 1 ? 16 : e.deltaMode === 2 ? 100 : 1;
    onWheel(x, y, (e.deltaY * scale) / 100);
  }, { passive: false });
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
  const el = document.getElementById('tileridge-status');
  if (el) el.textContent = text;
}
