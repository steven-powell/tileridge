# Browser spikes: what was measured, and what it forces

Two questions decided the design of the web build. Both were answered by running code in Chrome,
not by reading documentation.

## 1. Can C# drive WebGL2? Yes — through JS interop, not through Silk.NET

A plain .NET WASM app (no Avalonia) created its own `webgl2` context and ran a full pipeline from
C#: shader compile, link, VAO, vertex and index buffers uploaded from the WASM heap, an indexed
draw, and a 4x4 matrix uniform. Proof it actually drew: `readPixels` at the centre of the
triangle returned **255,140,38,255**, the exact colour of the fragment shader.

```
GL_VERSION  = WebGL 2.0 (OpenGL ES 3.0 Chromium)
drawElements err=0
centre pixel = 255,140,38,255
```

That WebGL2 *is* GLES 3.0 is what makes this cheap: the renderer's shaders already compile under
`#version 300 es`, because Avalonia on Windows runs them through ANGLE.

### The trap that cost the most time

A `Span<byte>` marshalled with `[JSMarshalAs<JSType.MemoryView>]` arrives in JavaScript as a
**.NET proxy object, not a typed array**. Passing it straight to `gl.bufferData` is accepted and
reports no error, but uploads a buffer of the right size full of **zeros**. The failure then
surfaces somewhere else entirely — an `INVALID_OPERATION` (1282) on the draw, or, once the size
is right, a draw that silently paints nothing because every vertex sits at the origin.

The JS side must call `.slice()` to copy the bytes out of the WASM heap:

```js
export function bufferData(target, data, usage) {
  gl.bufferData(target, data.slice(), usage);   // NOT: gl.bufferData(target, data, usage)
}
```

## 2. Can an Avalonia control get a GL context in the browser? No

`OpenGlControlBase.OnOpenGlInit` **never fires** under `Avalonia.Browser` 12.2.2. This was not a
layout accident — the control reported itself as laid out and visible, and WebGL2 was explicitly
requested and confirmed active:

```
probe bounds = 2048x180, visible=True
RESULT: OnOpenGlInit did NOT fire within 6s — no GL context for a custom control
```

Meanwhile Avalonia's own canvas *did* hold a live `webgl2` context (2560x1239), so the backend
renders itself through WebGL but does not share that context with a custom control. WebGL has no
notion of shared contexts, which is why.

**Consequence:** the map owns its own `<canvas>` in the page. The Avalonia WebAssembly sample puts
Avalonia's UI around that canvas rather than drawing the map inside an Avalonia control.

## 3. How expensive is a crossing into JavaScript? Enough to redesign for

Measured in the published Release build, in the page:

```
interop: 10000 crossings took 45.65 ms (4.56 us each)
same work inside JS: 0.96 ms            (0.096 us each)
```

**A crossing costs about 47x what the same WebGL call costs once you are already in JavaScript.**

That settles the shape of the browser backend. `TileRenderer` makes roughly 13 GL calls per tile,
and a tilted view selects 220 tiles, so mirroring GL call for call would spend

```
2860 crossings x 4.56 us = ~13 ms per frame in interop alone
```

before a single triangle is drawn — the entire 60 fps budget, at a tile count the desktop renders
in about 4 ms. At 4K, where selection reaches ~880 tiles, it would be four times worse.

**Consequence:** the backend interface is *not* a mirror of GL. The renderer builds a draw list
and hands it over in one call, with the per-tile state packed into a single array that JavaScript
walks. A frame becomes a handful of crossings instead of thousands. The desktop backend executes
the same list by looping in C# over Silk.NET, where a call is cheap.

## Constraints these imply

- **One rendering backend interface, two implementations.** Desktop keeps Silk.NET; the browser
  gets a WebGL2 implementation over JS interop. Whether Silk.NET itself could be driven in the
  browser was **not tested** — the spike reached WebGL through JS interop instead, and the
  interop measurement above means a Silk-shaped, call-per-GL-call design would be too slow
  regardless.
