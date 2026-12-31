// Page furniture for the standalone sample: the buttons that drive the map.
//
// The map itself needs none of this — it is one canvas. This file exists to show how a host page
// talks to it: C# exports a couple of methods, the page imports them and wires them to ordinary
// HTML, which is exactly what a Razor page or an MVC view would do.

let exports = null;

export function setExports(e) { exports = e; }

export function setPlaces(newlineSeparatedNames) {
  const host = document.getElementById('tileridge-places');
  if (!host) return;
  host.textContent = '';
  newlineSeparatedNames.split('\n').forEach((name, i) => {
    const b = document.createElement('button');
    b.textContent = name;
    b.onclick = () => exports?.Program.GoToPlace(i);
    host.appendChild(b);
  });
}

export function wireSun() {
  const b = document.getElementById('tileridge-sun');
  const speed = document.getElementById('tileridge-sun-speed');
  const state = document.getElementById('tileridge-sun-state');
  if (!b) return;
  const rate = () => Number(speed?.value ?? 1);
  b.onclick = () => {
    const on = exports?.Program.ToggleSun(rate());
    b.textContent = on ? 'Stop following the sun' : 'Follow the real sun';
    b.classList.toggle('on', !!on);
  };
  if (speed) speed.onchange = () => exports?.Program.SetSunSpeed(rate());
  const back = document.getElementById('tileridge-sun-back');
  const forward = document.getElementById('tileridge-sun-forward');
  if (back) back.onclick = () => exports?.Program.NudgeSun(-6);
  if (forward) forward.onclick = () => exports?.Program.NudgeSun(6);
  // The clock has to be read rather than pushed: it advances on its own, and the page is the
  // only thing that knows when to show it.
  setInterval(() => { if (state) state.textContent = exports?.Program.SunState() ?? ''; }, 500);
}

// Labelled from what the engine reports rather than from a flag kept here, so the buttons
// cannot drift out of step with the map. Exported because the wiring runs before the runtime
// has a view: called at wire time it reads a map that does not exist yet and labels the ground
// "off" while it is on, so Program.Main calls it again once the view is up.
export function paintGround() {
  const t = document.getElementById('tileridge-terrain');
  const h = document.getElementById('tileridge-hillshade');
  const on = !!exports?.Program.TerrainEnabled();
  if (t) { t.textContent = on ? '3D ground: on' : '3D ground: off'; t.classList.toggle('on', on); }
  const shade = Number(exports?.Program.HillshadeStrength() ?? 0);
  if (h) { h.textContent = shade > 0 ? 'Hillshade: on' : 'Hillshade: off'; h.classList.toggle('on', shade > 0); }
}

export function wireGround() {
  const t = document.getElementById('tileridge-terrain');
  const h = document.getElementById('tileridge-hillshade');
  if (t) t.onclick = () => { exports?.Program.ToggleTerrain(); paintGround(); };
  if (h) h.onclick = () => { exports?.Program.ToggleHillshade(); paintGround(); };
  paintGround();
}

export function wireGlobe() {
  const b = document.getElementById('tileridge-globe');
  if (!b) return;
  b.onclick = () => {
    const on = exports?.Program.ToggleGlobe();
    b.textContent = on ? 'Back to the map' : 'Globe';
    b.classList.toggle('on', !!on);
  };
}

export function wireCityLights() {
  const b = document.getElementById('tileridge-city-lights');
  if (!b) return;
  b.onclick = () => {
    const on = exports?.Program.ToggleCityLights();
    b.classList.toggle('on', !!on);
  };
}

export function wireRealWeather() {
  const b = document.getElementById('tileridge-real-weather');
  if (!b) return;
  b.onclick = () => {
    const field = exports?.Program.CycleWeatherField();
    b.textContent = field && field !== 'none' ? field : 'Weather';
    b.classList.toggle('on', !!field && field !== 'none');
  };
}

export function wireSpin() {
  const b = document.getElementById('tileridge-spin');
  if (!b) return;
  b.onclick = () => {
    const rate = Number(document.getElementById('tileridge-spin-rate')?.value ?? 12);
    const on = exports?.Program.ToggleSpin(rate);
    b.textContent = on ? 'Stop spinning' : 'Spin';
    b.classList.toggle('on', !!on);
  };
}

// The graphics-card switches. Shown with what the browser actually did, because WebGL2 cannot
// offer everything the desktop driver can and a switch that quietly does nothing is worse than
// no switch: free video memory is deliberately not reported by any browser, for instance.
export function repaintFacades() {
  document.getElementById('tileridge-facades')?.paint?.();
}

