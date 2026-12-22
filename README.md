# TileRidge

A 3D map renderer built on **Mapsui**'s map model and **BruTile**'s tile sources, supporting
multiple viewing perspectives — classic 2D, or tilted to 30/45/60 degrees with true perspective.

One engine draws through three backends — **OpenGL**, **Vulkan** and **WebGL2** — and runs in
**Avalonia**, **WPF**, the **browser** (Avalonia on WebAssembly, or a plain canvas you can drop
into an ASP.NET page), and headlessly, as a console renderer that writes video frames.

![perspectives](docs/perspectives.png)

## Packages

| Package | What it is |
|---|---|
| `TileRidge.Core` | The engine: camera, tiles, terrain, hillshading, 3D buildings, traffic, markers, shapes. OpenGL; no UI framework. |
| `TileRidge.Avalonia` | An Avalonia control, drawing with OpenGL. |
| `TileRidge.Wpf` | A WPF control, drawing with OpenGL through GLWpfControl. |
| `TileRidge.Vulkan` | The Vulkan backend: procedural facades, and ray-traced shadows where the card has `VK_KHR_ray_query`. |
| `TileRidge.Avalonia.Vulkan` | An Avalonia control drawing with Vulkan. |
| `TileRidge.Web` | A WebGL2 control for WebAssembly. Ships its JavaScript as static web assets, so a host page finds it at `_content/TileRidge.Web/`. |
| `TileRidge.Render` | The headless renderer, as a .NET global tool: `dotnet tool install -g TileRidge.Render`, then `tileridge-render`. |

Build them with `dotnet pack -c Release -o artifacts/nuget`. Tests, samples and the other tools
are not packable, so that packs exactly the seven above.

## Why this is a renderer rather than a Mapsui back end

Mapsui's `Viewport` is `(CenterX, CenterY, Resolution, Rotation, Width, Height)`. There is no
pitch field, and `IMapRenderer.Render` is built around that viewport, so a tilted view cannot be
expressed through it. Implementing `IMapRenderer` in OpenGL would also mean reimplementing every
style and widget renderer Mapsui has.

TileRidge therefore keeps Mapsui as the **model and tile pipeline** — `Map`, `TileLayer`, projections,
`MPoint`/`MRect`, BruTile schemas and sources — and supplies its **own camera and GPU renderer**.
2D is not a separate path: it is simply `Pitch = 0`, and unit tests hold it to Mapsui's own
`ScreenToWorld`/`WorldToScreen` to sub-pixel tolerance.

## What it does and does not draw

**Scope in one line:** this is a BruTile-fed GPU tile renderer with a Mapsui interop shim.
It is *not* a rendering back end for Mapsui — Mapsui's own renderers, styles, widgets and
`Navigator` are not involved in drawing.