- **Tile sources work unchanged.** OpenStreetMap, Esri World Imagery, Esri World Transportation,
  Esri World Topo and AWS Terrarium all return `Access-Control-Allow-Origin: *`, so the browser
  can fetch them directly with no proxy.
- **SkiaSharp must be 4.151.2**, the version `Avalonia.Browser` requires, because a WebAssembly
  app links exactly one SkiaSharp native build. The desktop moved to it as a drop-in.
- **Single-threaded.** `Core` contains no blocking waits (`.Wait()`, `.Result`, `Thread.Sleep`),
  so its async tile pipeline survives a single-threaded runtime, but decode work shares the UI
  thread and has to stay capped per frame.


## 4. A bug the browser exposed that the desktop had been hiding

Once the map ran in the page it never went idle: a settled 150-tile view kept reporting six
texture uploads every frame, and the request counter climbed past **3,600 and rising at about 25
a second**.

Texture uploads are capped per frame, so a tile that has been fetched and decoded sits in a queue
waiting for the GL thread. It is not in any texture cache yet — so the next frame's coverage pass
saw it as missing and asked for it again. And again. The fetch came back instantly from the
browser's HTTP cache, was decoded again at roughly 8 ms a tile, and joined the back of the same
queue.

The desktop had the same bug. It simply uploads eight tiles a frame instead of three, decodes in
about a millisecond, and drains the queue fast enough that it only ever showed as a stray `up 2`
in a settled frame.

`TileLoader` now tracks the tiles that are decoded and waiting, and refuses to re-request them.
After the fix the same view reports `requested 202` and stays there, the queue drains to zero,
and the page stops drawing entirely until something changes.

---

# Performance: what was actually slow

Measured, not guessed. Phase timings were added to `FrameStats` first, because "the map is slow"
had different answers on each platform and guessing between them would have wasted the effort.

## The culprit was one line, and it was not WebAssembly

A settled browser frame cost **32.7 ms**, and it broke down like this:

```
select 26.2 | upload 1.7 | terrain 0.1 | request 0.2 | build 4.0 | draw 0.3
```

**Drawing — WebGL plus every interop crossing — was 0.3 ms.** Eighty percent of the frame was one
pure C# function: tile selection.

`CameraGeometry.GroundToScreen` rebuilt the camera's view and projection matrices on *every call*,
and selection calls it about twenty times per candidate tile: five sample points, each needing
three projections for the finite-difference resolution, plus five more for screen distance. Across
the candidates in a frame that is tens of thousands of matrix constructions.

`GroundProjector` builds them once per selection pass. Nothing else about the algorithm changed.

## Then: stop redoing work that cannot have changed

Selection is a pure function of the camera, the schema and the options. `TileRidgeEngine` now keeps the
last result and recomputes only when one of those changes. The key includes `GroundHeight` and
`ReliefRange`, which ease towards their target over several frames as elevation arrives — the
selection genuinely does change while they move.

## Results

| | before | + projector | + selection cache |
|---|---|---|---|
| Desktop, settled frame (110 tiles) | 1.93 ms | 0.79 ms | **0.13 ms** |
| Desktop, select phase | 2.4 ms | 0.6 ms | **0.0 ms** |
| Browser, settled frame (150 tiles) | 32.7 ms | — | **2.0 ms** |
| Browser, panning (median) | ~33 ms | 13.1 ms | **9.4 ms** |

## Ahead-of-time compilation: real, but a trade

Publishing with `-p:RunAOTCompilation=true`:

| | interpreted | AOT |
|---|---|---|
| Browser panning, median | 9.4 ms | **7.3 ms** |
| Browser panning, worst | 19.9 ms | **12.7 ms** |
| Download, brotli | **2.8 MB** | 8.5 MB |
| Publish time | seconds | +145 s |

Three times the download for about 1.3x on a moving camera. Worth it for a production deployment
on a fast connection; not worth it for development. The default stays interpreted.

## Should this have been written in JavaScript?