export function wireBuildingColours() {
  const b = document.getElementById('tileridge-building-colours');
  if (!b) return;
  b.onclick = () => {
    const on = !b.classList.contains('on');
    exports?.Program.SetBuildingColours(on);
    b.classList.toggle('on', on);
    b.textContent = on ? 'All one colour' : 'Colour by use';
  };
}

export function wireFacades() {
  const b = document.getElementById('tileridge-facades');
  if (!b) return;
  const paint = () => {
    // Read it back rather than remembering: a graphics preset sets this too, and a button
    // that showed what it last asked for would contradict the map beside it.
    const on = (exports?.Program.Facades() ?? 0) > 0;
    b.classList.toggle('on', on);
    b.textContent = on ? 'Plain walls' : 'Windows on walls';
  };
  b.onclick = () => { exports?.Program.SetFacades(b.classList.contains('on') ? 0 : 1); paint(); };
  b.paint = paint;
  paint();
}

export function wireGpu() {
  const show = () => {
    const el = document.getElementById('tileridge-gpu-status');
    if (el) el.textContent = exports?.Program.GpuFeatures() ?? '';
  };

  const msaa = document.getElementById('tileridge-msaa');
  if (msaa) msaa.onchange = () => { exports?.Program.SetMultisampling(Number(msaa.value)); setTimeout(show, 120); };

  const aniso = document.getElementById('tileridge-aniso');
  const anisoLabel = document.getElementById('tileridge-aniso-label');
  if (aniso) aniso.oninput = () => {
    exports?.Program.SetAnisotropy(Number(aniso.value));
    if (anisoLabel) anisoLabel.textContent = 'Anisotropy ' + aniso.value + 'x';
    setTimeout(show, 120);
  };

  // The preset writes over the settings without touching a control, so the controls are read
  // back from the engine afterwards. Without that the page would show its own stale numbers and
  // undo the preset the moment anyone moved any one of them.
  const timing = document.getElementById('tileridge-gpu-timing');

  const auto = document.getElementById('tileridge-gpu-auto');
  if (auto) auto.onchange = () => {
    exports?.Program.AutoConfigureGpu(Number(auto.value));
    // The preset is applied in a frame, not in the call above, so the read-back waits for a
    // frame rather than for a guessed number of milliseconds: on a still view a timer would
    // fire before anything had drawn and put the old values straight back on screen.
    requestAnimationFrame(() => requestAnimationFrame(() => {
      const msaaNow = exports?.Program.Multisampling() ?? 0;
      const anisoNow = exports?.Program.Anisotropy() ?? 8;
      const timingNow = exports?.Program.GpuTiming() ?? false;
      if (msaa) msaa.value = String(msaaNow);
      if (aniso) aniso.value = String(anisoNow);
      if (anisoLabel) anisoLabel.textContent = 'Anisotropy ' + Math.round(anisoNow) + 'x';
      if (timing) {
        timing.classList.toggle('on', timingNow);
        timing.textContent = timingNow ? 'Stop measuring GPU time' : 'Measure GPU time';
      }
      repaintFacades();
      show();
    }));
  };
  if (timing) timing.onclick = () => {
    const on = !timing.classList.contains('on');
    exports?.Program.SetGpuTiming(on);
    timing.classList.toggle('on', on);
    timing.textContent = on ? 'Stop measuring GPU time' : 'Measure GPU time';
    setTimeout(show, 200);
  };

  setTimeout(show, 400);
}

// Free sources first; Esri is last in the cycle. The label comes back from C# so the page never
// has to keep its own copy of the list.
export function wireBasemap() {
  const sel = document.getElementById('tileridge-basemap');
  if (!sel) return;

  // Options come from the C# table, so the list cannot drift out of step with what the
  // engine will actually load.
  const labels = (exports?.Program.BasemapLabels() ?? '').split('\n').filter((s) => s.length);
  sel.replaceChildren(
    ...labels.map((label, i) => {
      const o = document.createElement('option');
      o.value = String(i);
      o.textContent = label;
      return o;
    }),
  );
  sel.selectedIndex = exports?.Program.BasemapIndex() ?? 0;

  const show = (text) => {
    if (!text) return;
    const [label, attribution] = text.split('\n');
    const i = labels.indexOf(label);
    if (i >= 0) sel.selectedIndex = i;
    const a = document.getElementById('tileridge-attribution');
    if (a) a.textContent = attribution ?? '';
  };
  sel.onchange = () => {
    show(exports?.Program.SetBasemap(Number(sel.value)));
    // Choosing a basemap also sets the hillshade strength -- aerial imagery carries its own
    // shadows and is shaded twice -- so the ground buttons have to be told.
    paintGround();
    document.getElementById('tileridge')?.focus();
  };
  // The credit line for the source already showing, not only for one chosen later: the default
  // imagery is CC BY, so the attribution is a licence condition from the first frame.
  show(exports?.Program.CurrentBasemap());
}