| | |
|---|---|
| ✅ Raster tile layers | BruTile `ITileSource` over a **power-of-two quadtree in EPSG:3857** (see below) |
| ✅ 2D, tilted and animated perspectives | orthographic or perspective, pitch 0–85, bearing |
| ✅ Per-tile level of detail | fine near the viewer, coarse towards the horizon |
| ✅ 3D terrain | real elevation, from AWS Terrain Tiles or any Terrarium-encoded source |
| ✅ Aerial imagery | Sentinel-2 cloudless by default, Esri selectable — see [Basemaps and overlays](#basemaps-and-overlays) |
| ✅ One transparent overlay | roads and labels composited over the basemap in the same pass |
| ✅ Relief shading | directional hillshade from the elevation data, with light direction |
| ✅ 3D buildings, cars and people | extruded OpenStreetMap footprints with instanced traffic — see [The 3D city](#the-3d-city) |
| ✅ Streamed 3D buildings worldwide | vector tiles from OpenFreeMap, anywhere the data exists — see [Buildings anywhere](#buildings-anywhere) |
| ✅ Markers you can click | pins that stand on the terrain and hit-test in screen space — see [Markers](#markers) |
| ✅ Runs in a browser | the same engine on WebGL2, via WebAssembly — see [On the web](#on-the-web) |
| ❌ Vector layers, labels, widgets | **not rendered** — see [Limitations](#limitations) |

### Free sources, and why they are the default

Every source below is keyless and CORS-enabled. The samples open on a free one and keep Esri
selectable rather than removing it, because Esri's imagery is genuinely better — the trade is a
licensing one, not a quality one.

| Source | Coverage | Levels | Licence | Cached to disk |
|---|---|---|---|---|
| **Sentinel-2 cloudless 2016** (EOX) — *default* | global | 0–18 | CC BY 4.0 | yes |
| OpenStreetMap | global | 0–19 | ODbL | yes, 30 days |
| **Canada Base Map** (NRCan) | Canada | 0–15 | Open Government Licence – Canada | yes |
| USGS Imagery | United States | 0–16 | US public domain | yes |
| USGS Topo | US to 16, elsewhere to 12 | 0–16 | US public domain | yes |
| Esri World Imagery / Transportation / Topo | global | 0–19/21 | Esri's terms | **no** |

Two of those need care, and both were settled by reading the services themselves rather than
documentation about them:

- **EOX publishes a layer per year, and only one of them is free of a non-commercial clause.**
  The unyeared `s2cloudless_3857` — titled "Sentinel-2 cloudless layer for 2016" — declares
  CC BY 4.0 in its own WMTS capabilities. Every layer from 2018 on declares CC BY-NC-SA 4.0.
  `Basemaps.Sentinel2Cloudless()` uses the 2016 one deliberately. It is a 10 m mosaic, so past
  about level 14 it is upsampled and visibly softer than Esri's aerial.
- **USGS *imagery* does not 404 outside the United States** — not at first. To level 12 it
  answers HTTP 200 with a byte-identical pure white JPEG, which would be drawn as white over the
  whole of Canada; it is rejected by hash, the same mechanism as Esri's grey placeholder. Past
  level 12 it answers a real 404, which needs no filter. **USGS *topo* is different**: measured
  over Ottawa, Vancouver and Yellowknife it draws real cartography to level 12, so it carries no
  filter at all.

The licences above are the identifiers each provider publishes — EOX's in its own WMTS
capabilities, Canada's in its dataset record, USGS's by virtue of being a US federal work. The
hosted *services* carry their own usage terms, which are not the same thing as the data licence
and are the provider's to change; read them before you depend on any of this in production. That
distinction is what the Esri caching carve-out below turns on.

### Canada, and why the obvious service does not work

Natural Resources Canada's best-known basemaps — `CBMT3978`, `CBCT3978` — are published in
**EPSG:3978, Canada Atlas Lambert**. Their WMTS advertises one tile matrix set, `default028mm`,
and no Web Mercator. Addressed as a Mercator XYZ tile the service returns **HTTP 200 and a fully
transparent image**, so it fails silently rather than visibly.

The renderer assumes a Web Mercator power-of-two quadtree everywhere — camera, ground plane,
elevation tile keys — so 3978 is a projection change, not a configuration change.

NRCan also publishes **`CBMT_CBCT_GEOM_3857`**, which is the same cartography on the standard
Web Mercator grid: verified 256 pixels, levels 0–23 advertised, origin
`(-20037508.343, 20037508.343)` and a top resolution of `156543.0339`. That is exactly what the
tile selector expects, so it needs no new code at all. `Basemaps.CanadaBaseMap()` uses it.

Lettering is a separate service, `CBMT_TXT_3857`, which suits the overlay slot: it shares one
quadtree with the geometry, so tile selection is identical for both. `Basemaps.CanadaBaseMapLabels()`
returns it, and `CanadaBaseMapLabels(french: true)` returns the French service.

Two limits found by probing, not by reading: tiles stop at **level 15** (about 4.8 m per pixel),
and coverage is Canada only, answering a clean **404** elsewhere. The 404 is the good kind of
failure — the loader treats it as permanent and falls back to a coarser tile.

### Which tile sources actually work

The renderer assumes the common web-map arrangement: contiguous integer zoom levels where each
level has twice the linear resolution of the one above it, in EPSG:3857. That covers OSM, most
XYZ/TMS services, `GlobalSphericalMercator` WMTS layers and MBTiles built on that grid.

It is **not** a general WMTS client: a schema with non-power-of-two level ratios, non-contiguous
levels, or a different CRS will mis-select tiles, because `TileKey.Parent`, the child indices and
the camera all assume that grid. **Verified against OpenStreetMap, Esri World Topo, Esri World
Imagery and Esri World Transportation**; treat anything else as untested.

## Basemaps and overlays

`TileRidge.Tiles.Basemaps` has keyless sources, all 256-pixel EPSG:3857 quadtrees in OSM row order:

```csharp
engine.SetTileSource(Basemaps.Sentinel2Cloudless(userAgent));          // free aerial, CC BY 4.0
engine.SetOverlaySource(Basemaps.EsriWorldTransportation(userAgent));  // roads + labels, transparent
engine.OverlayOpacity = 0.8f;                                          // fade without unloading
engine.ClearOverlaySource();                                           // remove
```

Bing and HERE imagery are deliberately absent: both need an API key.

**The overlay is composited in the same draw pass**, as a second sampler, rather than drawn as a
second pass over the same geometry. A second pass would apply the distance fade twice, redraw the
skirts, and depend on depth-equal behaviour that Avalonia's 16-bit depth buffer makes risky.

Three things about overlays are worth knowing before you point one at another service:

- **It must share the basemap's quadtree.** Tile selection runs once, against the basemap's
  schema, and the overlay is looked up by the same keys.
- **It may stop shallower.** Esri's roads end at level 19 and return *fully transparent* tiles past
  it rather than finer ones, so the overlay's deepest tile is stretched over deeper imagery
  instead of the roads simply vanishing.
- **It is decoded premultiplied.** Esri's road tiles store RGB(0,0,0) under every clear pixel, so
  with straight alpha a (200,200,190) road pixel interpolates to (100,100,95) at its antialiased
  edge — a dark fringe along every road, made worse by mipmapping.
- **Its labels are raster, so they tilt with the ground.** Street names are baked into the tiles
  and are draped on the terrain like everything else: they lean away towards the horizon and
  stretch over slopes. Upright, screen-facing labels would need vector text, which this renderer
  does not draw.
- **It does not turn itself off for a labelled basemap.** Roads stay on over OpenStreetMap and
  Esri Topographic, which already have their own roads and labels, so names appear twice. The
  overlay is aimed at aerial imagery; turn it off (`O` in the samples) for the others.

### Aerial coverage is uneven, and the gaps are not 404s

Esri's World Imagery answers **every** out-of-coverage request with HTTP 200 and a byte-identical
grey "Map data not yet available" JPEG. Nothing downstream can tell that from imagery, so it would
be cached and drawn over the perfectly good coarser tile that should show instead.

`PlaceholderTileFilter` rejects it by SHA-256, which turns it into a permanent failure, and the
renderer then falls back to the nearest ancestor that does have imagery. Measured depth where
imagery runs out: **London 19, Manhattan 20, Amsterdam 21**, open ocean 13. Asking past that costs
one rejected request per tile, remembered thereafter.

If a server changes its placeholder the hash stops matching and the tile is merely drawn as
before, so a stale entry costs nothing.

## On the web

The same engine runs in a browser. Nothing is ported to JavaScript: `TileRidge.Core` is compiled to
WebAssembly and draws through WebGL2, which is GLES 3.0, so the shaders are the ones the desktop
already uses under ANGLE.

```bash
dotnet publish samples/TileRidge.Sample.Web -c Release          # the embeddable control
dotnet publish samples/TileRidge.Sample.Avalonia.Web -c Release # Avalonia, in the browser
```

Serve the resulting `bin/Release/net10.0-browser/publish/wwwroot` from any static web server that
sends `application/wasm` for `.wasm`. Requires the `wasm-tools` workload.

### Embedding it

The integration surface is one canvas:

```html
<canvas id="tileridge" style="width:100%; height:100%"></canvas>
<script type="module" src="main.js"></script>
```

Copy the published `wwwroot` into your site — a Razor Page, an MVC view or a plain HTML file — and
the map attaches itself. `_content/TileRidge.Web/` carries the two JavaScript modules; module paths
resolve relative to the application base, so mounting the app under `/maps/` works unchanged.
There is no server-side .NET requirement: the output is static files.

```csharp
var view = await TileRidgeView.CreateAsync("tileridge");   // null when the browser has no WebGL2
view.UseDefaultSources();
view.GoTo(centerX: -13554253, centerY: 5912730, resolution: 24, pitch: 55);
```

### What is different in a browser

- **The draw list crosses into JavaScript once per frame, not once per GL call.** A crossing costs
  about 4.6 microseconds — 47x a WebGL call made from JavaScript — and the renderer issues roughly
  thirteen calls per tile. Mirroring GL would have spent ~13 ms a frame on interop alone at 220
  tiles. `IGlDevice` is therefore shaped around the renderer, not around OpenGL: bounded work
  (texture uploads, buffer writes) stays one-for-one, and the per-tile loop is a single call.
- **Smaller budgets.** 100 tiles rather than 220, and a texture cache comfortably larger than the
  selection — if the cache is smaller than a frame's working set the map re-uploads forever.
- **Decoding costs about 8 ms a tile** through Skia on the one browser thread, against roughly 1 ms
  on the desktop, so fewer tiles are uploaded per frame to keep the page responsive while they
  stream in.
- **Frame time is about 2 ms standing still and 9 ms while panning**, for 150 tiles on the Mono
  interpreter. Drawing is 0.3 ms of that — WebGL and the interop boundary were never the cost.
  Publishing with `-p:RunAOTCompilation=true` takes panning to 7.3 ms, for three times the
  download (2.8 MB to 8.5 MB brotli) and about two and a half extra minutes of build. The default
  stays interpreted. See [docs/web-spikes.md](docs/web-spikes.md).
- **It idles.** The page draws only when something asks it to, exactly as the desktop hosts do.

### The Avalonia WebAssembly sample

`Avalonia.Browser` does **not** give a custom control a GL context — `OnOpenGlInit` never fires,
verified with a laid-out, visible control and WebGL2 confirmed active on Avalonia's own canvas
(docs/web-spikes.md). So the map keeps its own `<canvas>` and Avalonia renders its UI beside it,
in the same page and the same WebAssembly module. Avalonia controls drive the map through the
same `TileRidgeView` API.

One consequence worth knowing: because they are two separate canvases, Avalonia controls cannot
overlap the map. Panels sit beside it, not floating on top of it.

## Quick start

```csharp
// Avalonia
var map = new TileRidge.Avalonia.TileRidgeControl();
map.SetTileSource(MapsuiInterop.OpenStreetMapSource("MyApp/1.0 (+https://example.com)"));
map.Camera.CenterX = 544000;      // EPSG:3857 metres
map.Camera.CenterY = 6868000;
map.Camera.Resolution = 19.1;     // metres per pixel
map.SetPerspective(MapPerspective.Tilted45);
```

```csharp
// WPF — same engine, same behaviour
var map = new TileRidge.Wpf.TileRidgeControl();
map.SetTileSource(MapsuiInterop.OpenStreetMapSource("MyApp/1.0 (+https://example.com)"));
map.SetPerspective(MapPerspective.Tilted45);
```

Reuse an existing Mapsui map, or any BruTile source:

```csharp
var source = existingMapsuiMap.FindTileSource();         // first TileLayer in the map
var source = KnownTileSources.Create(KnownTileSource.EsriWorldTopo).ToByteSource();
foreach (var l in existingMapsuiMap.UnsupportedLayers()) // vector layers this renderer skips
    Console.WriteLine($"not drawn: {l.Name}");
```

## Perspectives

`MapPerspective` presets: `TopDown2D` (orthographic), `TopDownPerspective`, `Tilted30`,
`Tilted45`, `Tilted60`. Transitions are eased by default (`CameraAnimator`), with zoom
interpolated geometrically and bearing turning the short way round.

Pitch is continuous — `engine.SetPitch(37.5)` — and clamped to `Camera.MaxPitch` (default 60).
The clamp is deliberate: past roughly 60 degrees the visible ground runs towards the horizon and
the tile count diverges.

## Architecture

```
TileRidge.Core                     no UI dependency; fully testable
├── Camera/MapCamera           centre, resolution, bearing + pitch; view/projection matrices
├── Camera/CameraGeometry      screen↔ground rays, ground footprint, per-point resolution
├── Camera/CameraAnimator      eased transitions between perspectives
├── Tiles/TilePyramid          quadtree descent → per-tile level of detail, budgeted
├── Tiles/TileLoader           async fetch + Skia decode off-thread, cancellation, dedupe
├── Rendering/TileRenderer     one shared unit quad, per-tile uniforms, coarse→fine
├── Rendering/TileTextureStore GL textures with LRU eviction (GL thread only)
├── Gl/GlProcLoader            one Silk.NET GL for both hosts (Avalonia proc table, or WGL)
└── Interop/MapsuiInterop      Viewport ↔ camera, Mapsui/BruTile sources

TileRidge.Avalonia   OpenGlControlBase shell   │  TileRidge.Wpf   GLWpfControl shell
```

Both controls are thin: all behaviour lives in `TileRidgeEngine`, so the two hosts render identically.

### Per-tile level of detail

This is what makes tilt viable. A 45-degree view sees a trapezoid far larger than the 2D extent;
requesting it at one uniform resolution needs hundreds of tiles. (Mapsui's own `TileLayer` caps
this and returns *zero* fetch jobs past its limit, so the naive approach silently renders nothing.)

`TilePyramid` instead descends the quadtree and stops where a tile is already detailed enough for
the screen area it covers. Measured on a 1280×720 view over Amsterdam:

| pitch | tiles | levels used |
|---|---|---|
| 0°  | 66  | 14 |
| 30° | 54  | 13–14 |
| 45° | 64  | 13–14 |
| 60° | 107 | 12–15 |

Selection is budgeted (`TileSelectionOptions.MaxTiles`, default 220) and breadth-first, so running
out of budget leaves a complete coarser layer rather than a half-finished fine one with holes.
Missing tiles fall back to a resident coarser ancestor, so the map degrades to blur, never to gaps.

## Verified contexts

Run on all four heads after the performance work: Avalonia and WPF on the desktop, and both web
pages in Chrome, where a settled view over Manhattan with 78,528 streamed buildings and terrain on
draws no frame at all for six seconds together and asks for nothing further.


The same renderer and shaders were run on both back ends:

| Host | Context reported |
|---|---|
| WPF (GLWpfControl) | `GL 3.3 — NVIDIA GeForce RTX 2070` (desktop GL via WGL), **24-bit depth** |
| Avalonia (Windows) | `GLES 3.0 — ANGLE / Direct3D11`, **16-bit depth** |

The depth buffer differs by host: WPF hands over 24 bits, Avalonia/ANGLE only 16. The engine probes
`GL_FRAMEBUFFER_ATTACHMENT_DEPTH_SIZE` on its first frame and raises the near plane when depth is
shallow, because terrain needs a usable depth range rather than all the precision spent in the
first few metres.

On both hosts the following were exercised live, not merely compiled: tilting to 45° and 65°,
holding tilt against its clamp, swapping the tile source at runtime, and detaching and
re-attaching the control.

The 3D city was opened and looked at on **all four heads** — WPF on desktop GL, Avalonia on
ANGLE, the standalone page and Avalonia on WebAssembly, both of those on WebGL2 in Chrome. The
instanced draw path is the same code in every case; only the backend implementation differs.

`GlCapabilities` queries the driver at runtime and selects the matching GLSL header
(`#version 330 core` or `#version 300 es`), rather than assuming either.

## 3D terrain

![terrain](docs/terrain.png)

```csharp
map.Engine.SetTerrainSource(TerrainSource.AwsTerrarium("MyApp/1.0 (+https://example.com)"));
map.Engine.TerrainOptions.Exaggeration = 1.5;   // 1.0 is true to life
```

Elevation comes from [AWS Terrain Tiles](https://registry.opendata.aws/terrain-tiles/) (the Mapzen
*Terrarium* encoding): public, keyless, levels 0–15. Any XYZ source using the same encoding works.

**How it fits together**

- Heights are decoded **on the CPU**, never sampled as a colour texture. Terrarium packs elevation
  across RGB as `(R*256 + G + B/256) - 32768`, so mipmapping or filtering it as an image turns a
  256 m carry in the red channel into a ±128 m spike. The CPU copy is needed anyway, for the camera.
- Each tile takes heights from the elevation tile **three levels coarser**, sampled over a
  sub-rectangle. That yields exactly 32 posts across a 32-quad mesh, lets one elevation tile serve
  64 imagery tiles, and makes imagery past level 15 need no special case.
- Every tile draws **its own extent**, even when borrowing a coarser tile's texture or heights.
  Nothing overlaps, so depth testing is enough; an ancestor drawn across its own children would
  z-fight once the geometry is displaced.
- Tiles carry **skirts** — a ring of vertices dropped below each edge. Neighbours are drawn at
  different detail levels by design, so without skirts the mismatch shows as cracks to the sky.
- Heights are scaled by **1/cos(latitude)**. Web Mercator stretches horizontal distance, so raw
  metres would show relief at about 68% of true steepness at Rainier, and worse nearer the poles.
- The camera's reference plane **rides the terrain** under the centre of the view. Left at zero,
  the eye ends up inside the mountain: at 2 m/px and 45° it sits ~1.2 km up, and Rainier is 4.4 km.
- Imagery is never held back for elevation. Tiles draw flat and are rebuilt when heights arrive.

**Options** (`Engine.TerrainOptions`): `Enabled`, `Exaggeration`, `ClampBelowSeaLevelTo`,
`MaxLevel`, `LevelOffset`, `GridResolution`, `SkirtFactor`, `MinSkirtMetres`.

### Relief shading

```csharp
engine.HillshadeStrength = 0.7;      // 0..1
engine.SetLight(315, 45);            // azimuth clockwise from north, altitude above horizon
```

Both are **draw-time uniforms**: moving them re-lights the view without refetching a tile or
rebuilding a mesh. The default is 0, because the engine cannot tell what a tile source is and the
right answer depends on it:

- **Flat-coloured basemaps gain the most.** OpenStreetMap and topographic tiles carry no lighting
  of their own, so shading is the only thing that makes the ground read as three-dimensional from
  directly above.
- **Aerial photography is already lit.** The sun was shining when the photograph was taken, so
  shading it again double-darkens every slope. The samples set strength per basemap for this
  reason: 0 for aerial, 0.7 for OpenStreetMap, 0.6 for topographic.
- **315° (north-west) is the cartographic convention.** Lit from the south-east, most people read
  the relief inverted — valleys look like ridges.

#### How it works, and why it survives the exaggeration slider

Each vertex stores the ground's **slope** alongside its height — `(height, dh/du, dh/dv)`, with u
east and v north across the tile — rather than a finished normal. The shader scales height and
slope by the same vertical factor, so exaggeration changes the lighting as well as the shape, and
the slider still rebuilds nothing. Shading is applied to the basemap *before* the overlay is
composited, so road labels stay legible on dark slopes.

Slope is differenced one elevation pixel either side of each vertex, in elevation-tile space
rather than between mesh vertices. Past imagery level 18 the vertices are closer together than
the elevation pixels, and differencing between them would shade the interpolation facets instead
of the ground.

At an elevation tile's own edge both the height and that difference reach past the tile, and
clamping there is what used to draw a thin line down every elevation tile boundary. Each side read
its own outermost pixel centre, a whole pixel apart — about 38 m of ground at level 12 — so the
two surfaces met at different heights, roughly 11 m apart on a steep slope, and the skirt covering
that step became visible once the ground was lit.

`HeightNeighbours` supplies the adjacent elevation tiles where they are already resident, and
sampling interpolates across the join instead of clamping at it, so both sides compute the same
height *and* the same slope. Measured on Rainier's flank: the brightness step at the boundary fell
from **1.65x** the surrounding columns to **1.12x**, against **1.07x** at an ordinary tile edge.
Removing the neighbours takes it to **8.57x**, which is what the harness check guards.

A mesh is rebuilt when a neighbour that was missing arrives — only ever when the set *grows*, so a
tile at the edge of the loaded area whose neighbour never comes does not rebuild forever. Only the
sides a tile's sub-rectangle actually touches are requested, so the 36 interior tiles of every 64
need no neighbour and are never rebuilt for one.

#### Shading only darkens

The lighting factor is clamped to `[0.30, 1.0]`. Letting it brighten burns out light basemaps:
unclamped it reaches `1/sin(altitude)`, about 1.41 at 45 degrees, and Rainier's snow on
OpenStreetMap already sits near 240, so even a 1.18 ceiling pushed **a quarter of the frame to
pure white**. Relief still reads, because the slopes facing away darken — this is how a
cartographic hillshade works. The floor is ambient light, keeping those slopes off black. Level
ground has a ratio of exactly 1 and passes through untouched at any strength.

## The 3D city

Press **Amsterdam 3D** in any sample. You get extruded building footprints with traffic and
pedestrians moving along the real street centrelines, on all four heads — WPF, Avalonia, the
standalone web page and Avalonia on WebAssembly.

![Amsterdam in 3D](docs/city.png)

That shot is on Esri's aerial, which is sharper than the Sentinel-2 default — pick it from the
**Basemap** list to reach
it. On the free imagery expect a softer picture at street level: Sentinel-2 is a 10 m mosaic and
the city view runs at about 0.25 m per pixel.

### Why Amsterdam, and why that zoom

The place and the zoom are not a matter of taste; they are the only combination that shows both
things at once, and the arithmetic says so.

A car is 4.4 m long. `Camera.Resolution` is **map units** per pixel, and Mercator stretches those
by 1.64 at this latitude, so a car is `4.4 x 1.64 / resolution` pixels across:

| `Camera.Resolution` | metres/pixel | frame width | a car is |
|---|---|---|---|
| 0.25 | 0.15 | 137 m | 29 px |
| 0.8 | 0.49 | 440 m | 9 px |
| 2.0 | 1.22 | 1100 m | 4 px |
| 24 (the default view) | 14.6 | 13 km | **0.3 px** |

So vehicles need roughly 1 m/pixel or closer. But the camera also has to clear the rooftops: at
`resolution` 0.25 and 55° of pitch the eye sits about **63 m** above the ground. The tallest
building in a Times Square extract is **81 m**, so a Manhattan street-level view puts the camera
*inside* a block. Amsterdam's buildings run to a median of 15.5 m and a 99th percentile of 29.5 m,
which the eye clears at every zoom worth using.

`Amsterdam 3D` therefore opens at `resolution` **0.8** — 440 m across, cars 9 px, eye ~200 m up.

### Where the data comes from

`tools/TileRidge.BakeCity` queries [Overpass](https://overpass-api.de/) once and writes a compact
file. It is a **build-time** tool: Overpass takes 35–60 seconds for a few blocks, which is fine
once and unusable at run time, so nothing fetches it while the map is running.

```
dotnet run --project tools/TileRidge.BakeCity -- Amsterdam 52.3655 4.8920 52.3710 4.9010 \
    samples/Shared/cities/amsterdam.json
```

The shipped district is 825 buildings and 122 streets in 266 KB. Heights come from the `height`
tag where present (86% of them here), then `building:levels` x 3.2 m, then an 8 m default.

### Objects have to stand on the ground, and the ground is noisy

Over this district the elevation data spans **4.3 m to 13.8 m**, about 9.5 m — and a car is 1.5 m
tall. Placing the whole district at one height, sampled at its centre, buried **every single
vehicle** at the district view. The instance count still read a cheerful 481.

That spread is not relief. Amsterdam is flat and close to sea level; probing the dataset shows
open water at 3.6–8.7 m and a dense block reading *lower* than an open square:

| | elevation |
|---|---|
| IJ, wide open water | 3.7 m |
| Oosterdok, open water | 3.6 m |
| Amstel, mid-channel | 8.7 m |
| Dam square, open paving | 13.7 m |
| dense block, Nieuwmarkt | 6.5 m |

Water cannot have a building on it, so this is dataset error, not buildings and not terrain —
several metres of it, over a city that is genuinely flat. The renderer still has to follow it,
because the ground it *draws* has those bumps in it, and anything that does not follow them is
underground. So each vertex of the building mesh carries its own ground elevation, and each
vehicle samples the street it is on.

The practical consequence: **over flat cities the ground under the district is bumpier than
reality**, and vehicles rise and fall by a metre or two as they drive. Switch the 3D ground off
and everything sits on a flat plane, which for Amsterdam is closer to the truth.

### Using it yourself

```csharp
engine.Scene = CityScene.TryLoad("cities/amsterdam.json");   // null if the file is not there
engine.ShowMovers = false;                                   // buildings only
engine.MinModelPixels = 1.5;                                 // below this, models stop drawing
```

In the browser, `TileRidgeView.LoadCityAsync("cities/amsterdam.json")` fetches it instead.

### What to know before relying on it

- **Only the baked districts have buildings.** There is no streaming of footprints; bake another
  bounding box to add one. A large bbox makes Overpass time out — a few blocks at a time.
- **`way[building]` misses multipolygon relations**, so a handful of buildings with courtyards or
  inner holes are absent, and any that are present are drawn without their holes.
- **Every street vertex and every building has its own ground height**, sampled from the same
  elevation the terrain mesh is built from. That is not a refinement — see below.
- **Traffic is decorative, not a simulation.** Vehicles follow street centrelines offset to one
  side at a constant speed. They pass through each other, and ignore junctions and traffic lights.
  On reaching the end of a street a vehicle does not turn — it **disappears and reappears** at the
  start of another one, chosen at random.
- **The traffic re-uploads every instance every frame**, which is one interop crossing per mesh in
  the browser. Hundreds are fine; tens of thousands would need a different approach.
- **Extrusions over aerial photography double up**: the photo already shows the buildings, leaning
  away from the camera. Pick the OpenStreetMap basemap, where the footprints and the
  extrusions are the same data and agree exactly.

## Buildings anywhere

`CityScene` draws a district somebody baked into a file. `BuildingTileLayer` draws buildings
wherever the source has them, by fetching vector tiles:

```csharp
var source = await BuildingSources.OpenFreeMapAsync();
if (source is not null) engine.SetBuildingSource(source);
```

Measured live: **102,441 buildings over Manhattan in 35 tiles at 3.0 ms a frame in Chrome**, and
35,376 in 12 tiles on the desktop at a closer zoom. Nothing is baked at either.

### Where the footprints come from

Two keyless sources were measured at Manhattan, Toronto and Amsterdam before either was chosen —
not recalled, fetched and decoded:

| | latency | tile size | buildings in a Manhattan z14 tile | heights |
|---|---|---|---|---|
| **OpenFreeMap** (used) | 0.12–0.16 s | 0.58–0.92 MB | 1,537 features | `render_height` on **100%** |
| VersaTiles | 0.94–1.09 s | 0.43–0.68 MB | 4,777 features | `height` on 95% |

Both answer `Access-Control-Allow-Origin: *`, so the browser build needs no proxy, and both are a
Web Mercator quadtree, so the existing loader, retry logic and disk cache apply unchanged.

OpenFreeMap wins on latency by about 7× and carries `render_height` on every footprint — the
OpenMapTiles schema resolves building levels into metres for you, which is why there are no gaps.
Heights are real: the tallest at Manhattan reads 444 m, at Toronto 298 m, which is First Canadian
Place almost exactly.

**Its URL cannot be written down.** The tile path carries the stamp of the planet build it came
from — `/planet/20261214_190122_pt/{z}/{x}/{y}.pbf` — and changes when they republish. The
unstamped path answers **HTTP 200 with an empty body**, which is the worst kind of wrong answer:
it looks exactly like a tile with no buildings in it. `OpenFreeMapAsync` reads the current path
from the TileJSON document, so a failure happens once, at setup, where it can be reported.

### The decoder is written out rather than taken from a package

`VectorTileReader` is about 350 lines and reads only what is needed: building polygons and two
numeric tags. Every .NET vector tile library brings a geometry stack with it, and the browser
build pays for that in download size and in startup time on the interpreter. Decoding is also the
one part of this path that runs per tile on the browser's single thread.

It is tested against an **unmodified OpenFreeMap tile over Whitehorse, Yukon** (52 KB, in
`tests/.../assets`), whose expected numbers were established with an independent decoder written
in Python rather than by running this one and writing down what it said: 18 features in the
building layer, 4 of them tagged `hide_3d`, the rest expanding to **622 outer rings** — most from
a single feature holding 546 merged polygons, which is what a tile generator does to a street of
small buildings.

### Two things the format does that are easy to get wrong

**Holes are dropped, not extruded.** A polygon's inner rings are courtyards.
`AddExtrudedPolygon` measures a ring's winding and flips it, so a hole handed through would be
built as a solid block filling the courtyard. Dropping it leaves the courtyard filled in — wrong
and invisible — rather than putting a block where the gap should be.

**Each footprint is claimed by exactly one tile.** Tiles carry a buffer of their neighbours'
geometry, so a building near an edge appears in both; two coincident sets of walls fight in the
depth buffer and flicker. Ownership goes by the ring's centroid.

Measured on a 2×2 block of real Manhattan tiles: **20,462 rings seen, 18,729 claimed, 0 claimed
twice.** No ring is wider than a tile, so the double-claim case does not arise at z14.

The cost is small and worth stating: around the shared seams, **68 of roughly 1,970 claimed rings
have no claimed twin within their own diameter** — buildings whose centre sits almost exactly on
a tile boundary and whose clipped copies both fall outside. That is roughly 3% in the seam band
and well under 1% of a view. The median unclaimed ring is 2 tile units from its claimed twin, so
almost every one of them *is* drawn, by the neighbour.

### What this does not give you

- **One fixed level, overzoomed.** Buildings are fetched at z14 because that is as deep as the
  free sources publish. Zooming closer stretches the same footprints; it does not refine them.
- **Buildings only.** No streets, no routes, so the traffic and pedestrians still come from the
  baked district and appear nowhere else.
- **A tile at a time.** One `DrawScene` call per resident tile, because the scene uniforms carry a
  single anchor and each tile's mesh is relative to its own corner.
- **Over a baked district the baked buildings step aside.** They are the same OpenStreetMap
  buildings from the same data; drawing both would put two sets of coincident walls in the depth
  buffer. The streets, traffic and people are unaffected.

## Markers

Pins that stand on the terrain, keep their size on screen, and answer clicks:

```csharp
engine.Markers.Add(new MapMarker(x, y, id: "depot-7"));
engine.MarkerClicked += marker => Console.WriteLine(marker.Id);
```

From a web page, with no .NET on the page at all:

```js
tileridge.AddMarkerLonLat('empire-state', -73.9857, 40.7484, '#28a745');
// and the page is told what was clicked, by id
```

Verified live in Chrome: three pins added from page JavaScript, a real click returning
`Clicked: times-square at 15 m`, and the same in the Avalonia WebAssembly head
(`Clicked: pin 2 at 3 m`).

### No billboard shader, on purpose

A pin is a **surface of revolution**, so it looks the same from every bearing and goes through
the same instanced pipeline as the cars and the buildings — on all four hosts, with no new GL
plumbing. It is a real solid, so the depth buffer hides one behind a ridge, and the hit test
rejects a pin it can no longer see.

### Two bugs worth recording

**The hit test aimed about 200 pixels below the pin.** Drawing multiplied a pin's elevation by
the Mercator stretch at its latitude; hit-testing did not. At Rainier that is a factor of 1.46 on
a 4,384 m summit. No check that asked the hit test where to click could ever have caught it,
because it agreed with itself. The harness now finds each pin's **actual pixels** in the frame and
compares: worst offset **1.5 px**, worst width error **0.4 px** against the 15.6 px it asks for.
Both heights now come from one function, `MarkerLayer.GroundUnits`.

**Pins were sized from `GroundResolutionAt`, which swings with bearing.** It takes the larger of
two ground-axis displacements, so a pin sized from it grows and shrinks by about √2 as the camera
turns. The scale is now derived analytically from the depth along the view axis, which is exact at
any bearing, pitch and projection. Tests pin the drawn width at bearings 0, 45, 135, 215 and 250,
at resolutions from 0.25 to 20,000 m/px, and far off centre.

## Mapsui vector layers: measured, not built

This is the biggest remaining gap, and the question it turns on has been answered: **Mapsui's own
Skia renderer runs here, including in the browser.**

| | result |
|---|---|
| Desktop, SkiaSharp 4.151.2 | polygons, labels and symbols render to a bitmap |
| `net10.0-browser`, published and run in Chrome | `POLYGON RENDER OK` 61.7 ms, `LABEL RENDER OK` 32.4 ms |

That matters because `Mapsui.Rendering.Skia` 5.3.0 declares a dependency on **SkiaSharp 3.119.4**
while this project is pinned to **4.151.2** (forced by `Avalonia.Browser`, and a WebAssembly app
can link only one native Skia). NuGet unifies the reference upward; whether the API it was built
against survived the major version bump is not something the compiler can tell you. It does.

What remains is the integration, and it is not small:

- Those figures are **per 256 px tile**, on the interpreter. A view of 150 tiles cannot each cost
  30 ms; this needs a cache and a much smaller set of tiles than the basemap uses.
- The tile shader has **two raster slots** and both are taken — basemap and overlay. A third
  would need another sampler or a second pass.
- Labels and symbols would **drape flat onto the ground**, tilting and stretching with it, as the
  road overlay already does.
- Rendering needs a gutter, or symbols and labels are cut at tile seams.

The spike projects are not in the repository; the findings are here and in `docs/web-spikes.md`.

## Picking follows the terrain

Screen-to-ground used to intersect a horizontal plane through the view centre's elevation. On
steep ground that is the wrong surface: measured at Rainier, a click landed **2,614 map units**
from the pixel it was aimed at. `TerrainPicker` marches the ray against the heightfield instead,
and the same pick drives panning and zoom-at-cursor.

Measured through the engine on the real DEM: the terrain pick recovers a point on the flank from
its own pixel **to 0.0 units**, in **1.9 ms**; dragging puts the grabbed ground under the cursor
to **0.01 px**, and zooming keeps it there to **0.01 px**. With terrain off, picking is bit-for-bit
the plane it always was.

Three things in it are deliberate, and each was a bug first:

- **An upward ray is still marched.** Plane picking returns null the moment a ray points above
  horizontal, which is right for a plane and wrong for terrain — ground rising ahead can meet a
  ray that leaves the eye climbing. This only arises above about 62° of tilt, because at the
  default 60° cap with a 45° field of view no pixel on the screen has an upward ray at all.
- **The step is sized to the elevation raster and then grows.** A step coarser than the height
  samples tunnels through ridges. A *fixed* step cannot cross a shallow view: at 8 m/px on a
  1400 DIP window the ground stays visible to 118,000 units at 65° while 600 steps of 76 reach
  45,862, and past that the march found nothing and **silently fell back to the plane**. The step
  grows by 1% a time, which covers about 40,000 times the base distance within the same ceiling.
- **The distance cap is measured from the camera centre, not along the ray.** The ray starts at
  the near plane, which on a tilted view is well behind the centre — 12,181 units at 65° on that
  window. Treating the cap as a ray length stopped the march short by exactly that much.

Both of the last two are pinned by `A_far_target_on_a_tall_view_is_still_found_on_the_terrain`,
which fails if either is reverted.

**One pick per gesture.** `Drag` and `ZoomAt` take a single terrain hit and then work on the
horizontal plane through it. Picking both ends of a drag independently makes the view jump,
because the two hits can be on ground at different elevations and the difference becomes a
spurious pan.

### What picking still does not do

- **It does not pick buildings.** A click returns the ground under the pixel, not the roof of the
  tower drawn there. Markers are hit-tested separately, in screen space.
- **It is a march, not an exact intersection.** Tolerance is one bisection below the step, and far
  from the camera the step is large — but so is the ground that one pixel covers there.

## Why panning used to stutter

Panning across a city froze for stretches at a time, and the debugger showed a stream of cancelled
tasks. Three separate causes, each measured over the same nine-second pan across Manhattan with a
cold cache and terrain, markers and buildings all on.

**A building tile was re-triangulated every frame, forever.** A tile built before its elevation
arrived keeps its footprints and is rebuilt once the ground shows up. Tiles near the horizon sit
inside the visible extent but outside the selected tiles elevation is requested for, so for those
the ground never comes — and the search took the first provisional tile in the dictionary every
time. One tile was rebuilt **604 times out of 702**, each a full extrude of 1,224 footprints, while
every tile behind it waited. A retry now needs the terrain version to have moved since the last
attempt, and a sixteen-point probe to say more of the tile has elevation than last time. The same
bug kept `WorkRemaining` true forever, so no host ever went idle: standing still cost 982 frames.

**Tiles were fetched in the order they were asked for.** Every wanted tile became a task parked on
a `SemaphoreSlim`, and that queue is first-in-first-out, so a tile the camera was looking at waited
behind every tile it had already passed — 578 tasks behind six slots. A wanted tile now joins a
pending set the loader re-orders, and a worker takes the most recently wanted one, coarsest first
on a tie. A fetch already started is never abandoned.

**Dropping a tile threw an exception.** Cancelling a parked fetch threw, at 236 to 392 first-chance
exceptions a second. Harmless in production — they were caught and the tile refetched later — but
every one of them stops all threads under a debugger, which is where people watch their own
application. Dropping a pending tile is now a dictionary remove.

What is left on the render thread is the mesh upload, and counting tiles was the wrong unit for it:
a quiet building tile is a few thousand mesh floats, a dense one is 2.6 million — about 10 MB — and
`CreateMesh` takes 22 to 30 ms on it. Uploads are budgeted by `MaxMeshFloatsPerFrame` instead, and
the rebuild itself runs on a worker so the render thread only pays for the upload.

Each row is the same leg of the same scripted pan, before and after; they are single runs on one
machine against live tile servers, so treat them as the size of the change rather than as figures
to reproduce exactly.

| travelling across Manhattan, cold cache | before | after |
|---|---|---|
| frame, median | 34.6 ms | 6.9 ms |
| frame, p99 | 110 ms | 35 ms |
| worst frame | 224 ms | 45 ms |
| first-chance exceptions | 392/s | 0/s |
| render-thread allocation | 26 MB/frame | 0.7 MB/frame |
| gen2 collections over 5 s | 102 | 5 |
| tiles drawn, of those selected | 57 of 219 | 156 of 218 |

One theory that the measurements killed rather than confirmed: redraw requests reach the UI thread
as dispatcher posts at Avalonia's `Render` priority, which is 4 against `Input`'s -1, and nothing
coalesces them at about 120 a second. That looks like it would starve pointer input. It does not —
240 such posts delay an input item by about 2 ms, because posting is cheap and the handler only
asks for a frame. `InvalidationPriorityTests` keeps that measurement as a guard.

Two things are worth being straight about. The worst frame actually reproduced here was 224 ms, not
the several seconds that prompted this — the debugger is the likeliest explanation for the rest,
since every one of those 392 exceptions a second stops all threads when one is attached, but that
was never measured with a debugger attached and so remains a theory. **If it still stutters for
you, run it once with Ctrl+F5 as well as F5**; the difference between them is the test.

And ordering is not what limits coverage while travelling. Six concurrent fetches is about 45 tiles
a second against a frame that wants 130 new ones, so most of a fast pan is drawn from coarse
ancestors however the queue is sorted: measured, the view centre holds its own texture 0 to 16% of
the time while travelling. The lever is the loader's `maxConcurrentRequests`, and it is pointed at
somebody else's free tile server, so it is deliberately left where it is.

## Keeping what it already fetched

Turning on the spot used to reload the map on every revolution, because of two separate things
that each hid the other:

- **Fetches were cancelled the instant their tile left the view.** A fetch takes tens of frames,
  so while turning, nine in ten were abandoned before they landed — 331 of 356 on one measured
  revolution — and nothing ever reached the cache. A fetch that has started is now never abandoned
  at all, and a tile still waiting for a slot has `TileLoader.CancelGrace` (2 s) to be wanted again
  before it is dropped.
- **The cache was smaller than a turn sweeps.** One frame shows a wedge; a full turn sweeps the
  disc. Measured: **612 distinct tiles against a per-frame budget of about 130.** The caches are
  now sized from the budget — `TextureCacheSweepFactor` (5) times the effective tile count, capped
  by `TextureCacheSize` — instead of a fixed number.

On the desktop a second and third revolution now fetch **nothing at all**. In a browser they do
not, and cannot reasonably: each texture with mipmaps is about 350 KB, so holding a whole
revolution for basemap and overlay together would run past half a gigabyte. Reach for
`MaxGroundDistanceFactor` first if you want to close that gap — the sweep grows with its square.

## Keeping tiles between runs

Everything above is in memory and dies with the process, so every launch used to refetch the whole
view. `WithDiskCache` keeps fetched bytes on disk instead:

```csharp
// OpenStreetMap is edited continuously, so its tiles are given a lifetime.
engine.SetTileSource(MapsuiInterop.OpenStreetMapSource(userAgent)
    .WithDiskCache(expiry: TimeSpan.FromDays(30)));

// Elevation is revised every few years; indefinite is reasonable.
engine.SetTerrainSource(TerrainSource.AwsTerrarium(userAgent).WithDiskCache());
```

Measured on the Avalonia sample, launched twice on the same view: the first run wrote **118
OpenStreetMap tiles and 8 elevation tiles**; the second drew the identical scene and rewrote
**none of them**, because every tile came off the disk.

It is opt-in, per source, and there is no global switch. The decorator goes **outermost**, so a
rejected placeholder arrives here as an empty body and is never stored.

### Not every source may be cached

This is a licensing question, not a technical one, and the samples follow it:

| Source | Cached | Why |
|---|---|---|
| Sentinel-2 cloudless 2016 | yes | CC BY 4.0 |
| OpenStreetMap | yes, 30 days | the [tile usage policy](https://operations.osmfoundation.org/policies/tiles/) asks clients to cache |
| Canada Base Map (NRCan) | yes | Open Government Licence – Canada |
| USGS Imagery / Topo | yes | a work of the US federal government, so public domain |
| AWS Terrain Tiles | yes | open data |
| Esri basemaps | **no** | Esri's terms permit only temporary caching while connected, and bar harvesting basemap tiles outside their own content packages |

Esri's own [terms of use](https://doc.arcgis.com/en/arcgis-online/reference/terms-of-use.htm) are
the authority; check them before changing this, because the library will cache whatever you hand
it. Nothing stops you wrapping an Esri source — it simply is not something this repository does.

### What it guards against

A cache is only worth having if a damaged one costs a refetch rather than a blank tile. Three
behaviours of BruTile's `FileCache` were measured rather than assumed, and all three are handled:

- **Writes are not atomic.** Watching an 8 MB write, the destination file was observable at less
  than its final length, so a process killed mid-write leaves a truncated tile. `DiskTileCache`
  writes to a temporary file in the same folder and moves it into place.
- **A zero-length file comes back as an empty array**, and the loader reads an empty body as "this
  tile does not exist" and stops asking. One truncated file would otherwise blank that tile on
  every launch until it expired. Empty reads are treated as a miss and deleted.
- **The constructor throws when the folder is unusable.** A cache must never stop an application
  starting, so a cache that cannot be opened reports `IsUsable == false` and every operation
  degrades to a miss.

Bytes that do not decode are dropped from the cache too, through `IEvictableTileSource`. Where
they came from decides what happens next: if eviction removed something the cache was the suspect,
so the tile is retried from the server in the same session; if nothing was cached, the server
really did send bytes that will not decode and the tile is given up on as before.

### Things to know

- **One folder per source.** The layout below a cache folder is `level/col/row.ext` with nothing
  naming the source, so two sources sharing a folder would silently serve each other's tiles. The
  folder is named from the source's `Name` plus a hash of it; pass `cacheKey` if two of your
  sources might share a name.
- **There is no size limit.** Caches live under `%LOCALAPPDATA%\TileRidge\tiles` (and the equivalent
  elsewhere); `DiskTileCache.SizeBytes()` measures one and `Clear()` empties it. Panning a city at
  high zoom will happily fill a gigabyte.
- **Tiles do not expire unless you say so**, and the default — indefinite — is wrong for a source
  that changes. BruTile does not surface the response headers, so the server's own `Expires` and
  `Cache-Control` cannot be honoured; pass `expiry` instead. The samples give OpenStreetMap 30 days
  and leave elevation indefinite.
- **It does nothing in a browser.** WebAssembly's filesystem is in memory and gone when the tab
  closes, so `WithDiskCache` returns the source unchanged there rather than duplicating the
  browser's own HTTP cache in the one place memory is tightest.
- **A cache doing nothing looks like one that works.** Both desktop samples show `cache <hits>h
  <misses>m <writes>w` in the status line and print each cache's location at startup.

## Keeping the view covered

Two things stop the map showing background where tiles have not arrived:

- **A coarse stand-in is always requested.** When a tile has neither its own texture nor a resident
  ancestor, `RasterLayer` also asks for its ancestor at `CoarseCoverageLevel` (6). A handful of
  those cover an entire screen, so a jump somewhere new fills in within a fraction of a second
  instead of staying empty until the exact level arrives.
- **Coarse tiles are evicted last.** `TileTextureStore` orders eviction by level first, so the
  stand-ins survive pressure. Losing them is what makes panning flash black.

Do not call `ClearCache()` when moving the camera. It throws the stand-ins away too, and the view
goes empty until the network answers — the samples used to do this on every "Go to" button and it
was the single biggest cause of black tiles.

### Terrain limitations

- **Ocean depth is clamped to 0 by default.** Terrarium carries bathymetry, so without clamping the
  North Sea renders as a seabed ~46 m down. Clamping also flattens genuine land below sea level
  (Death Valley reads −86 m). Set `ClampBelowSeaLevelTo = null` for true depth.
- **Picking is against a plane, not the surface.** Panning and zoom-at-cursor intersect a
  horizontal plane at the centre's elevation, so they slip slightly on steep ground. Ray-marching
  the heightfield would fix it and is not implemented.
- **Elevation stops at level 15.** Deeper imagery reuses level-15 heights, so terrain gets smoother
  as you zoom in past it.
- **The relief allowance is bounded by the eye height.** Tile selection widens its footprint by
  `Camera.ReliefRange` to allow for ground rising above the reference plane, but that plane has to
  stay below the eye: above it the rays that should strike the ground escape instead, the footprint
  becomes enormous, and the measured resolution near those points collapses towards zero, so
  selection demands the finest level everywhere. The allowance is therefore
  `min(3000 m, eye height above ground / 2)`. A fixed 3000 m took a Manhattan view at 2 m/px from
  110 tiles across levels 15-18 to 220 tiles with 179 of them at level 21 — a level Esri does not
  serve there — so every one of those failed and fell back to a blurrier ancestor.
- **Shading is per-vertex, not per-pixel of elevation.** Normals come from the 33x33 mesh grid, so
  relief finer than a mesh quad is not shaded. Sampling a normal texture at fragment rate would
  sharpen it.
- **Shading changes across level-of-detail boundaries.** Each imagery level reads elevation three
  levels coarser, so neighbouring tiles at different levels shade from different elevation
  resolutions. The geometry already differs there — that is what the skirts hide — but shading
  makes it easier to see.
- **OSM row order only.** Elevation tile keys and ancestor-texture UVs are derived from tile
  indices, which assumes `YAxis.OSM`. A TMS-row source (some MBTiles files) would pair imagery
  with the wrong elevation. Terrain is only supported on OSM-row sources.
- **Elevation tiles are capped in memory** (`TerrainProvider.CacheCapacity`, 192 tiles at roughly
  256 KB each). Panning far evicts the oldest rather than growing without bound.

## If the WPF window comes up blank

A WPF window that renders white — the map *and* the control panel, with no exception, a healthy
GL context and layout reporting correct sizes — is a failure of WPF's own hardware compositor,
not of this renderer. It was reproduced here with the map control removed from the window
entirely, leaving only a coloured grid and some buttons, and it still came up white; forcing
`RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly` drew everything correctly.

It appears after heavy GPU use and under memory pressure, and clears on its own or after a
restart. Avalonia is unaffected because it goes through ANGLE/Direct3D 11 rather than WPF's
compositor. If you hit it, check it the same way before suspecting the map: software rendering
drawing a correct window is the tell.

## A trap if you subclass `OpenGlControlBase`

`OpenGlControlBase` derives from plain `Control` and paints through OpenGL rather than a
`DrawingContext`. Avalonia therefore finds **no geometry to hit-test**, and silently routes every
pointer event past the control to whatever is behind it. Keyboard input keeps working and the map
keeps rendering, so it looks like "only the mouse is broken".

`TileRidgeControl` fixes this by implementing `ICustomHitTest`:

```csharp
public class TileRidgeControl : OpenGlControlBase, ICustomHitTest
{
    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);
}
```

`tests/TileRidge.Avalonia.Tests` guards it by driving the control through Avalonia's real input stack
headlessly. Removing the interface fails all eight of those tests.

## Running the samples

```bash
dotnet run --project samples/TileRidge.Sample.Avalonia
dotnet run --project samples/TileRidge.Sample.Wpf
```

Drag to pan · wheel to zoom at the cursor · right-drag to tilt and rotate. Everything else is
in the control panel.

**There are no keyboard shortcuts, by design.** There were — single letters for the terrain,
the basemap, hillshade, spin, draw mode and the rest — and they were listened for on the window
root ahead of the focused control, so once the panel grew a search box they fired on every
letter of a place name. Typing "Toronto" toggled the terrain twice, the labels overlay three
times, and detached the control on the `R`; the `d` in "Amsterdam" switched on draw mode, which
takes the left button
away from panning, so the map went dead to the mouse with nothing on screen to say why. The map
controls themselves no longer handle keys either: a control that swallows letters, digits and
the arrow keys fights its host's text fields and focus traversal.
`tests/TileRidge.Avalonia.Tests/TypingInTheSearchBoxTests.cs` types the whole alphabet into the box,
on both the OpenGL and the Vulkan control, and fails if anything on the map moves.

### The control panel

The controls are grouped, and every group and every control says what it is for when you hover
over it. The groups shut, and the **‹ Hide** button puts the whole panel away; a small
**› Controls** tab brings it back.

That grouping is not cosmetic. The panel had reached sixteen headings in one flat column with
nothing explaining any of them. It is now ten groups that shut, and a headless test fails the
build if any control a person can touch has lost its tooltip — on its first run it found
thirty-three without one. The titles and the tooltip text live in one table,
`samples/Shared/UiText.cs`, shared by the Avalonia and WPF panels: this project has had two
copies of a panel drift apart before, and labels drift more easily than behaviour because
nothing fails when they do.

**Go to** has a search box over the 34,288 baked places as well as the landmark buttons; see
[Searching for a place](#searching-for-a-place).

**Readout** shows the latitude, longitude and elevation under the pointer. The elevation is read
through the same ray-march the picking uses, so it is the ground actually drawn rather than a
plane through the view centre.

**Draw** puts the map into a mode where clicking adds a point to a path instead of panning —
zoom, tilt and turn still work, with the wheel and the right button — and saves
what is on the map as GeoJSON or GPX. Loading reads either, including the parts of those formats
this panel never writes. See [Drawing on the map](#drawing-on-the-map).

Both desktop samples take `--at x,y,resolution[,pitch]` in EPSG:3857, `--basemap <n>` and
`--shade 0..1`, so a launcher can open either one on a chosen view without anybody clicking:

```
dotnet run --project samples/TileRidge.Sample.Wpf -- --at 545076,6866986,0.8,55
```

**Spin** rotates the view at a set number of degrees per second. It is a property on the engine
(`SpinDegreesPerSecond`) rather than a timer in each sample, so it advances from the frame delta
the host already passes in and turns at the same rate whatever the frame rate is.

**Go to** lists the places in `NotablePlaces`, Canadian ones first. Each coordinate was checked
against the elevation dataset rather than taken on trust — Mount Logan reads 5943 m against 5959 m
published, Moraine Lake 1920 m against 1885 m — because a transposed digit puts the camera in the
sea without saying anything about it.

Both samples open on Mount Rainier with the free Sentinel-2 aerial and no labels overlay.

```bash
dotnet run --project samples/TileRidge.Sample.Avalonia -- --at -8237550,4970400,1.2,55   # Manhattan
dotnet run --project samples/TileRidge.Sample.Avalonia -- --basemap 1 --shade 0.8        # OSM, shaded
dotnet run --project samples/TileRidge.Sample.Avalonia -- --basemap 2 --at -8426574,5688124,12,45   # Ottawa, NRCan
```

`--basemap` indexes the list below; `--shade` takes 0..1 and overrides that basemap's own default.

| `--basemap` | Source |
|---|---|
| `0` | `Sentinel-2 aerial · world · free` — **the default** |
| `1` | `OpenStreetMap · world · free` |
| `2` | `Canada NRCan · Canada · free` |
| `3` | `USGS Topo · US, z12 world · free` |
| `4` | `USGS Imagery · US only · free` |
| `5` | `Esri aerial · world · Esri terms` |
| `6` | `Esri topo · world · Esri terms` |

**Pick the basemap from the drop-down list.** It is built from the same table the engine loads
from, so it cannot drift out of step with what is actually drawn, and each entry states its
coverage. On the desktop samples `S` still steps through the list and `--basemap <n>` still opens
on one; both move the selection, so the list always names the source on screen. The web heads have
no `S` shortcut — the list is the control there.

#### A screenful of 404s is coverage, not a fault

Choosing a basemap and then looking somewhere it does not cover *at the depth you are viewing*
produces one `404` per tile.
Nothing in TileRidge logs these — not `TileLoader`, not `BruTileByteSource`, not the samples or the
browser host. What you see is Visual Studio reporting a first-chance `HttpRequestException`, or
Chrome's console and network panel, each of which prints a line per response however gracefully
it is handled.

Measured through tile selection and the loader, one stationary view at a time:

| Basemap | Where | Tiles | `404` total | distinct |
|---|---|---:|---:|---:|
| Canada — NRCan | Mount Rainier | 176 | 120 | 120 |
| Canada — NRCan | Moraine Lake | 176 | **0** | 0 |
| Canada labels | Mount Rainier | 176 | **0** | 0 |
| Canada labels | Moraine Lake | 176 | **0** | 0 |
| USGS Topo | Ottawa, past z12 | 104 | 104 | 104 |
| USGS Imagery | Amsterdam | 184 | 184 | 184 |
| Sentinel-2 | Amsterdam | 184 | **0** | 0 |

**There is one cause, and it is not a border.** None of these services simply stops at a
coastline: the coarse levels cover the world and the depth falls away as you leave the area they
are made for. A source's *declared* level range is respected — `TilePyramid` clamps selection to
the levels the schema advertises, so Canada is never asked past 15 — but a declared range is one
number for the whole world, and real coverage is not. Probed level by level:

| Source | Declared | Mount Rainier | Ottawa | Amsterdam |
|---|---|---|---|---|
| Canada — NRCan | 0–15 | real to **11**, 404 from 12 | full depth | — |
| USGS Topo | 0–16 | full depth | real to **12**, 404 from 13 | — |
| USGS Imagery | 0–16 | full depth | white 200 to **12**, 404 from 13 | real to **9**, 404 from 10 |

Nothing in the schema says any of that, so every tile past the real limit is asked for once. It
is also why USGS Imagery needs the placeholder filter *and* the 404 handling: over Canada it
fails by serving blank white, over Europe by answering 404.

Not every service does this. **NRCan's labels answered 200 at both places measured** — Moraine
Lake and Mount Rainier — which is why the overlay contributed no `404`s at either.

**Within one loader each absent tile is asked for exactly once.** `TileLoader.Request` returns
early for a key already recorded as failed, and a `404` is recorded as permanent;
`An_absent_tile_is_fetched_once_however_often_it_is_asked_for` holds that, and fails if the
early return is removed.

**That knowledge does not outlive the loader.** Changing basemap disposes the old loader and
builds a new one with an empty failure map, and nothing persists an absent tile between them, so
returning to the same view asks again:

```
pass 1 (new loader, same view)   404 total 120
pass 2 (new loader, same view)   404 total 120
pass 3 (new loader, same view)   404 total 120
404s across three visits to the same view: 360
```

This is the one worth knowing about, and it is why the old cycling button was worse than it
looked: reaching the sixth basemap meant passing through every one before it, each building a
loader and each re-asking. Picking from the list goes straight there. Persisting absent tiles
across loaders, or declining to refine beneath a tile already known to be absent, would close the
rest of the gap; neither is implemented.

A bounding box is the obvious fix and it is the wrong one. `TilePyramid` does cull against
`schema.Extent`, and `GlobalSphericalMercator` sets that to the whole world, so today it prunes
nothing — but giving each source its country's box would also throw away the coarse tiles these
services really do serve worldwide, and those are exactly what the renderer falls back to. Prune
Amsterdam out of USGS Imagery and you lose the level-9 tiles it answers there, and the view goes
blank rather than blurry. The shape that fits the measurements is per-tile, not per-source: stop
refining beneath a tile already known to be absent. That is not implemented.

**What a no-coverage view looks like.** Not black: the coarse levels still resolve, so you get an
ancestor tile stretched over the view. NRCan's own cartography covers the world at low zoom in a
very pale style, so the Canadian basemap over Washington State reads as near-white ground with
the hillshade doing most of the work.

**The labels overlay belongs to the basemap.** `O` turns it on, and what it turns on depends on
what is underneath: over the Canadian basemap it is NRCan's own lettering service, which is free
and shares the same quadtree; over anything else it is Esri's, which is why it is off by default
and why the checkbox disables itself for basemaps that already carry their own labels.

### Tests

```bash
dotnet test TileRidge.sln
```

`TileRidge.Core.Tests` covers the camera (including parity with Mapsui at pitch 0), tile selection and
budgets, and the loader's retry behaviour. `TileRidge.Avalonia.Tests` uses `Avalonia.Headless` to drive
real pointer input — pan, wheel zoom, right-drag tilt — with no window on screen.

### Offscreen render checks

`tools/TileRidge.Shoot` renders the map headlessly at each perspective and writes PNGs, so rendering
changes can be reviewed as images rather than inferred from a passing build:

```bash
dotnet run --project tools/TileRidge.Shoot -- shots
```

It fails with a non-zero exit code if a frame comes back mostly empty, and it asserts what a clean
build cannot: that terrain changes the picture, that exaggeration changes it, that exaggeration 0
collapses back to exactly the flat plane, that orthographic 2D is pixel-identical with terrain on
or off, and that the framebuffer has a depth buffer at all.

Relief shading gets its own shots so the existing ones stay at strength 0. The decisive one is
directional: with a north-west light the north-west face of Rainier must be brighter than the
south-east face, and moving the light to the south-east must swap them — flip either slope
component and that reverses. Seams are scored against the *same view unshaded*, because real
terrain and basemaps already contain long straight features, and the score counts only localised
spikes: hillshading legitimately produces strong directional gradients, so a whole-column
brightness step measures the effect rather than any defect.

Terrain shots are taken over **Mount Rainier**, not Amsterdam: Amsterdam is flat, so every shot
there would pass with terrain completely broken.

Overlay and coverage shots are taken over **Manhattan** (dense roads, imagery to level 20) and the
**mid-Atlantic** (no imagery past level 13). The placeholder check is differential — the same view
rendered with the filter and without it — because the deep-ocean tile it should fall back to is
almost exactly the background colour, so only the difference between the two proves the filter
does anything: **97.3% grey without it, 0.0% with it**.

It also drives the engine **on demand** — rendering only when `InvalidateRequested` fires, the way
both hosts actually do — and counts terrain meshes and overlay-covered tiles rather than comparing
images. That distinction matters: a per-frame cap that forgets to request another frame strands
most tiles flat or without roads, and the resulting picture is close enough that an image
comparison passes while the map is visibly wrong on screen.

For the same reason the overlay is measured **with terrain off**, and the loop never re-prods the
engine while measuring. Both are deliberate: a terrain mesh rebuild asks for a frame of its own,
and an outer loop that re-kicks the engine each round repairs the exact stall the check exists to
catch. Each check was verified by reintroducing its bug — an overlay whose loader is not wired
into the redraw path reports `0 with roads of 67 drawn`, and a loader that records failures
silently reports `0 tiles drawn` over the ocean.

## Optional graphics-card features

Four switches, all off or conservative by default, on `engine.Gpu`:

```csharp
engine.Gpu.Multisampling = 4;                   // 0 off, or 2, 4, 8, 16
engine.Gpu.Anisotropy = 16f;                    // 1 to whatever the context allows
engine.Gpu.GpuTiming = true;                    // adds "gpu N.Nms" to the frame stats
engine.Gpu.SizeCachesFromVideoMemory = true;    // NVIDIA desktop driver only
```

They are per-context, not per-machine, so asking is not the same as getting. Read the outcome
rather than the request:

```csharp
foreach (var f in engine.GpuFeatures.Unavailable)
    Console.WriteLine($"{f.Name}: asked {f.Requested}, got {f.Active} — {f.Reason}");
```

A feature the context cannot provide is reported with a reason and never silently ignored. A
sample count that fails is remembered, so a failure turns the feature off once instead of being
retried on every frame.

### What each of the four contexts actually offers

Measured by running the samples, not inferred from the hardware:

| | extensions | anisotropy | multisampling | GPU timer | free VRAM |
|---|---|---|---|---|---|
| WPF — desktop GL 3.3, NVIDIA | 402 | 16x | 32x | yes | yes |
| Avalonia — GLES 3.0, ANGLE/D3D11 | 128 | 16x | 8x | yes | no |
| Both web heads — WebGL2, Chrome | — | 16x | 16x | yes | no |

Asking a 3.3 context for extensions still returns all 402: the extensions are there, the GLSL
level is what 3.3 pins. Avalonia goes through ANGLE onto Direct3D 11 by default, which is why it
offers a different set; `Win32RenderingMode.Wgl` exists and would reach the desktop driver
instead, but that is untested here.

### Multisampling

The renderer draws into its own multisampled framebuffer and resolves into the host's.

Two of the hosts could instead be asked for a multisampled surface directly — `GLWpfControl`
has a `Samples` setting, and a WebGL2 context takes `antialias: true` — but both are fixed when
the surface is created, and Avalonia's `OpenGlControlBase` offers nothing of the kind. Owning
the framebuffer is what makes this a switch you can move at runtime, and what lets one
implementation serve all four heads.

Measured on desktop GL, Rainier tilted to 68°, by counting adjacent pixel pairs that jump more
than 90 in a channel — the staircase an aliased edge leaves:

| | hard edges |
|---|---|
| off | 1030 |
| 4x | 443 |
| 8x | 385 |

The same measurement in Chrome, on a settled view at a 2560 x 1239 canvas (1.25x device pixel
ratio over 2048 x 991 CSS pixels):

| | hard edges |
|---|---|
| off | 4535 |
| 4x | 4103 |
| 8x | 4027 |

Each figure reproduced to the digit on a second pass, which is the proof as much as the ordering
is: a switch that did nothing would give one number three times.

Getting that took three attempts, and the two failures are worth recording because both produced
confident numbers that meant nothing. Reading the drawing buffer while the view was still
spinning gave a within-setting spread as large as the difference between settings. Reading it
while tiles were still arriving gave figures that climbed steadily whatever the setting was —
including the two highest readings of the run, both with multisampling off. The canvas is created
with `preserveDrawingBuffer: false`, so the read has to happen in a frame the renderer actually
drew, on a scene that has stopped changing.

The horizon is also the wrong place to look for it even on the desktop: the renderer fades
distant ground towards the background, so the skyline is soft before multisampling touches it.
The edges it wins back are the near ones.

One side effect worth knowing: Avalonia hands over a 16-bit depth buffer, and the multisampled
framebuffer the renderer builds for itself asks for 24. Turning multisampling on in the Avalonia
sample moves the reported depth from `16b` to `24b`.

### Anisotropy

The one setting that earns its keep on a tilted map specifically: it keeps the ground legible
where it recedes, which plain mipmapping blurs. Previously hard-coded at 8; both desktop contexts
and Chrome allow 16.

A texture keeps the filtering it was created with, so changing this re-applies it to every
tile already resident. Without that the switch looks dead until the cache turns over — the
render checks assert it, and fail with `0/1024 textures at 16x` when the re-application is removed.

### GPU timing

Every other figure the renderer reports is CPU time — the time spent issuing draws, not the time
the card spends doing them. With this on, the stats line carries both.

The query is read back a frame or two later, never waited on. One query at a time rather than a
ring: a ring jams the moment a slot is re-begun while its result is outstanding, which in testing
produced two readings and then none for good.

**Turning this on keeps the renderer drawing.** Collecting a result needs a further frame, and
showing it needs one after that, so every host asks for frames continuously while it is on and
goes idle again when it is turned off. That is the honest reading of "measure each frame", but it
is not free on a laptop. In the browser it also costs about 9.5 ms a frame at a 2560 x 1239
canvas with 4x multisampling, against 0.1–0.6 ms on the desktop.

The query opens in `BeginFrame` and closes in `EndFrame`, which spans all of the renderer's own
CPU work. That looks as though it should contaminate the figure, so it was checked directly:
twenty milliseconds of `Thread.Sleep` inserted inside the query changed the reading not at all
(0.00 ms to 0.00 ms, and 0.15 ms to 0.15 ms), while multiplying the GPU work by forty moved it
(0.00 ms to 0.15 ms). **Idle CPU time does not land in it; GPU work does.**

Typical readings in the WPF sample, spinning so that frames keep coming:

| | GPU ms |
|---|---|
| no antialiasing | 0.1 |
| 4x | 0.3 |
| 8x | 0.4 |
| 16x | 0.4 |

It rises with the sample count, as it should. Read it as indicative rather than exact: returning
to "no antialiasing" afterwards read 0.6 ms, higher than 16x, because a spinning view draws a
different scene every frame. A controlled comparison needs a still view, and a still view only
measures the frames something forces.

**One reading is unexplained.** The offscreen performance harness, panning across Manhattan with
terrain, buildings and traffic on, reports 24–26 ms a frame and does not move when multisampling
is turned up to 8x — confirmed as actually on, not merely requested. The same change is clearly
visible on WPF. The scene there is far heavier, so it may simply be bound by something
multisampling does not touch, but that is a guess and is not offered as the answer.

### Sizing the caches from video memory

Only NVIDIA's desktop driver reports free video memory, so this does nothing under ANGLE or in a
browser — no portable query exists, and browsers withhold it deliberately because it fingerprints
the machine. Where it is available the default cache ceiling is a guess made without knowing the
card; this spends a share of what is actually free instead. With a deliberately low ceiling of
200 tiles and a view wanting more, the cache went from **200 to 1100 tiles**.

### What this card has that is deliberately not used

The RTX 2070 reports 402 extensions. Most of what is unused would optimise drawing, and on a
settled view drawing is not what the frame is spent on: the card reports **0.1 ms** against a CPU
frame of 0.2–1.7 ms, and the CPU-side phase breakdown during a pan is select, mesh build and
scene — `draw` rounds to 0.0 ms. So mesh shaders (`GL_NV_mesh_shader`), variable rate shading
(`GL_NV_shading_rate_image`), bindless textures, multi-draw-indirect and compute shaders all
target a cost that does not show up.

Stated carefully: the one harness that pans gives a GPU figure this work could not explain, so
**the claim rests on the settled and spinning views in a real host**, where the card reads a
fraction of a millisecond. During a pan what can be said is only that the CPU phases account for
the frame time.

Two are worth revisiting if the balance changes:

- **Texture compression** (BC7/DXT are both present). Four to six times more tiles in the same
  memory, which is the web's ceiling rather than this card's — but encoding costs time on the
  thread that is already the bottleneck.
- **`GL_NV_path_rendering`** could draw crisp vector labels in 3D, which is the one thing the
  raster overlay cannot do. NVIDIA-only, and a large piece of work.

**Ray tracing is not reachable from OpenGL at all.** `GL_NV_ray_tracing` is absent from this
context — ray tracing is exposed through Vulkan and Direct3D 12, not GL, so the RT cores cannot
be used without a second backend.

## WPF stopped drawing with tiles still waiting

Found while testing the graphics-card switches, and worth more than them: the WPF sample settled
showing a fraction of its tiles. 127 selected, and after 35 seconds it sat at `up 8 fly 0 tex 16`
— the per-frame upload cap reached, nothing in flight, and the cache far short of the view. Five
readings in a row byte-identical, so the window was idle rather than looping: it had stopped
drawing with tiles still queued, and drained another eight only when something else happened to
cause a frame.

The cause is one line, and it is specific to WPF. The engine does ask for another frame when it
hits the upload cap:

```csharp
if (uploadedBase >= MaxUploadsPerFrame || uploadedOverlay >= MaxUploadsPerFrame)
    InvalidateRequested?.Invoke();
```

but that runs *inside* `RenderFrame`, which WPF calls from `GLWpfControl.Render` — during the
visual's own render pass. `InvalidateVisual()` at that point is dropped: the pass for this frame
has already begun, so marking the visual dirty schedules nothing. The request was raised and
thrown away, every frame. Avalonia posts its redraw request to the dispatcher and so never had
the problem.

The control now notices it is inside the render callback and posts the invalidation instead:

```csharp
if (_rendering)
{
    Dispatcher.BeginInvoke(
        new Action(() => { if (!_disposed) _glControl.InvalidateVisual(); }),
        DispatcherPriority.Background);
    return;
}
```

Measured on the same settled view of Rainier:

| | before | after |
|---|---|---|
| tiles uploaded per frame | 8 (cap, backlog left) | 0 (drained) |
| textures resident | 16 | 128 |
| tiles selected | 127 | 127 |

This may be behind some of the empty tiles previously seen on the desktop, though that was only
ever shown on WPF. It also
mattered for the switches here: with it, a GPU timing result on a still WPF view was never
collected, because collecting one needs a further frame.

## The sun

`engine.Sun` drives the light from the real solar position for the time of day and where on the
earth the view is, instead of the two light sliders. `TimeScale` runs the clock at 1, 4, 16, 64
or anything else.

```csharp
engine.Sun.Enabled = true;
engine.Sun.TimeScale = 64;
engine.Sun.SetTime(DateTimeOffset.UtcNow);
```

Works on every backend: it only moves the light all three already use.

### Checked against the sky, not against itself

A solar position that is quietly wrong looks right until somebody who knows where the sun should
be looks at the screen. So the tests are facts about the real sun, not values this code produced
on an earlier run: it is overhead at the equator at an equinox, rises due east at an equinox, is
due north at midday in Sydney and due south in London, and never rises at 80°N in December. The
noon altitude is checked at six latitudes against 90 minus the angle between latitude and
declination — including 19.7° at Rainier and 6.0° at Mount Logan in December.

### Time comes from the clock on the wall

Simulated time is an anchor plus the wall time since it, times the speed — not an accumulation
of frame deltas. Every host draws on demand, so deltas stop the moment nothing moves, and the
Vulkan control clamps a long one; either would stop the sun exactly when the view was still.

Changing the speed rebases, so going from 1x to 64x carries on from the time showing rather than
recomputing the elapsed period at the new rate and jumping days. And because nothing else would
redraw a still map, the engine wakes itself often enough for the sun to cover a quarter of a
degree — once a minute at 1x, about once a second at 64x.

### Night

The light vector clamps altitude above the horizon, so a set sun would otherwise circle all night
lighting everything. There is one daylight scalar instead, ramped through civil twilight, which:

The finished daytime colour, at full strength, is mixed towards a flat moonlit one by that
scalar. So after dark there is no relief shading and no cast shadow — there is no sun to cast
one — and ground that was pitch black in shadow comes UP to the same dim moonlight as the rest.

Two things could go wrong here and only one check catches each, which is why there are two.
Fading the strength of each effect separately and then tinting overshoots: at shadow strength 0.8
a shadowed pixel reads 0.20 by day, 0.34 at mid-twilight and 0.13 at night. Darkening the
finished colour with a multiply instead keeps the shading at full strength at midnight, so the
ground goes on being lit from a direction that turns all night. The checks are that no pixel ever
leaves the range between its full-day and its night value, and that at midnight moving the sun
changes nothing at all. Each candidate fix passes one and fails the other; the mix passes both.

Markers keep their colour: a pin is a label, not a thing the sun shines on.

Measured at Rainier: midsummer noon puts the sun 66.5° up and the mean frame brightness at 101.9;
local midnight puts it 19.7° below and brightness at 14.5.

### On all four heads

A toggle, a speed (1x to 256x), a jump forward or back, and the simulated time with the daylight
level, in Avalonia, WPF, the Vulkan sample and both web heads. The two desktop Avalonia samples
build the same panel from `samples/Shared/MapSamplePanel.cs`, so a control added for OpenGL
appears on Vulkan without being copied. The standalone web head drives it through `[JSExport]`
methods from plain HTML, which is also the pattern for driving the map from a Razor page.

"Jump to dawn" searches for the actual sunrise where the view is rather than assuming six in the
morning: at Rainier in December the sun does not clear the horizon until a quarter to eight. The
search is checked against published sunrise and sunset times for Rainier and London, and returns
nothing inside the polar circles in winter, where the sample says so instead of moving the clock.

### Checked against OpenGL, not only against itself

`tools/TileRidge.VulkanCheck` renders the same view with both backends and compares them pixel for
pixel. It takes `--overlay`, `--2d`, `--markers` and `--scene`, because a counter saying a thing
was drawn and zero validation messages are not the same as the right picture.

Adding those found one real difference. **Face-on in 2D the two backends disagree on 3.2% of
pixels** — every label and contour edge. OpenGL builds its mip chain with `glGenerateMipmap` and
Vulkan with a chain of linear blits, and the drivers do not round them the same way; face-on,
every tile sits between two mip levels and nothing hides it. Clamping the Vulkan sampler to mip 0
makes the two frames **bit-identical**, which is how the cause was pinned down rather than
guessed at. The mean difference is 0.81 of 255, so it is invisible, but it is real and not fixed.
Tilted views filter that detail away and sit at 0.5%.

### Buildings

![Manhattan with towers casting shadows down the avenues](docs/city-shadows.png)

Terrain geometry is `(u, v, metres)` and everything that places it is linear, so one structure
serves every exaggeration. A building cannot do that: each vertex carries the ground height under
it, and the exaggeration multiplies that but not the building's own height, which is not an
affine function of the vertex. So the ground is folded into the geometry when the structure is
built, and the structure is rebuilt if the exaggeration moves. Everything else — the tile's
offset and the vertical scale — goes into the top-level transform, exactly as terrain does.

Only single-instance draws become occluders. A building tile is one instance; traffic is hundreds
whose positions live only on the GPU and move every frame.

**The cost is 16.5 MB of CPU memory over Manhattan**, four floats a vertex, and it is paid on any
card that can trace whether or not shadows are ever switched on: the meshes arrive long before
the slider is touched, and the drawn buffer interleaves normals so it cannot be read as
positions. Moving the exaggeration rebuilds every one of them; stretching the ground 2.5x and
back moves 5.4% of the frame and returns to 0.00% difference, with no validation error.

The structure is built in `EndFrame` into a setup buffer that is submitted ahead of the drawing,
so a tile collected during the draws is already an occluder for the very frame that drew it.
Switching shadows on over a settled city takes exactly one frame, which matters because every
host here draws only when something asks it to.

Measured in midtown Manhattan at 0.5 m/px: **4.3% of the frame darkens, 31 occluders**, where the
same view with buildings left out of the structure darkens **0.0%** — flat ground casts nothing.

Buildings **cast** but do not **receive**: the scene shader has no acceleration structure bound,
so a tower is not shaded by its neighbour. The street between them is.

### Procedural facades

Windows, mullions, floor bands and grain, computed in the fragment shader from where each pixel
sits on the wall — no texture files, nothing to license, sharp at any zoom. About a quarter of
the panes light up after dark at varying brightness. `engine.Gpu.BuildingFacades`, 0 to 1.

Whether this is worth having at all comes down to aliasing: a three-metre window grid becomes
shimmering moire the moment a building is a few hundred metres away. Every edge is antialiased
against the size of a pixel in metres with `fwidth`, and the whole pattern fades as a pane
approaches one pixel. Checked by nudging the camera a third of a pixel at a distance where a
window is sub-pixel: a flat wall moves 2.20% of the frame, and so does a textured one. With both
guards removed, the textured wall moves 8.20%.

Vulkan only. OpenGL and WebGL report it unavailable rather than quietly ignoring the setting.

### What it does not do

There is no sun disc, no sky colour and no atmospheric scattering — the sun is a light direction
and a daylight level, nothing more. On aerial imagery with relief shading off and shadows off, a
whole day passes without the picture changing except at dawn and dusk. The panel says so.

## Vulkan

`src/TileRidge.Vulkan` is a third implementation of `IGlDevice`, beside the desktop OpenGL one and
the browser's, and `samples/TileRidge.Sample.Avalonia.Vulkan` is an Avalonia map rendered with it.

Built without a window on purpose. The device draws into images it owns, so the same code serves
the offscreen comparison below, an Avalonia control that presents the finished image through the
compositor, and — through `VulkanGlDevice.Readback` — anything that wants the frame as bytes.

### Checked against OpenGL, which is the oracle

`tools/TileRidge.VulkanCheck` renders the same view with both backends and compares them pixel by
pixel, with the validation layer on:

```
dotnet run --project tools/TileRidge.VulkanCheck -c Release
```

It needs the Vulkan SDK's validation layer; without it the tool says so and stops.

| | mean channel difference | pixels differing by more than 8 |
|---|---|---|
| terrain at Rainier | 0.270 of 255 | 0.50% |
| Manhattan, 47,678 buildings and 12 pins | 0.288 | 0.92% |

The differences are confined to building silhouettes and texture detail, where a pixel falls one
side or the other of an edge. The check is not merely a report: remove the Y flip and the mean
goes to **84.8** with 95% of pixels differing, which is what it is there to catch.

Zero Vulkan validation errors or warnings throughout.

### Two conventions that differ from OpenGL

- **Depth** runs 0 to w rather than -w to w. Corrected in this backend's own shaders, not in the
  camera that all three backends share.
- **Y points down.** Corrected with a negative viewport height rather than by negating Y in the
  shader, which would also reverse triangle winding and turn every solid inside out.

### Three extensions earn their keep

- **Dynamic rendering** removes render pass and framebuffer objects entirely.
- **Push descriptors** bind a tile's two textures with no descriptor pool to size, reset or
  overflow — and a frame binds up to 220 pairs.
- **`VK_EXT_memory_budget`** reports free video memory on any vendor, where the GL backend's
  equivalent is NVIDIA-only. It reads 7248 MB here against roughly 4000 from the NVIDIA query;
  the two count different things.

All four graphics-card switches work natively: anisotropy to 16x, timestamp queries reading
0.105 ms a frame, the memory budget above, and multisampling as a resolve attachment taking hard
edges from 2364 to 1076 at 4x.

### The host must run in Vulkan rendering mode

There is no Vulkan equivalent of `OpenGlControlBase`: `Avalonia.Vulkan` is for Avalonia's own
Skia backend. A foreign renderer exports the image it drew and hands the handle to the
compositor, and what the compositor accepts depends on the mode the host picked:

| Avalonia rendering mode | image handle types | synchronisation |
|---|---|---|
| default (ANGLE / Direct3D 11) | `D3D11TextureGlobalSharedHandle`, `D3D11TextureNtHandle` | keyed mutex; **no semaphore types at all** |
| `Win32RenderingMode.Vulkan` | `VulkanOpaqueNtHandle`, `VulkanOpaqueKmtHandle` | semaphores |

So the sample puts Avalonia into `Win32RenderingMode.Vulkan` itself, and the control reports why
it cannot start rather than leaving a blank rectangle. In the default mode a Vulkan image cannot
be handed over as a D3D11 texture; it would have to be a D3D11 texture from the start, imported
into Vulkan, with a keyed mutex — a second graphics API in the mix for no gain.

**`tools/TileRidge.VulkanProbe` is the plumbing on its own**, kept because it is the smallest thing
that can be run when the present path is in doubt: it clears a shared image to a colour that
changes every frame, so a frozen first frame cannot pass for a working one.

### What is not verified

The control's own output is checked by reading the image back — that is the Rainier frame in this
README. What has **not** been confirmed here is that the composited result reaches the screen:
`PrintWindow` cannot capture Vulkan-presented content, and a screen grab would photograph
whatever else is on the desktop. The probe was seen on screen before the capture tool was
changed, so the path works; the map sample itself wants a human to look at it.

### It did not make the map faster, and was never going to

Worth stating plainly, because it is the usual reason to reach for Vulkan. The card is not what
this renderer is waiting for:

- A settled or spinning view on the desktop measures **0.1–0.9 ms on the GPU**.
- `draw` — the CPU time spent issuing every tile, building and model draw — **rounds to 0.0 ms**.
- Turning the world buildings off makes the GPU figure go *up*, not down (21.9 ms to 26.4 ms in
  the one harness that reads high, which is itself unexplained). Geometry is not loading it.

The frame is spent on tile selection, mesh building and the scene pass, all CPU. A faster
submission API optimises the part that already costs nothing.

### Ray-traced cast shadows

The one thing on this hardware that OpenGL cannot reach at all, and the only reason to pick the
Vulkan backend for how the map looks rather than for curiosity. `engine.Gpu.RayTracedShadows`,
0 to 1, off by default.

Hillshading asks which way the ground faces. This asks what stands between the ground and the
sun, so Rainier throws a shadow across the valley beyond it instead of merely turning dark on the
side facing away.

| settled Rainier view, sun at 10 degrees | GPU |
|---|---|
| shadows off | 0.2 ms |
| shadows at 0.75 | 1.8–2.1 ms |

Which is the whole argument for doing it here: the card was idle, so there was 1.7 ms going spare.
That GPU figure excludes the structure builds, which are recorded into the frame's setup buffer
outside the timestamps.

**Panning is a different matter.** Structures are built as tiles arrive, and that lands on the
frame: 32.9 ms a frame against 21.3 with shadows off, in the same offscreen harness. A settled
view costs almost nothing; moving costs a third as much again.

How it is put together, and why:

- **One structure per terrain tile, one for the whole frame.** Bottom-level structures are built
  as tiles arrive and kept; the top-level one is rebuilt every frame from the draws that frame
  actually made, so its transforms sit in the same render-origin space as the picture.
- **The geometry has to be interleaved.** The drawn mesh takes its horizontal position from the
  shared grid and its height from a per-tile buffer, which no acceleration structure can read as
  one stream. They are combined into `(u, v, metres)` once per tile, and everything that turns
  that into world space — extent, vertical scale, exaggeration — goes into the top-level instance
  transform. So the exaggeration slider moves a matrix rather than rebuilding any geometry.
- **The skirt ring is left out.** It is a wall hanging below each tile edge to hide the crack
  between tiles drawn at different levels; left in, every edge would cast a wall's shadow across
  its neighbour.
- **The ray starts two metres up**, or every point shadows itself.

Verified with **hillshading switched off and the light held still**, so the only thing changing
between the two captures is the ray tracing. That matters: hillshade alone darkens a frame and
swaps sides with the azimuth, and the first version of both checks below passed with the rays
turned off entirely.

- At a 10 degree sun, **50.4% of the frame falls into shadow**.
- Moving the sun north-west to south-east moves **250,985 pixels** into or out of shadow against
  70,333 that stay shaded. This is the check that matters: a ray that always hit, or a surface
  shadowing itself, would darken the picture without the shadows ever moving.
- Forcing the pipeline that does not trace takes both to **0.0% and 0 pixels**.
- Panning with shadows on, under the validation layer, raises no message.
- `TILERIDGE_VK_NO_RAYQUERY=1` makes the device behave as though it had no ray tracing, so that
  path is exercised rather than assumed: full parity, no validation messages.

Switching it on has to build a structure for everything already resident. All at once that
stalled a frame for 107 ms, so it is spread over frames at `MaxOccluderBuildsPerFrame`.

**Buildings cast too.** See the Buildings section below for how, and for what they still do not
do: a tower shades the street, not its neighbour.

Memory, measured over Manhattan's 2.83 million triangles: 190 MB of structures built for fast
tracing, 148 MB built for fast building, against 6 GB free.

### Still not built

- **Uploads on a dedicated transfer queue**, off the thread that draws. That targets the real
  hitches: the eight-texture-per-frame cap, and the 2.3 ms a frame still spent uploading building
  meshes. The backend submits transfers and drawing on one queue.
- Building occluders, as above.

### WPF

Harder, and not proven here. WPF has no composition interop: the route is `D3DImage`, which takes
a Direct3D 9Ex surface, so a Vulkan image would have to be copied through D3D11 into a 9Ex shared
surface — two hops and a second API. The alternative, a child window owning a real Vulkan
swapchain, works but is airspace-bound: WPF can draw nothing on top of it, which would cost the
overlay panel the sample has today.

## Drawing on the map

There is a general drawing surface, not just pins: lines, rings, circles, rectangles and points,
draped over the terrain.

```csharp
engine.Shapes.Add(MapShapes.Line([(51.50, -0.12), (48.85, 2.35), (52.37, 4.89)]));
engine.Shapes.Add(MapShapes.Circle(46.8523, -121.7603, radiusMetres: 2000,
                                   fill: ShapeColour.FromBytes(0, 120, 255)));
engine.Shapes.Add(MapShapes.Rectangle(40.70, -74.02, 40.80, -73.93));
```

**Nothing is rasterised, and Skia is not involved.** Skia is only the tile decoder here. A 2-D
canvas cannot follow a tilted surface: every shape becomes real triangles that the depth buffer
treats like anything else, so a line disappears behind a hill and a filled zone wraps over one.

The ground height travels in the mesh's per-vertex ground term rather than in the vertex's own z.
That split is the whole of draping: the renderer multiplies the ground by the terrain
exaggeration and leaves an object's own height alone. Folding the ground into z instead — which
is what this did at first — leaves a line at its true elevation while the terrain around it
grows, and at 2.5× the mountain swallows it whole. The drape check caught that: 0% of the line
visible at 2.5× against 86% after the fix.

### What the drape check measures

A line up Mount Rainier's flank, and then the question of whether it is visible at each point the
terrain says it should be. The first attempt compared the pixel count against the same line
lifted clear of the ground; that was no measurement at all, because lifting a line at a tilt
brings its far end up out of the horizon's compression and the "ratio" moved with the zoom.

Measured on that view: **100% at pitch 0 and 30, 90% at pitch 60**, and holding across 4, 16 and
32 m/px and an exaggeration change. Sinking the line 400 m takes it to 0%, which is what makes
the check able to fail.

**A draped ribbon thins on steep ground at a high tilt.** It lies on the surface, so on a slope
facing away it is seen nearly edge-on and projects thinner than the pixels it asked for, until
pieces drop below one pixel. Widening the same line at pitch 60 from 6 px to 12 px takes it from
90% to 99%, and to 24 px takes it to 100%; lifting it instead changes nothing, which is what
rules out the other explanation. If a path matters at a steep tilt, give it a wider stroke.

### Files

GeoJSON and GPX, read and written:

```csharp
engine.Shapes.AddRange(ShapeFile.Load("route.gpx"));      // the format is sniffed, not assumed
ShapeFile.Save("drawn.geojson", engine.Shapes.Shapes);
```

**The whole of GeoJSON is read, not the part this renderer draws.** RFC 7946 is a short spec with
a finite list of things in it, so "supports all of GeoJSON" is a table of tests rather than a
claim: every geometry type, a GeometryCollection nested inside another, a Feature with a null
geometry, null properties that stay null, polygon holes, a third number in a position kept as an
altitude, a bbox at every level the spec allows one, foreign members, and an id that keeps
whether it was a string or a number.

GPX is there because a recorded path is what GPX is for, and because it carries two things
GeoJSON has no place for: an elevation and a timestamp on every point. All three of its
containers are read, and a track's segments are kept apart — the gap between two segments is
where the recorder stopped, and joining them would draw a straight line across whatever lies
between.

### Where it is thin

- **One mesh per shape and per part**, because colour travels in the instance rather than the
  vertex. That suits tens or hundreds of shapes. Tens of thousands want a different arrangement.
- **A circle and a rectangle have no GeoJSON of their own**, so both are written as the ring they
  are drawn as. Loading that file back gives a polygon.
- **A polygon's interior follows the terrain only as well as its outline does.** The ring is
  split to the terrain's own spacing before triangulating, but a very large filled area over
  broken ground will cut through it.
- **Clicking does not pick a shape.** `MarkerAt` finds pins; there is no equivalent for shapes.
- **A fill is solid: `ShapeColour.A` is not drawn.** It exists so that GeoJSON's
  `stroke-opacity` and `fill-opacity` survive a round trip through a file. Drawing it means an
  alpha channel on every scene instance, which all three backends read as a flat run of floats —
  a change to the vertex format rather than a line of shader. A polygon read from a file with no
  `fill` property is therefore outlined and not filled, rather than being given a translucent
  fill that would come out as an opaque slab over the map.

## Searching for a place

34,288 towns and cities, baked from [GeoNames](https://www.geonames.org/) `cities15000`
(CC BY 4.0). The credit line is written into the file rather than left to whoever remembers it.

```csharp
using var file = File.OpenRead("places/places.bin.gz");
var places = PlaceIndex.Load(file);
foreach (var hit in places.Search("zurich", limit: 5))
    Console.WriteLine($"{hit.Describe()}  {hit.Latitude}, {hit.Longitude}");
```

A flat array scanned in order, not a tree: thirty-odd thousand entries is small enough that a
scan with an early exit beats anything cleverer, and it has to run on the browser's single
thread. The list is sorted biggest first when baked, so a prefix search can stop as soon as it
has enough and "Paris" is the French one before it is the Texan one.

**Accents are folded by hand, not through `String.Normalize`.** Normalising needs ICU, and the
browser runtime is routinely built without it — where it throws rather than returning something
unhelpful. So "sao paulo" finds São Paulo and "zurich" finds Zürich, in a browser too.

Rebuild the file with `dotnet run --project tools/TileRidge.BakePlaces -- samples/Shared/places/places.bin.gz`.

## Models from files

`TileRidge.ModelFiles.ModelImport` reads a model and makes it the size the real thing is, the right
way up and the right way round to stand on the map.

```csharp
var pyramid = ModelImport.Load("khufu.glb", new ModelFit { HeightMetres = 138.5 });
engine.PlacedModels.Add(new MapModelPlacement("khufu", x, y, pyramid, YawDegrees: 45));
```

| Format | |
|---|---|
| `.glb` | glTF 2.0 binary — one file, nothing external. The one to use. |
| `.gltf` | glTF 2.0 JSON, with its buffers beside it or inline as data URIs |
| `.obj` | Wavefront OBJ, with its `.mtl` if one is beside it |

**Not FBX or USDZ**, and the error says so: FBX is a proprietary binary that changes between
versions, USDZ needs USD, and every tool that writes either also writes `.glb`.

Three things have to happen to a file before it is a thing on a map, and **none of them is in
the file**:

- **Which way is up.** glTF says Y, this engine says Z, OBJ says nothing. The conversion
  relabels the axes rather than rotating the data, so a model does not come out mirrored.
- **How big it is.** A file's units mean whatever its author meant. `ModelFit` takes
  `HeightMetres`, `WidthMetres`, `DepthMetres` or a plain `Scale`; given more than one, the
  smallest of the scales is used, so the model fits inside all of them rather than bursting out
  of one.
- **Where its origin is.** By default it comes out standing on zero with its footprint centred,
  which is what a placement's position and yaw then mean.

A placement stands on the **highest ground its footprint covers**, not the ground under its
middle: a hundred-metre model stood on its centre is half buried, with the hillside cutting up
through its faces in a shape that reads as a fault in the renderer rather than as ground.

**Colours, not textures.** Each material becomes one part with one flat colour, from glTF's
`baseColorFactor` or OBJ's `Kd`, and a model of five materials is five instances standing in the
same place. The material's image is not sampled: a scene vertex carries a position, a normal and
a ground height and nothing else, so a texture would mean a new vertex attribute and a new
pipeline on each of the three backends. At the scale a map draws a building at, flat material
colours with the renderer's own lighting read as the shape they are.

Compressed geometry — Draco, meshopt — and sparse accessors are **refused by name** rather than
drawn as noise, and a `.gltf` that points at a file outside its own folder is refused outright: a
model is something downloaded from the internet, and the path to its buffer is written inside it.

A path file can stand models on the map without any code. A Point with a `model` property names a
file beside it, and is still only a pin as far as the camera is concerned:

```json
{ "type": "Feature", "id": "Khufu",
  "properties": { "model": "khufu.glb", "modelHeightMetres": 138.5, "modelYaw": 45 },
  "geometry": { "type": "Point", "coordinates": [31.1342, 29.9792] } }
```

`modelWidthMetres`, `modelDepthMetres`, `modelScale`, `modelUp` (`y` or `z`) and `modelColour`
are the rest of it; `--no-models` renders the same flight without any of them.

### What this does not solve: Giza

The pyramids at Giza were two grey cubes because OpenStreetMap maps them as buildings and the
renderer extrudes building footprints. A model does not fix that, and it turns out nothing needs
to: **the elevation data already contains the pyramids.** They are 140-metre mounds in the AWS
terrain tiles, so a model of a pyramid placed there stands inside the one the terrain already
draws, and only its apex pokes out — which looks exactly like a bug.

What Giza needed was `buildings: false`, which stops the cubes and leaves the real thing. The
importer is for places where the geometry genuinely is not there.

## Recording a video

`tools/TileRidge.Render` flies the camera along a path file and writes frames for ffmpeg, or numbered
PNGs.

```
TileRidge.Render --path flight.gpx --out - --width 1280 --height 720 --fps 30 --seconds 15 --sun ^
  | ffmpeg -f rawvideo -pixel_format rgba -video_size 1280x720 -framerate 30 -i - ^
           -c:v libx264 -pix_fmt yuv420p flight.mp4
```

**Run that from `cmd`, not PowerShell**, which rewrites bytes going through a pipe and turns the
video into noise.

### A tour of several places: `--all-lines`

By default the camera flies the longest line in the file, which is what a drawn path or a
recorded GPX track holds. `--all-lines` flies **every** line instead, in the order the file
lists them, with a hard cut between each.

Two tour files ship with the repo:

| File | Legs | Length |
|---|---|---|
| `samples/Shared/paths/canada-tour.geojson` | seven downtowns and four of the Rockies, west to east | 77.5 s |
| `samples/Shared/paths/world-tour.geojson` | twelve places on five continents, the Grand Canyon to Sydney | 82.5 s |

![Mount Robson, lettered, a third of the way through the orbit the tour file asks for](docs/robson-orbit.png)

*Mount Robson, pulled back out of `canada.mp4`. The leg is a Point with a `bearing` and a `spin`,
so the camera holds over the peak and swings a quarter of the way round it; the title is drawn
into the frame after the card has handed it back, which is why both backends letter identically.*

```
TileRidge.Render --path samples/Shared/paths/canada-tour.geojson --all-lines ^
             --basemap esri --buildings --no-shapes ^
             --width 1280 --height 720 --fps 30 --out -
```

No `--resolution`, `--pitch` or `--seconds` on that line: the file sets them per leg.

**The cuts are not a shortcut, they are the only honest way to do this.** Over a downtown a
1280-pixel frame is about 1.6 km of ground, and the eleven Canadian places are 4,496 km apart
end to end. Flown as one line over the same 2,325 frames that is 1.9 km a frame, so no two
consecutive frames share any ground at all: no tile is ever reused, nothing settles, and the
result strobes rather than flies. The world tour is 52,964 km and 21 km a frame, more than ten
frame widths. Zooming out far enough to make either hop continuous puts the buildings below a
pixel, which loses the thing the video is for.

A leg's heading is never taken across a cut: the bearing comes from a chord within one leg,
clamped at that leg's ends, so the frame before a cut faces along the place being left rather
than swinging towards the next one a thousand kilometres away.

#### What the file tells the camera

Each leg's GeoJSON `properties` may say what the camera does over it. A file that sets none of
them is aimed and paced exactly as it was before any of this existed — where it is *flown* has
since changed, deliberately: see [The line the camera flies along](#the-line-the-camera-flies-along)
and [Every pass starts from the same view](#every-pass-starts-from-the-same-view).

| Property | What it does |
|---|---|
| `title` | words lettered across the middle of the frame as the leg opens |
| `titleSeconds` | how long they stay, fades included; default 3.5, never longer than the leg |
| `titleSize` | how big the lettering is, as a multiple of its usual size; clamped to 0.25–4 |
| `seconds` | how long this leg lasts; legs that give none share what is left of `--seconds` |
| `pitch`, `pitchTo` | camera tilt at the leg's start and end, eased between |
| `metresPerPixel`, `metresPerPixelTo` | how much ground a pixel covers, eased between, so the view zooms |
| `spin` | degrees a second added to the heading, counted from this leg's own start |
| `bearing` | a fixed heading, instead of the direction the line runs in |
| `ease` | `linear` (default), `in`, `out` or `in-out`: how the leg is paced |
| `basemap` | draw this leg on another basemap, by its catalogue key |
| `buildings` | `false` stops the streamed buildings being drawn over this leg |

`buildings: false` hides them rather than unloading them — the tiles go on streaming and the
meshes stay built, so a leg that wants them back costs a frame rather than a minute of fetching.
It exists because OpenStreetMap maps some monuments as buildings: a leg that wants to show the
thing itself has to stop the extruded footprint standing in the same place. A `basemap` swap does
throw away the textures, which is why it only happens when a leg actually asks for a different
one; `--selftest` across a swap passes, two warm passes identical.

Keys are matched with the punctuation and the case taken out, and an American spelling of metre
works, so `metresPerPixel`, `meters_per_pixel` and `Metres-Per-Pixel` are one key. A value that
makes no sense — an unknown `ease`, a negative `seconds` — stops the render with a message
rather than being ignored. Every leg's resolved state is printed before the first frame, so a
key that was misspelt shows up as a missing number:

```
[render]   leg 2: Mount Robson — orbit - 8.0s, holding, pitch 48, 7.20 m/px, bearing 170, spin 12.0deg/s, title "Mount Robson" 3.5s
[render]   leg 5: Moraine Lake - 8.0s, pitch 52, 2.60->1.70 m/px, ease inout, title "Moraine Lake" 3.5s
```

**Ground scale is in real metres, not in the Mercator units the camera holds.** The two differ
by 1/cos(latitude): nothing within one city, a factor of two across a world tour. The same
number would otherwise frame Singapore and Venice at visibly different scales, and a file
written while looking at one of them would be wrong for the other.

**A Point that says where the camera should point, or how far above the ground it should be,
becomes a leg that holds over that one spot** — which is how a tour orbits a peak rather than
crossing it. Mount Robson, Iguazu Falls and Santorini are all Points with a `bearing` and a
`spin`. A `title` alone is not enough, and deliberately so: pins drawn in a map editor carry one
as a matter of course, and a file of twenty labelled pins beside one line would otherwise become
a twenty-one leg tour in which twenty legs stare due north. A Point that says nothing about the
camera is still only a pin: both files put one at each place a line flies over, and `--markers`
stands them up.

#### Recording a leg from the window

**Record view** in the samples' Draw section adds the view you are looking at to the path as a
leg: where the camera is, which way it faces, how far it is tilted and how much ground a pixel
covers. Save the path as GeoJSON and the renderer flies it with `--all-lines`.

Composing a flight by typing coordinates is the slow way round. The window already has a camera
pointed at something, and the thing that is hard to write down — a bearing of 213 degrees at 1.6
metres a pixel over a particular corner of a city — is exactly what it already knows.

A recorded leg is a Point, which the renderer flies as a hold: the camera stays where it was put
and turns if the file gives it a spin. Two recorded views are the honest way to record the ends
of a line between them.

The scale is recorded in **real metres**, converted back at the leg's own latitude, so a view
composed over Oslo frames Nairobi the same way. The property names are `TileRidge.Geo.TourRecorder`'s
constants and the renderer's parser reads the same ones; a test records a camera, writes the
file, reads it back and flies it, and fails if either side renames a key.

**It is in the two Avalonia samples** — desktop and Vulkan — which share one panel. The WPF
sample and the two web heads have their own panels and do not have it.

#### Dissolves, and credits in the picture

`--crossfade S` softens each cut; it is on at 0.4 s, and `--no-crossfade` restores the hard cuts.

Be clear about what it is: **the last frame of the leg being left, held still and faded out over
the opening of the next one.** A true cross-dissolve would need both legs drawn at once, and the
two are a continent apart with their own tiles, their own terrain and often their own basemap —
the renderer can be in one place at a time. Over a third of a second a held frame and a live one
are not told apart; over two seconds they are, which is why the default is short.

`--credits` writes the attribution into the picture, one source to a line, right-aligned along
the bottom. Off by default: a video is usually cut into something that carries its credits
elsewhere, and burning them in is a decision about the finished thing rather than about the
render. When the frames *are* the finished thing it is the only place they can go, because
nothing downstream of a raw frame stream can add any.

The credits cover **every basemap any leg asks for**, not only the one the command line named: a
tour that draws one place on OpenStreetMap owes OpenStreetMap a credit whatever the rest of it is
on. Four credits joined end to end is a hundred and seventy characters, which fits no preview
frame at a readable size, so they stack and shrink until the longest fits.

Everything that happens to a frame after the card hands it back happens in one order — dissolve,
credits, title — and all of it before anything reads the frame, so the hash a self test takes,
the raw stream and the PNGs all see the same pixels. A self test with both on passes, two warm
passes identical.

#### Looking at part of a flight

Composing a flight is a loop of aim, render, look, adjust — and most of the cost of that loop is
the looking. Re-rendering a whole tour to judge one place's framing is minutes for a second of
video.

```
TileRidge.Render --path world-tour.geojson --all-lines --leg 7 --out frames   one place only
TileRidge.Render --path world-tour.geojson --all-lines --from 900 --to 960    these frames only
TileRidge.Render --path world-tour.geojson --all-lines --sheet 3 --out sheet.png
```

`--sheet N` writes **one picture of N frames from each leg**, taken just inside each end and
spread between, each labelled with the frame it came from so you can go straight back to it. The
Canada tour as a 33-frame sheet at 960×540 takes **21 seconds** against six minutes for the
video.

The flight is always flown in full: everything the camera does is worked out from the frame
number, so the frames that are skipped cost nothing. **A frame drawn on its own is the frame a
full render would have drawn** — measured over a leg of the Canada tour, byte for byte, with the
buildings streaming.

The exception is streamed traffic. Its cars live on whichever roads were resident when the scene
was last built, and a flight rebuilds it several times on the way, so skipping the frames in
between puts them somewhere else. Measured over Toronto: 7 frames of 13 differ, by 293 pixels of
57,600 and a mean of 0.1 of 255 — the cars, and nothing else. The renderer says so when a range
and traffic are asked for together.

#### The line the camera flies along

A camera placed on the ground rides every hollow and hummock it passes over. Climbing towards a
summit it goes up, then down a little into a bowl, then up again — and because the eye sits a
fixed distance behind and above the point it is looking at, the whole view pumps with it. Nothing
that actually flies does that. A drone climbing a mountain rises steadily and clears the ridge;
it does not dip into the dimples on the way.

So the camera is given a line instead of the ground. The line is the ground's upper envelope: the
lowest curve that stays above everything the camera must clear and never rises or falls faster
than a stated gradient. It is a cone dilation — drag a cone of that gradient along the ground and
keep the top — followed by a smoothing pass, with enough headroom added first that the smoothing
cannot pull it back down through the ground, and the unused part of that headroom given back
afterwards so the line hugs the ground as closely as its own smoothness allows.

Measured over the Canada tour, per leg: **the ground changes direction 20 to 43 times, the line
0 to 6.**

```
[render]   leg 1: flown at 11-37 m over ground 0-35 m; the ground changes direction 30 times, the line 2
[render]   leg 5: flown at 1912-1946 m over ground 1886-1935 m; the ground changes direction 43 times, the line 3
```

Two things fall out of it. The flight stops pumping, which is what it is for. And **the camera
stops flying into hillsides**: the ground is measured under the eye as well as under the point it
looks at, which on a tilted view is a different place entirely, and which is what used to put a
leg inside a cliff at its far end.

Every leg has its own line. A tour cuts between places thousands of kilometres apart, and one
dragged across a cut would have one place's mountains deciding the height over the next one's.
That is not hypothetical: a sample taken at the very end of a leg lands on the *next* leg, and
one such sample put the whole Vancouver leg at the height of Mount Robson — three thousand metres
above the sea Vancouver stands on, with every frame of it empty.

| Flag | |
|---|---|
| `--no-smooth-altitude` | sit on the ground, as before |
| `--altitude-smoothing M` | how far the smoothing reaches along the ground; default 1200 |
| `--altitude-climb G` | the most the camera may rise or fall per metre flown; default 0.2 |
| `--altitude-clearance M` | how far above the ground the eye is kept; default 60 |

The line is built once, before the first frame, from elevation the warm-up has already loaded,
and then never recomputed — it has to be a function of how far through the flight we are and
nothing else, or two runs of the same command would not agree. The path is then flown a second
time, because the first warm-up loaded the ground for a camera that was sitting on it.

**This changes every video that flies a path.** `--no-smooth-altitude` restores the old flight
exactly.

#### Every pass starts from the same view

Frame zero does not follow nothing. It follows the warm-up on the first pass, and the last frame
of the pass before on the others, and those are different places; streaming takes a few frames
to catch up with a jump that big. Measured, two warm `--selftest` passes of a short render used
to disagree on exactly their first three frames and agree on everything after, and the
disagreement went away as soon as the render was long enough for the cache to converge before
the pass ended — which is why a 1,680-frame tour self-tested clean while a 16-frame one did not.
It reproduces on the commit before this was fixed.

The renderer now settles at frame zero's view, four frames thrown away, before each pass starts.
Measured on a 16-frame flight when that was the only change, frame zero moved by a mean of 1.4 of
255 against 26.3 for one frame of motion — the same view, drawn from more of its tiles, and every
other frame byte-identical.

#### Lettering

`title` is drawn on the processor, into the pixels the card has already handed back, rather than
by the renderer. Both backends therefore letter a frame identically and neither needs a font
atlas, a glyph shader or a second pipeline — and a title belongs to the video rather than to the
map, so it must not tilt with the ground or scale with the zoom. It is sized from the frame
height — a little over a tenth of it, `titleSize` either way — outlined so it reads over snow as
well as over water, and faded in and out within the time the file gave it, never outliving its
own leg. `--no-titles` renders the same flight with none of it.

The face is the first of Segoe UI Semibold, Segoe UI, Arial or DejaVu Sans that is actually
installed — checked by name, because a family that is missing does not come back empty, it comes
back as the default face under the name you asked for. A script none of those covers will letter
as empty boxes.

### Both backends, and everything the window can do

`--backend vulkan` draws the frames with Vulkan instead of OpenGL. It needs no window, no
surface and no swapchain: the frame is rendered into the device's own image and copied straight
back, which is also why it keeps working on a machine whose desktop presentation has gone wrong.

![Midtown Manhattan rendered headless, with procedural facades and ray-traced shadows](docs/render-vulkan.png)

That is `tools/TileRidge.Render` alone — no window was opened to make it. It is also the only way to
record the two things only Vulkan can do:

```
TileRidge.Render --backend vulkan --at -73.982,40.756 --resolution 1.6 --pitch 58 ^
             --buildings --traffic --sun --facades 1 --shadows 0.9 --msaa 8 --anisotropy 16
```

Every switch the sample panel offers now has a flag, so a view composed in the window can be
recorded as it was composed. The settings that have no meaning without a window — detach, hide
the panel, the pointer readout, the file dialogs — are the only ones left out, along with sizing
the caches from video memory, which depends on what else is using the card.

**This changes what a video looks like, on the flat-coloured basemaps.** Relief shading travels
with the basemap and the renderer never set it, so every video came out with the engine's
default of zero. It now takes the strength that suits the basemap, as the window does: still 0
for the three aerial ones, so a default `--basemap sentinel` render is unchanged, but 0.5 to 0.7
for OpenStreetMap, USGS Topo, NRCan and Esri topo. `--hillshade 0` restores the old look.

A near-miss in the same place, caught in review: `--anisotropy` first defaulted to 1, which is
not "unset" but "off" — the engine starts at 8. Every render that did not name it would have
quietly lost the filtering that keeps the ground legible towards the horizon, which on a tilted
map is the whole reason the setting exists. It is now left alone unless given, and the flat-out
case has its own flag, `--no-anisotropy`. The launcher's log line reads `anisotropy: 8x`.

| In the panel | On the command line |
|---|---|
| Basemap list | `--basemap sentinel\|osm\|canada\|topo\|usgs\|esri\|esri-topo` |
| Roads and labels, road opacity | `--overlay`, `--overlay-opacity` |
| 3D ground, exaggeration | `--no-terrain`, `--exaggeration` |
| Hillshade, light direction | `--hillshade`, `--light AZ,ALT` |
| World buildings, traffic | `--buildings`, `--traffic` |
| City (cars and people) | `--city amsterdam` |
| Markers | `--markers` |
| Perspective, pitch, bearing, zoom | `--2d`, `--pitch`, `--bearing`, `--resolution` |
| Go to | `--at LON,LAT` |
| (no equivalent) | `--all-lines`, a tour of every line in the file, with its own tilt, scale, pacing and lettering per leg; `--no-titles`; `--no-smooth-altitude` and the three flags that shape the line it flies |
| Rotate the view | `--spin DEG/S` |
| Follow the real sun, time scale | `--sun`, `--sun-start`, `--sun-speed` |
| Anisotropy, multisampling, GPU timing | `--anisotropy`, `--msaa`, `--gpu-time` |
| Ray shadows, building facades | `--shadows`, `--facades` (Vulkan) |

One consequence worth knowing: the two web heads offered five of the seven basemaps, under
their own copy of the list. Reading from the catalogue they now offer all seven, so **USGS
Imagery and Esri topo have appeared in the browser**, and the index a page passes to
`SetBasemap` has shifted — index 4 is USGS Imagery where it used to be Esri aerial. All seven
were driven in Chrome on both web heads: each draws, each carries its own attribution, and the
hillshade follows the basemap.

`--validate` loads the Vulkan validation layers *and reports what they said*, failing the run
with exit `5` if they found errors. Without the reporting it only meant "load the layer": the
messages went to the debug callback and nowhere a caller could see, so a render that broke every
rule in the specification still exited zero. The all-features Manhattan render above comes back
**0 errors, 0 warnings**, with every feature on.

Getting that number to mean anything took two goes. The first version counted the layer's
messages and *then* let the teardown run — and `vkDestroyDevice` is exactly where the layer
reports objects nobody freed, so it was counting before the interesting part had happened. With
the teardown moved ahead of the count, the two orders separate cleanly:

```
old order (no ShutdownGl):  vkDestroyDevice(): VkDevice has 490 leaked objects
new order:                  0 errors, 0 warnings
```

The tool never called `ShutdownGl`, which releases the scene, the shapes, the pins, the tile
textures and the elevation buffers through the device and only then disposes the device. It now
calls it, in the order the Avalonia control uses.

A feature the card cannot provide stops the render rather than silently producing a video that
looks like the switch does nothing. `--facades` or `--shadows` without `--backend vulkan` is
refused on the command line; a feature the device turns down at runtime is reported with its
reason and exits `4`. `--best-effort` renders anyway.

Attribution goes to standard error at startup. A video carries none of its own and nothing
downstream of a raw frame stream can add any, so that is the only place it can go.

Two rules hold it together. Frames go to standard output and every word of commentary to
standard error: one stray `Console.WriteLine` in a raw video stream is a band of magenta across
one scanline and an encoder that never says why. And nothing reads the wall clock — the sun, the
traffic, the spin and the camera all move by exactly one frame of simulated time, so a slow tile
fetch changes how long the render takes rather than what is in it.

The camera is placed along the path by arc length rather than by the file's own points: a GPS
track has its points wherever the recorder happened to sample, bunched at a traffic light and
sparse on a motorway, and flying point to point would lurch exactly there. Its bearing comes
from a chord either side rather than from the segment it is on, or a recorded track's short
noisy segments make the view jitter frame to frame.

### A warm-up pass, and what `--selftest` actually claims

Before recording, the renderer flies the path once writing nothing. A line draped on terrain is
built from the elevation that has arrived, and elevation only arrives for what the camera has
looked at; without the warm-up the first seconds show a path draped on half-loaded ground.

`--selftest` renders the flight three times and compares **the two warm passes**, which is the
claim that can be stood behind: if anything in the renderer read the wall clock, two passes over
the same cache would differ, because they take different amounts of time. They are identical —
on both backends, over Manhattan, with buildings, traffic, the sun, ray-traced shadows, facades,
4× multisampling, 16× anisotropy and a spinning camera all on at once.

### What settling actually waits for, and four ways it used not to

Each frame is drawn repeatedly until its tiles have stopped arriving, and only then recorded.
Four things it was not waiting for, each of which recorded a frame mid-stream and said nothing:

- **An empty shape layer never reported its ground resolved.** The flag is only set inside the
  rebuild, and the engine skips the rebuild when there is nothing to draw, so a render with no
  path file waited out its whole patience on *every* frame and then drew the frame anyway. A
  one-frame view that took 8 seconds now takes 0.2.
- **Flat ground has no terrain meshes**, so `--no-terrain` could never satisfy a condition
  counting them. Same symptom: the full budget, every frame.
- **A flight with `--no-shapes` skipped the warm-up**, because the warm-up was conditional on
  drawing the path rather than on flying one. Two warm passes then disagreed on every frame.
- **Ray-traced shadows needed terrain to exist.** The structure was only built when there was at
  least one terrain occluder, so `--no-terrain --buildings --shadows` reported shadows off with
  the reason "no occluders built yet" — true, in that none ever would be. Buildings now cast
  without it, onto the flat ground the tile pipeline draws: 2.9% of the frame changes.
- **Ray-traced shadows build a few acceleration structures a frame**, so switching them on does
  not stall. Right for a window, wrong for a recorder: a frame taken mid-backlog keeps its
  missing shadows forever.

A fifth was written up as a fix and is not one. The overlay is a second quadtree, always behind
the basemap, and a frame recorded before it arrives carries no lettering — but the engine folds
the overlay layer's in-flight count into the frame's, so the existing wait already caught it.
Tried deliberately with a warm basemap and an overlay that is never cached to disk, the frame
came out fully lettered with the new condition taken out. It is kept as a precaution and for the
`lettered N/N` line it carries, not as a repair.

The cold pass is now **much** closer to the warm ones, and sometimes equal: 0 frames of 8 on the
Manhattan view, 2 of 8 on a path flight. It is not a guarantee. A terrain mesh is still replaced
the moment a finer elevation tile lands, and what a cold pass draws still depends on what had
arrived. The claim that can be stood behind is the warm-against-warm one, and **a flight worth
keeping is still worth rendering twice.**

Pinning the elevation sample to the level the camera implies was tried, to make the cold pass
reproducible too; it put the line where the ground was not, and the drape check fell from 1,850
drawn pixels to 72. It was reverted.

### One thing `--selftest` fails on, honestly

**`--msaa` on the OpenGL backend is not bit-exact between runs.** Two renders of the same single
frame over Mount Rainier at 4× differ on **0.35% of pixels, mean 0.004 of 255, none by more than
20** — hairline variation along edges, invisible in the picture, and enough to break a check that
compares hashes.

A three-way comparison places it: with a completely still camera and the same tiles, OpenGL at
4× differs frame to frame *within* one pass; OpenGL with multisampling off is identical; and
Vulkan at 4× on the same view is identical. So it is the OpenGL multisample path and nothing the
renderer varies between frames. Whether it is the driver's resolve or this backend's use of it
has not been established, and is not claimed.

### One more, unexplained

The OpenGL timer query can be left unable to collect. Adding two render-check frames that change
`Gpu.Anisotropy` immediately before the GPU-timing checks turned `--gpu-time`'s reading into
"no reading", reproducibly, with nothing else running — even though the timer is switched on
*after* those frames and then given twenty frames to produce a result. Moving the two checks
after the timing section restores it: 0.21 ms. The checks were moved and the cause is recorded
rather than explained. `--gpu-time` itself reads correctly — 0.5 ms on a 1280×720 city frame.

Vulkan's resolve *is* bit-exact: the same flight with `--msaa 4`, `--shadows`, `--facades`,
`--anisotropy 16`, buildings, traffic, sun and spin all on passes `--selftest` byte for byte.
So multisampled video that has to be reproducible wants `--backend vulkan`; on OpenGL, leave
`--msaa` off or accept that two renders will not hash the same.

This is the backend, not the recorder — `--msaa` simply had no flag before, so nothing had ever
asked the question.

### The spin used to accelerate

`--spin` added its step to the camera's *current* bearing. With a path that is harmless, because
the path overwrites the bearing at the start of every frame — but `--at` leaves nothing to
overwrite it, so the offsets compounded: frame n landed at the sum of every step before it. The
view accelerated through the video, and a second render started wherever the first stopped, so no
two runs agreed. `--bearing` was read only inside the path branch, so a view aimed with `--at`
ignored it altogether. The bearing is now a function of the frame number alone
(`FlightBearing.At`), with unit tests on the rate, the repeatability and the wrap.

Verified end to end: 450 frames in at 1280×720, all 450 settled, `ffprobe` reports 450 frames out
at 30 fps and 15.0 seconds; and a 24-frame Vulkan render wrote exactly 24 × 640 × 360 × 4 bytes.

## Limitations

These are real and worth knowing before you adopt it:

- **Traffic is decorative rather than simulated.** It now runs anywhere the vector tiles have
  roads — `engine.Traffic.Enabled` reads the `transportation` layer out of the same tiles the
  buildings arrive in — but vehicles pass through each other, ignore junctions, and at the end of
  a street one disappears and reappears on another. Only the baked district has pedestrians
  walking on authored pavements. See [The 3D city](#the-3d-city) for the full list.
- **Streamed traffic is one or the other, not both.** While `Traffic.Enabled` is on it stands in
  for `Scene`, so the baked district and the streamed roads do not run together.
- **Turning streamed traffic on refetches every building tile.** The roads have to be read out of
  the tile bytes, and a tile decoded without them cannot grow them later. The tiles come from the
  disk cache, so this costs decoding rather than downloads.
- **Shapes and the drape.** A draped ribbon thins on steep ground at a high tilt, a polygon's
  interior follows the terrain only as well as its outline does, and clicking does not pick a
  shape. See [Drawing on the map](#drawing-on-the-map).
- **A recorded render is reproducible only from a warm cache.** See
  [Recording a video](#recording-a-video).
- **The video renderer draws no overlay attribution into the frames.** It prints what has to be
  credited on standard error at startup; putting it in the picture is on whoever encodes it.
- **One overlay, sharing the basemap's quadtree.** There is a single overlay slot, not a layer
  stack, and selection runs only against the basemap's schema. Two overlays (roads *and* separate
  place labels) would need a third sampler or a second pass.
- **Vector layers, labels, symbols and Mapsui widgets are not drawn.** Only raster tiles are.
  `map.UnsupportedLayers()` lists what a given Mapsui map would lose.

  The way to close this is to rasterise Mapsui's own styles to textures and drape them per tile.
  That route has been **proved to work but is not built** — see
  [Mapsui vector layers: measured, not built](#mapsui-vector-layers-measured-not-built).
- **No globe.** Tiles are drawn on a flat EPSG:3857 ground plane, so at very low zoom the
  projection distortion towards the poles is the usual Web Mercator distortion, not a sphere.
- **Terrain is a displaced plane, not a surface model.** Elevation comes from a single DEM at up
  to level 15 and the ground is still a flat EPSG:3857 grid underneath. See
  [Terrain limitations](#terrain-limitations) for the full list.
- **Pitch is capped.** `Camera.MaxPitch` defaults to 60° and is itself capped at
  `MapCamera.PitchCeiling` (85°), because at 90° the eye lies in the ground plane. Tilt input is
  clamped rather than allowed to raise the ceiling.
- **No world wrapping.** Panning past the antimeridian does not repeat the map.
- **Mapsui's `Navigator` is not the source of truth** — the camera is. `MapsuiInterop.SyncTo`
  pushes camera state onto a Mapsui map if you need to keep a 2D Mapsui view in step.
- **Only the first `TileLayer` of a Mapsui map is used.** `FindTileSource()` takes one raster
  source; a multi-layer Mapsui map is not composited.
- **No in-memory tile expiry.** Tiles held in memory are dropped only by LRU eviction or
  `ClearCache()`, so a source that updates its tiles will not refresh on its own within a session.
  The disk cache does take an `expiry`; see [Keeping tiles between runs](#keeping-tiles-between-runs).
- **The control is not disposed on detach.** Detaching releases GL but keeps the engine, so a
  tab switch does not blank the map. Call `Dispose()` when you are finished with the control.

Failed tiles *are* retried: a transient error (429, 503, a dropped connection) backs off
exponentially from `TileLoader.RetryBaseDelay` for up to `MaxAttempts`, while a 404 or an empty
or undecodable body is treated as permanent and not retried.

That was the intent for a long time before it was true. `Request` tested the failure map for
membership rather than calling `HasFailed`, so a key stayed out for the rest of the session
whatever its backoff said, and a tile lost to one dropped connection never came back. The test
that was meant to cover it only asserted that `HasFailed` went false, never that a fetch
followed. `A_tile_that_failed_transiently_is_actually_fetched_again` asserts the second fetch.

**The retry rides the next frame.** Nothing wakes the renderer when a backoff window expires —
there is no timer, and `TileReady` fires when a tile fails or arrives, not when it becomes
eligible again. Both hosts draw on demand, so a tile whose window passes is refetched the next
time a frame is drawn for some other reason: the camera moving, another tile landing, the spin
running. On a completely still view it waits for one.

## Licence

TileRidge's source is MIT — see [LICENSE](LICENSE).

That does not cover everything here. The baked city data under `samples/Shared/cities` is derived
from OpenStreetMap and carries the **Open Database Licence**, not MIT, and the tile services the
samples fetch from are licensed by their providers rather than by this project.
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) sets out all of it.

## Attribution

- Map imagery © [OpenStreetMap](https://www.openstreetmap.org/copyright) contributors.
- Esri World Imagery: *Source: Esri, Vantor, Earthstar Geographics, and the GIS User Community.*
- Esri World Transportation: *Esri, HERE, Garmin, © OpenStreetMap contributors.*
  Both strings are exposed as constants on `Basemaps` and shown in the samples; display them
  wherever the tiles are shown.
- Building footprints, heights and street centrelines from
  [OpenStreetMap](https://www.openstreetmap.org/copyright) contributors, available under the
  [Open Database Licence](https://opendatacommons.org/licenses/odbl/). The baked district in
  `samples/Shared/cities` is derived from that data and carries the same licence.
- Streamed 3D buildings from [OpenFreeMap](https://openfreemap.org/), whose tiles are built with
  [OpenMapTiles](https://openmaptiles.org/) from OpenStreetMap data under the same licence. The
  required string is `BuildingSources.OpenFreeMapAttribution`; display it wherever the buildings
  are shown. The test fixture `tests/TileRidge.Core.Tests/assets/openfreemap-whitehorse-14-2045-4691.pbf`
  is an unmodified tile from that service and carries the same licence.
- Elevation from [AWS Terrain Tiles](https://registry.opendata.aws/terrain-tiles/), which carries
  data from SRTM, GMTED2010, NED, Natural Earth and others; see the dataset page for the full list
  and its attribution requirements.

## Tile usage

The samples use OpenStreetMap's and Esri's public tile services. OSM is volunteer-funded and has a
[tile usage policy](https://operations.osmfoundation.org/policies/tiles/). Esri's ArcGIS Online
basemaps are reached here through keyless endpoints; **check Esri's current terms of use yourself
before relying on them** — this project makes no claim about what they permit. Both are fine for
development; use your own tile source or a commercial provider for anything real. Always pass a
user agent that identifies **your application** — never the person using it.

## Requirements

.NET 9 · Mapsui 5.3 · BruTile 6.0 · Silk.NET 2.23 · SkiaSharp 4.151 · Avalonia 12.2 ·
OpenTK.GLWpfControl 4.3

The libraries and the desktop samples build on the .NET 9 SDK alone. Two things need more:

- **The web heads** target `net10.0-browser`, so they need the **.NET 10 SDK** and the
  `wasm-tools` workload — `dotnet workload install wasm-tools`, which wants an elevated prompt
  on Windows. Without it those two projects fail to restore and the solution build stops;
  building `src/TileRidge.Core` or either desktop sample on its own still works.
- **`tools/TileRidge.VulkanCheck`** needs the Vulkan SDK's validation layer
  (`VK_LAYER_KHRONOS_validation`). It says so and stops if the layer is missing. Running the
  Vulkan *renderer* needs only a Vulkan driver; ray-traced shadows additionally need a card
  with `VK_KHR_ray_query`, and fall back cleanly when there isn't one.

SkiaSharp is on 4.151.2 rather than 3.x deliberately: `Avalonia.Browser` requires 4.151.2, and a
WebAssembly app can link only one SkiaSharp native build. Moving the desktop to the same version
keeps one engine for every host. It was a drop-in — no source changes, and the full suite passes
on it.