No, and the numbers say why. Drawing costs 0.3 ms — WebGL and the interop boundary were never the
problem. What was slow was an algorithm that rebuilt a matrix twenty times per tile, and a
JavaScript port would have carried exactly the same bug, needed exactly the same fix, and left two
engines to keep in step. After the fix the interpreter runs a 150-tile tilted frame in about 2 ms
standing still and 9 ms while panning.

# Black tiles on the desktop

Jumping to a new place drew **nothing at all** — measured as first-frame coverage:

```
jump to Alps           0/61 tiles covered (0%)
jump to Grand Canyon   0/62 tiles covered (0%)
jump to Manhattan      0/67 tiles covered (0%)
```

Two causes, neither of them a cache being too small:

1. **The samples were clearing the cache on every jump.** Each "Go to" button called
   `ClearCache()`, discarding every texture and mesh, which guarantees an empty screen and makes
   returning to a place as slow as arriving the first time. Removed; moving the camera only needs
   a redraw.
2. **There was no fallback to fall back to.** A tile with no texture borrows a coarser ancestor,
   but coverage only ever *requested* the exact level, so on arrival there was no ancestor to
   borrow. `RasterLayer` now also requests the tile's ancestor at `CoarseCoverageLevel` (6)
   whenever nothing is resident, and `TileTextureStore` evicts coarse tiles last — a handful of
   them cover a whole screen, and losing them is what makes panning flash.

After: **100% coverage within 0.1–0.6 s** of the jump, as the first coarse tiles land.

# Turning on the spot: tiles loading over and over

Rotating is the hardest thing you can ask of a tile cache. The centre and the zoom never change,
so after one full turn the view has already seen every tile it could possibly need — a second
turn should cost nothing. It cost almost as much as the first.

Measured over three revolutions, everything switched on, the bearing moving every frame:

```
fast turn 1: 356 fetches, 331 cancelled, 0 evicted
fast turn 2: 323 fetches, 311 cancelled, 0 evicted
fast turn 3: 309 fetches, 297 cancelled, 0 evicted
```

**Nothing was being evicted. Almost everything was being cancelled.**

## Cause one: cancelling a fetch the moment its tile leaves the view

`CancelExcept` ran every frame and abandoned any in-flight fetch whose tile was not in *that*
frame's selection. That sounds thrifty and is the opposite: a fetch takes a few hundred
milliseconds — tens of frames — so while turning, nine out of ten fetches were killed before they
landed. Nothing ever reached the cache, so the next revolution started from nothing, and the one
after that.

`TileLoader.CancelGrace` (2 seconds) now has to elapse before a fetch is abandoned. A tile that
drops out of view for a moment is usually about to come back, and the waste is bounded by the
concurrency limit — a handful of tiles at most.

## Cause two, revealed by fixing the first

With fetches landing, the cache filled and the real limit appeared:

```
fast turn 1: 244 fetches,   0 cancelled, 101 evicted, cache 512/512
fast turn 2: 167 fetches,   0 cancelled, 167 evicted, cache 512/512
distinct tiles a full turn needs: 612   (cache held 512)
```

A single frame shows a wedge; a full turn sweeps the whole disc. Here that was **612 distinct
tiles against a per-frame budget of about 130** — a little under five screenfuls. A cache smaller
than the sweep evicts precisely the tiles the next part of the turn is about to ask for.

The caches are now sized from the tile budget rather than fixed: `TextureCacheSweepFactor` (5)
times the effective per-frame budget, capped by `TextureCacheSize`. On the desktop:

```
fast turn 1: 244 fetches, 0 cancelled, 0 evicted, cache 613/1024
fast turn 2:   0 fetches, 0 cancelled, 0 evicted
fast turn 3:   0 fetches, 0 cancelled, 0 evicted
```

## Preloading was not the answer

The first turn *is* the preload. Once tiles are kept rather than cancelled and evicted, every
later turn is free. Fetching the whole disc up front would make the first turn heavier and would
not improve any turn after it.

## The browser is better but not solved

The same fixes apply, and the cancellation fix matters just as much there. But a browser canvas
is wider and the sweep is proportionally larger, and the memory a full sweep would need is not
reasonable in a tab: each 256-pixel RGBA texture with mipmaps is about **350 KB**, so holding a
complete revolution for both the basemap and the overlay would be well over half a gigabyte.