// ---- streamed 3D buildings --------------------------------------------------

export function wireWorldBuildings() {
  const b = document.getElementById('tileridge-world-buildings');
  if (!b) return;
  let on = false;
  let poll = null;
  b.onclick = async () => {
    on = !on;
    b.disabled = true;
    setBuildingStatus(on ? 'resolving tile URL\u2026' : 'off');
    const result = await exports?.Program.SetWorldBuildings(on);
    // The buildings carry their own credit line, so the attribution has to be re-read.
    refreshAttribution();
    b.disabled = false;
    b.textContent = on ? 'Hide world buildings' : 'World buildings';
    b.classList.toggle('on', on);
    if (result !== 'on' && on) { on = false; b.textContent = 'World buildings'; b.classList.remove('on'); }
    setBuildingStatus(result);

    // Tiles arrive over a few seconds; poll briefly so the count is not frozen at zero.
    if (poll) { clearInterval(poll); poll = null; }
    if (on) {
      poll = setInterval(() => {
        const s = exports?.Program.WorldBuildingStatus();
        setBuildingStatus(s);
        if (s === 'off') { clearInterval(poll); poll = null; }
      }, 1000);
    }
  };
}

// ---- trees -------------------------------------------------------------------
//
// Planted from the same tiles the footprints come from, so this needs the buildings on.

// Clear, rain, snow and round again. One button rather than a menu, because the page is a
// strip of buttons and this is the only control the web head has for it.
export function wireWeather() {
  const b = document.getElementById('tileridge-weather');
  if (!b) return;
  const names = ['clear', 'rain', 'snow'];
  let kind = 0;
  b.onclick = () => {
    kind = (kind + 1) % 3;
    const count = exports?.Program.SetWeather(kind, 0.7);
    b.classList.toggle('on', kind !== 0);
    b.textContent = kind === 0
      ? 'Weather: clear'
      : `Weather: ${names[kind]} (${(count ?? 0).toLocaleString()})`;
  };
}

export function wireSky() {
  const b = document.getElementById('tileridge-sky');
  if (!b) return;
  let on = false;
  b.onclick = () => {
    on = !on;
    // Trust what the engine says it did, not what was asked for.
    on = exports?.Program.SetSky(on) ?? false;
    b.classList.toggle('on', on);
    b.textContent = on ? 'Sky: on' : 'Sky: off';
  };
}

// Dusk and a floodlight together, because neither alone shows anything.
export function wireFloodlight() {
  const b = document.getElementById('tileridge-floodlight');
  if (!b) return;
  let on = false;
  b.onclick = () => {
    on = !on;
    const count = exports?.Program.SetFloodlight(on);
    b.classList.toggle('on', on);
    b.textContent = on ? `Floodlight: dusk (${count ?? 0})` : 'Floodlight: off';
  };
}

export function wireRoads() {
  const b = document.getElementById('tileridge-roads');
  if (!b) return;
  b.onclick = () => {
    const on = !b.classList.contains('on');
    const got = exports?.Program.SetRoads(on);
    b.classList.toggle('on', got === true);
    b.textContent = got === true ? 'Hide the roads' : 'Draw roads';
  };
}

export function wireWater() {
  const b = document.getElementById('tileridge-water');
  if (!b) return;
  b.onclick = () => {
    const on = !b.classList.contains('on');
    // exports?.Program, not exports?.<Namespace>.Program: the other handlers settled that, and
    // guessing the longer form is how every one of these was broken on its first click.
    const got = exports?.Program.SetWater(on);
    b.classList.toggle('on', got === true);
    b.textContent = got === true ? 'Hide the water' : 'Draw water';
  };
}

export function wireTrees() {
  const b = document.getElementById('tileridge-trees');
  if (!b) return;
  b.onclick = () => {
    const on = !b.classList.contains('on');
    const got = exports?.Program.SetTrees(on);
    b.classList.toggle('on', got === true);
    b.textContent = got === true ? 'Clear the trees' : 'Plant trees';
  };
}

/// Re-reads the credit line. Exported so the buildings toggle can call it: the streamed
/// footprints are OpenStreetMap's under ODbL and must be credited while they are on screen.
export function refreshAttribution() {
  const text = exports?.Program.CurrentBasemap();
  if (!text) return;
  const a = document.getElementById('tileridge-attribution');
  if (a) a.textContent = text.split('\n')[1] ?? '';
}

function setBuildingStatus(text) {
  const label = document.getElementById('tileridge-world-building-status');
  if (label) label.textContent = text ?? '';
}