Measured in the browser at 150 tiles a frame, ceilings of 640 and 448: a full turn still refetches
roughly 600 tiles. The knobs, in the order worth reaching for:

- `TileOptions.MaxGroundDistanceFactor` — how far the view reaches. The sweep grows with the
  *square* of it, so trimming 6 to 4 cuts the disc by more than half, and the distance fade
  already dims that band. This is the cheapest win.
- `TileOptions.MaxTiles` — fewer, coarser tiles per frame shrinks the sweep proportionally.
- `TextureCacheSize` / `OverlayCacheSize` — raise if the memory is affordable; 640 + 448 is
  already about 380 MB.

Panning and tilting, which is what people actually do, stay inside the ceilings. A continuous
360-degree spin in a browser does not.


## Mapsui's Skia renderer under WebAssembly (December 2026)

**Question:** can `Mapsui.Rendering.Skia` render a vector layer to a bitmap in the browser, given
that the project is pinned to SkiaSharp 4.151.2 and the package asks for 3.119.4?

**Answer: yes, on both.** Measured, not reasoned.

| | result |
|---|---|
| `net9.0` desktop | `SkiaSharp assembly 4.151.0.0`, polygon + label + symbol render to a PNG stream |
| `net10.0-browser`, published Release, served and run in Chrome | `POLYGON RENDER OK: 815 bytes in 61.7 ms`, `LABEL RENDER OK: 1877 bytes in 32.4 ms`, `RESULT=ALL-OK` |

Notes that cost time:

- `Mapsui.Rendering.Skia` 5.3.0 ships only `net8.0` and `net9.0` lib targets and pulls in
  `Svg.Skia`, `Topten.RichTextKit`, `HarfBuzzSharp`, `NetTopologySuite` and
  `SkiaSharp.NativeAssets.Linux`. It still restores and publishes for `net10.0-browser`, and the
  published `_framework` folder contains `HarfBuzzSharp.wasm`, so text has its native support.
- The renderer signature is
  `RenderToBitmapStream(viewport, layers, RenderService, pixelDensity)` — the third argument is a
  `RenderService`, not a `Viewport`.
- A WebAssembly loader shim must be
  `const runtime = await dotnet.withDiagnosticTracing(false).create(); const config = runtime.getConfig();`
  — destructuring `{ runtime, getConfig }` out of `dotnet.create()` gives `undefined`.
- Published `_framework` for the spike alone was 25 MB uncompressed.

**Not built.** The timings are per 256 px tile on the interpreter, and the tile shader's two
raster slots are both occupied. See the README for what integration would need.

## Building vector tiles (December 2026)

Probed at Manhattan (z14 4824/6157), Toronto (4579/5979) and Amsterdam (8414/5384), reading the
bodies rather than the status codes:

| source | result |
|---|---|
| `data.osmbuildings.org` anonymous tier | **403** — closed |
| OpenFreeMap, unstamped `/planet/{z}/{x}/{y}.pbf` | **200 with 0 bytes** — looks like "no buildings" |
| OpenFreeMap, stamped path from TileJSON | 200, 0.58–0.92 MB, 0.12–0.16 s |
| VersaTiles `/tiles/osm/{z}/{x}/{y}` | **404** — wrong path; `/tiles/osm-vector/{z}/{x}/{y}` works |
| VersaTiles `osm-vector` | 200, 0.43–0.68 MB, 0.94–1.09 s |

Height distributions decoded with an independent Python reader, Manhattan z14:

| | n | p25 | median | p90 | max |
|---|---|---|---|---|---|
| OpenFreeMap `render_height` | 1,537 | 25 | 60 | 170 | 444 |
| VersaTiles `height` | 4,561 | 16 | 27 | 127 | 444 |

A first look at "the first few features" showed heights of 3, 3, 3, 4, 4 and nearly sent this the
wrong way. Those were small structures; the distribution is what matters.