// ---- markers ---------------------------------------------------------------
//
// This is the pattern an ASP.NET page would use: the page owns the data, calls AddMarker for each
// pin, and is told which one was clicked. Nothing here knows anything about the renderer.

export function wireVectorLayer() {
  const b = document.getElementById('tileridge-vectors');
  const status = document.getElementById('tileridge-vector-status');
  if (!b) return;
  let on = false;
  b.onclick = () => {
    on = !on;
    const layers = exports?.Program.ShowDemoVectorLayer(on) ?? 0;
    b.textContent = on ? 'Hide vector layer' : 'Show vector layer';
    b.classList.toggle('on', on);
    if (status) status.textContent = on
      ? `${layers} Mapsui layer(s), drawn by Mapsui`
      : 'Off';
  };
}

export function wireMarkers() {
  const b = document.getElementById('tileridge-markers');
  if (!b) return;
  let on = false;
  b.onclick = () => {
    on = !on;
    const count = exports?.Program.ShowDemoMarkers(on) ?? 0;
    b.textContent = on ? 'Hide markers' : 'Show markers';
    b.classList.toggle('on', on);
    setMarkerStatus(on ? `${count} pins \u2014 click one` : 'Markers off');
  };
}

export function markerClicked(id, x, y, groundMetres) {
  setMarkerStatus(`Clicked: ${id || '(unnamed)'}${groundMetres ? ` at ${Math.round(groundMetres)} m` : ''}`);
}

function setMarkerStatus(text) {
  const label = document.getElementById('tileridge-marker-status');
  if (label) label.textContent = text;
}

// The city arrives after the map is already drawing, so its button is only wired up once the
// baked district has actually loaded.
export function setCity(description) {
  const label = document.getElementById('tileridge-city');
  if (label) label.textContent = description;
  const b = document.getElementById('tileridge-traffic');
  if (!b) return;
  b.disabled = false;
  b.classList.add('on');
  b.onclick = () => {
    const on = exports?.Program.ToggleTraffic();
    b.textContent = on ? 'Hide traffic' : 'Show traffic';
    b.classList.toggle('on', !!on);
  };
}

// ---- searching for a place, and the readout under the pointer ---------------------------
//
// Both go through ordinary exported methods, which is the point of this file: a Razor page or an
// MVC view would wire them up exactly like this.

export function wireSearch() {
  const box = document.getElementById('tileridge-search');
  const list = document.getElementById('tileridge-search-results');
  const note = document.getElementById('tileridge-search-note');
  if (!box || !list) return;

  let loaded = false;
  let loading = false;

  box.oninput = async () => {
    if (!loaded && !loading) {
      // Fetched on first use, not at start-up: it is three quarters of a megabyte, and holding
      // up the first frame of the map for a box most people never touch is the wrong trade.
      loading = true;
      if (note) note.textContent = 'Loading the place list…';
      const url = new URL('places/places.bin.gz', document.baseURI).href;
      const result = await exports?.Program.LoadPlaces(url);
      loading = false;
      if (typeof result === 'string' && result.startsWith('error')) {
        if (note) note.textContent = result;
        return;
      }
      loaded = true;
      if (note) note.textContent = `${Number(result).toLocaleString()} places.`;
    }
    if (!loaded) return;

    const typed = box.value.trim();
    list.textContent = '';
    if (typed.length < 2) {
      if (note) note.textContent = 'Type two letters or more.';
      return;
    }
    const lines = (exports?.Program.SearchPlaces(typed) || '').split('\n').filter(Boolean);
    lines.forEach((line, i) => {
      const [name, population] = line.split('\t');
      const b = document.createElement('button');
      b.style.display = 'block';
      b.style.width = '100%';
      b.style.textAlign = 'left';
      b.textContent = population ? `${name}   ${population}` : name;
      b.onclick = () => exports?.Program.GoToSearchResult(i);
      list.appendChild(b);
    });
    if (note) {
      note.textContent = lines.length === 0
        ? 'Nothing of that name.'
        : (exports?.Program.PlaceAttribution() || '');
    }
  };
}

export function wirePointerReadout() {
  const canvas = document.getElementById('tileridge');
  const out = document.getElementById('tileridge-pointer');
  if (!canvas || !out) return;
  // Read on a timer rather than on every move. The position is worked out on the C# side as the
  // pointer moves anyway; polling it at 10 Hz keeps the interop out of the move handler, which
  // is on the same single thread as the renderer.
  setInterval(() => {
    const text = exports?.Program.PointerPosition() || '';
    out.textContent = text || 'move the pointer over the map';
  }, 100);
}
