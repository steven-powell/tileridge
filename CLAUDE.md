# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

TileRidge is a 3D map renderer: Mapsui's map model and BruTile's tile sources, drawn with
terrain, buildings, trees and weather through OpenGL, Vulkan or WebGL2, hosted in Avalonia, WPF
or the browser. MIT, published at https://github.com/steven-powell/tileridge.

**`README.md` is the API documentation** and is kept current — ~1000 lines covering every public
feature with worked snippets, plus the architecture tree and the requirements. Read the relevant
section there before adding to a feature; do not restate it here.

This file covers what the README deliberately leaves out: the commands, the invariants that span
several files, and the traps that have actually cost time.

## Commands

```bash
dotnet build TileRidge.sln -c Release                         # 0 warnings is the standing bar
dotnet test TileRidge.sln
dotnet run --project tools/TileRidge.Shoot -- shots           # offscreen render checks
dotnet run --project tools/TileRidge.VulkanCheck -c Release -- shots/vk --validate
dotnet pack TileRidge.sln -c Release -o artifacts/nuget
```

A single test, verified on both test projects (one is xunit, one xunit.v3; the syntax is the same):

```bash
dotnet test tests/TileRidge.Core.Tests -c Release --filter "FullyQualifiedName~ThePartOfTheName"
```

Notes that have each caused a wasted run:

- **`VulkanCheck` takes the output directory as `args[0]`.** Flags first and it treats `--sky` as
  a path, then crashes at the end reporting phantom leaked objects. Directory first, always.
- **`VulkanCheck` needs `VK_LAYER_KHRONOS_validation`** from the Vulkan SDK
  (`C:\VulkanSDK\...\Bin`). Running the Vulkan renderer itself needs only a driver.
- **`VulkanCheck` does not create its output directory.** It runs the whole comparison, then
  throws `DirectoryNotFoundException` saving the last frame and reports the same phantom leaks.
  `mkdir` it first.
- **The solution build needs the .NET 10 SDK and `wasm-tools`**, because the two web heads target
  `net10.0-browser`. Without them those projects fail to restore and the whole solution build
  stops. The libraries and desktop samples build on .NET 9 alone.
- `dotnet build-server shutdown` before renaming or deleting anything under `bin`/`obj`; the build
  servers hold locks.
- **`engine.ClearCache()` does not clear the building tiles.** It drops the raster layers and the
  terrain; `engine.BuildingTiles.Clear()` drops the buildings, trees and roads. A before/after
  comparison written with only the first measures two identical sets of tiles and reads 0.00%.

## The one architectural invariant

`Gl/IGlDevice.cs` is the entire GPU surface, and it is **implemented three times**:

| | file | shader language |
|---|---|---|
| desktop GL 3.3 | `src/TileRidge.Core/Gl/SilkGlDevice.cs` | GLSL from `Rendering/*Shaders.cs` |
| Vulkan | `src/TileRidge.Vulkan/VulkanGlDevice.cs` | GLSL files → SPIR-V |
| WebGL2 | `src/TileRidge.Web/WebGlDevice.cs` | the same GLSL, GLES profile |

**Adding anything that reaches the GPU is six changes, not one**: the interface, three devices,
and both copies of the shader. `TileRidge.Core` has no UI dependency and the engine never knows
which device it has — keep it that way.

`tools/TileRidge.VulkanCheck` is the oracle that keeps the backends honest: it renders the same
frame through Vulkan and OpenGL and diffs the pixels. Run it with the feature flag for whatever
you changed (`--scene --markers --shapes --sky`), and make sure the flag turns the feature on for
**both** sides — turning it on in the Vulkan section alone reads as a ~55% pixel difference that
is nothing but the feature being absent from the control.

## Shaders

- **Shader bodies must not carry `#version`.** `ShaderProgram` prepends `GlCapabilities.ShaderHeader`
  (`#version 330 core` desktop, `#version 300 es` + precision lines for GLES). A body with its own
  version line fails to compile at startup.
- **Vulkan shaders are files and must be recompiled**: `src/TileRidge.Vulkan/Shaders/compile.cmd`,
  run from PowerShell as `cmd /c ".\compile.cmd"`. The `.spv` output is committed.
- **`sky.glsl` is generated** from `SkyShaders.Common` by `tools/scripts/sync-sky-glsl.py`. The sky
  pass and the reflection on glass share that one function and are never on screen together, so a
  test asserts the two copies are the same text. Edit the C# and regenerate; never the `.glsl`.
- **The Vulkan push block is exactly 128 bytes**, the guaranteed limit, and full. Frame-wide
  additions go in the `ScenePalette` UBO (`set 0, binding 2`), shared by the tile and scene
  pipelines. A shader may declare a *prefix* of that block.
- Vulkan uses a negative-height viewport, so NDC Y already matches GL — no manual flip.

## Uniform plumbing to the web

`SceneFrameUniforms` crosses to JavaScript as a **flat run of floats indexed by hand** in
`tileridge-webgl.js`. Nothing ties the indices to the struct, so:

- **Append new fields last.** Inserting one silently shifts every index after it; a field that
  reads as zero turns the map black with no error anywhere.
- `WebUniformLayoutTests` pins the indices by *searching for a marker value*, never by counting.
  Add a case there for any field you add.

## Drawing something new on the ground

- **The scene shader takes its colour from the instance when the per-vertex style is zero.**
  `vColor = mix(iColor.rgb, uStylePalette[style], uStyleColouring * step(0.5, float(style)))`.
  So an arbitrary colour needs no palette entry and no shader change — one mesh per colour, each
  drawn as a single instance. The palette has eight entries and is for buildings; do not widen it.
- **Draw it with `BaseShadeMetres: 0`.** That term darkens a surface towards the foot of its own
  object, and a ground-hugging surface is all foot, so leaving it on paints the thing black. It
  also, not by accident, keeps the draw out of the ray-traced occluder set: `CollectBuildingOccluder`
  takes a nonzero base shade as its definition of a building.
- **`MeshBuilder.AddTriangle` takes the normal from the winding.** Counter-clockwise seen from
  above is the winding whose normal points at the sky; the other way round is not merely culled by
  the scene pass, it is lit from underneath.
- **Ground travels per vertex, in its own channel** — the overload of `AddTriangle` that takes a
  ground height for each vertex. Folding it into z instead leaves the thing at its true elevation
  while the exaggeration slider grows the hill past it.
- **x, y and z are map units; what the ground channel holds depends on the draw.** Every ground
  draw passes `UnitsPerMetre: 1`, so the shader leaves the position alone — `world = uAnchor +
  iPos.xy`, `r.z * 1` — and widths, thicknesses and lifts all need `* unitsPerMetre`. The ground
  term is the one that varies, because `GroundUnitsPerMetre` is not the same thing in every
  block of `RenderFrame`:

  | draw | `GroundUnitsPerMetre` | so the ground channel is |
  |---|---|---|
  | buildings, trees, roads | `UnitsPerMetre(lat) * exaggeration` | **metres** |
  | shapes, markers | `exaggeration` alone | **map units** |

  Both are self-consistent; there is no "right" one to standardise on without touching a shader.
  What is fatal is mixing them. `RoadMesh` pre-multiplied the stretch like a shape and was drawn
  like a building, which puts the road at `elevation * stretch²`: two centimetres over Miami,
  41 m over Oshawa, 620 m over Calgary. **Check which block draws your geometry before you write
  the ground value**, and note that every road unit test sits on a tile at the equator, where
  `unitsPerMetre` is 1.00000005 and the error is exactly nothing — so **any test of an elevation
  needs a high-latitude fixture**, or it cannot see this class of fault at all.
- **A ground tile is re-baked when the elevation under it gets finer, not only when more of it
  arrives.** `ProbeGround` sums the elevation *level* across a grid of sixteen points, counting
  -1 where there is none, so the sum rises both when more of the tile resolves and when what has
  resolved gets finer; `Resident.GroundLevels` is the last sum and a rise is what triggers a
  rebuild. Until December 2026 it counted points instead, so a tile that resolved entirely
  against a coarse elevation tile was declared finished and kept that tile's idea of the ground
  under a terrain mesh which does upgrade — `_heights.HasAtLeast` compares levels. Measured over
  Lombard Street: arriving with terrain and roads switched on together drew 132,593 road pixels
  against 66,004 for the identical view rebuilt, a ratio of 2.01, and now 1.13 against a control.
  Two consequences worth knowing:
  - The rebuild material (`Footprints`, `Sites`, `Styles`, `Plants`, `RoadLines`, `RoadAreas`) is
    now held while the ground could still change, not only while some of it is missing, and let
    go once every probe point is at `GroundFinestLevel`. About 0.5 MB for the densest tile there
    is — Amsterdam's 3,613 footprints and 24,741 ring vertices — so about 24 MB at the 48-tile
    capacity.
  - `TerrainProvider.FinestLevelAt` reports which level an answer came from, and
    `SampleHeightMetres` shares its walk of the pyramid, so the height and the level cannot
    disagree about which tile they read.
- **A flat surface drawn on the ground gets no facade pass, and so no reflection.** The gate is
  `uFacadeDetail > 0 && uBaseShadeMetres > 0`, and every ground draw passes `BaseShadeMetres: 0`
  for the reason above — so `glass` stays zero and the reflection block never runs. Water works
  round this with a sixth `FacadeVariant`, read from the per-vertex style channel, which sets
  `glass` itself outside that block. **A per-draw flag has nowhere to go**: the Vulkan push block
  is full. If you add a seventh variant, bound every `step()` that tests `vVariant` from *both*
  sides — `mast` was `step(4.5, vVariant)` with no upper bound and silently made water a
  concrete shaft, which is the same trap the comment beside it already warned about.
- **`SceneDrawRecord.Translucent` exists and does what it says**: depth read, not written. Use it
  rather than inventing a blend path. Water is drawn with it so that at a steep angle the
  basemap's own painting of the same water shows through rather than being covered.
- **`VectorTileReader.ReadRings` drops holes unless you ask for them.** `keepHoles: true` is what
  the area layers (greenery, water) pass; buildings deliberately do not, because a filled
  courtyard is a far smaller error than a wall built along the inside of one. Until December 2026
  it dropped them unconditionally, so `TileGreen.Holes` was empty on every tile ever read and the
  tree scatter's three separate hole tests had never once had anything to test.
- **A road's layer tag decides what cuts what.** `AsphaltIndex` and `PavedMask` are keyed by
  layer, because a bridge and the road beneath it cross on the map and nowhere in reality. Until
  December 2026 both were layer-blind, which took the kerbs off an overpass for the whole width of
  the road under it. Measuring that needs **square metres, not triangles**: a gap splits one run of
  pavement into two and moves the triangle count by two against three thousand, so the same change
  reads as nothing. 1,632 m² at the Oshawa interchange, four triangles.
- **A bridge deck cannot be built from one tile, and was measured before being attempted.** The
  clearance a chord deck between a span's own endpoints would need, sampled every 5 m (vertex-only
  sampling reports 0.00 for every two-point span by construction, which is most overpasses):
  Thickson Road over the 401 **0.00-1.28 m**, the Oshawa 401 interchange **0.00-2.72 m**, the
  Golden Gate **36-44 m**, the Lions Gate **43-47 m**. So the 30 m terrarium DEM cannot see a road
  overpass at all - it averages the deck and the road under it - and the whole of the gain is at
  long water crossings. Those are cut at tile seams: a per-tile rule interpolating to the highest
  abutment of a bridge's connected component gives the Golden Gate about 55 m in the south tile
  against 35-47 m in the north one, which is a step of 8-20 m in mid-air over water, and the
  overlap strip both tiles draw depends on `ReadRoads` keeping buffer features at "an identical
  height". Doing it properly needs either the z11 ancestor tile (which does carry the span whole,
  with both abutments) or assembly across neighbours, plus retaining `RoadLines` past
  `GroundIsFinal`, a seam test in tile units (the buffer is 30.2 m at that latitude, so a 30 m
  world-space test misses every Golden Gate end), side faces on the deck, and traffic reading the
  same deck height. That is a session, for two or three famous bridges.
- **Picking a building is a ray against prisms, not a footprint test on the ground point.** The two
  agree only in plan view. `BuildingPickTile` is built in the same loop that writes the vertices,
  from the same ring, ground and heights — and deliberately not from `Resident.Footprints`, which
  is let go at `GroundIsFinal`: a pick reading those passes every test, where there is no terrain
  and so no tile is ever final, and returns null in the application. `PickTiles` publishes an
  immutable array because the resident set belongs to the render thread on the Avalonia OpenGL
  control while pointer events arrive on the UI thread, and nothing single-threaded can show that.
- **A raster overlay cannot be sharper than the basemap.** Every raster layer is looked up by the
  basemap's tile keys, so at the deepest published level a texel is about 0.3 projected metres. At
  a close camera that is ten screen pixels, and nothing finer than a kerb can be drawn as raster.
  Run that arithmetic before choosing between a `MapsuiVectorSource`-style rasteriser and geometry.

## Camera conventions, measured not assumed

- **`Bearing` is not the direction the camera faces — it is the negative of it.** It rotates the
  *map* clockwise (matching Mapsui's `Viewport.Rotation`), which turns the *view* anticlockwise.
  Measured: bearing 0 → view faces north, bearing 90 → view faces **west**, bearing 270 → east.
- **`Pitch` is tilt from straight down**, not from the horizon. 0 is plan view.
- **An imported model faces north at yaw 0**, because the glTF specification puts the front of an
  asset at +Z and `ModelImport.Upright` relabels that to north. This was 180 degrees out until
  December 2026, and nothing caught it: the only model in the tests was a pyramid, which looks
  the same whichever way it is turned. A model that still comes in backwards is authored to the
  glTF 1.0 convention of -Z forward; `ModelFit.YawDegrees = 180` turns it.
- **Where the camera's eye is** follows from `Resolution` and `Pitch`, and is not obvious:
  `Resolution` is the scale at the point the camera looks at, and the eye sits behind that point
  by `(heightPx / 2 * Resolution) / tan(FieldOfView / 2)`, at `that * cos(Pitch)` above the
  ground. At 0.08 m/px and 70 degrees on a 1147-pixel window that is 111 m back and 38 m up, so a
  "close" resolution can still be a helicopter. To put the eye near something, look at a point
  ahead of it.
- **`Resolution` is *projected* metres per pixel**, not ground metres. Web Mercator inflates by
  `MercatorElevation.UnitsPerMetre(y)` = `cosh(y/R)` — at latitude 52 one ground metre is ~1.64 map
  units. Anything in real-world metres must be divided by that factor.
- The horizon enters frame at `90 - FieldOfView/2`, so 67.5 degrees at the default 45 degree lens.
  `MaxPitch` defaults to 60 — below the horizon — and `PitchCeiling` is 85.

## Skinned models

- **glTF matrices multiply the other way round here.** glTF is column-major for column vectors;
  `System.Numerics.Matrix4x4` is row-major for row vectors, which makes it the transpose. Reading
  glTF's sixteen floats straight into the constructor gives the right matrix *and* reverses every
  product, so the specification's `M B` is written `B * M`. Every multiplication in `GltfRig` is
  backwards from the spec on purpose.
- **A skinned primitive ignores the transform of the node holding it.** The unskinned path bakes
  that transform into the vertices; doing it for a skinned one applies it twice, since the joints
  already carry it.
- **Skinning is baked at import**, not done on the GPU: `ModelAnimation.Load` poses a clip into a
  ring of ordinary `ModelMesh`, and `InstanceLayer.AddAnimated` keeps one instance set per pose
  and sorts copies between them. Nothing about the vertex layout, the shaders or the devices
  changes, which is why it works on all three backends at once.
- **Check a skin from above as well as below.** A wrong matrix does not make a slightly odd
  figure, it throws vertices across the map — and that satisfies any check that merely asks
  whether the frame changed. Bound the posed silhouette.

## Conventions

- **Every blob is CRLF** (`.gitattributes`). `sed` and Git Bash's `python3` write LF and turn a
  twenty-line change into a whole-file diff. Edit by reading bytes, `.replace('\r\n','\n')`,
  editing, then writing back `.replace('\n','\r\n')`. Bash heredocs need the same treatment.
- **The codebase documents in prose.** Types and interesting members carry XML comments that
  explain *why*; routine members do not. `CS1591`/`CS1573`/`CS1587` are off for that reason, so a
  genuinely broken comment still warns. Match the register — the comments explain decisions and
  record measurements, they do not narrate the code.
- Version lives once, in the root `Directory.Build.props`. Nothing is packable unless it opts in.

## Working on Windows from the Bash tool

- **A `/tmp/...` or `/c/...` path written *inside* Python or Node source is not translated.** Use
  `C:/...` or pass the path as an argument. (`/tmp` here is `C:\Users\steve\AppData\Local\Temp`.)
- **`grep ... && dotnet build ...` short-circuits when the grep legitimately finds nothing**, so
  the build silently never runs. Use `;` between them.

## Verifying a rendering change

This is the part that matters most in this repository, because it is where the time has gone.

**A passing render check proves nothing until it has been seen to fail.** Break the feature on
purpose, watch the check go red, then restore. Checks here have passed with the feature deleted
more than once:

- A sun-direction check measured the whole frame, and the terrain's own hillshading moves with the
  sun — it reported a confident result about a sky that ignored the sun completely.
- A roof check measured "the frame changed", and what had changed was the city *disappearing*
  during a rebuild.
- A tree check asserted "no trees near Rainier" and read 23,248 — which turned out to be genuine
  forest on the lower slopes. The check was wrong, not the code.
- All seven road render checks counted pixels, and a road floating uniformly over its own
  hillside draws the same pixels from above as one lying on it. None of them compared a *drawn*
  road with the *drawn* terrain, which is what finally caught it: read the depth buffer with the
  feature off and on, unproject both, and the gap is in metres.

So: measure the narrowest band that can only change for the reason you claim; assert that the
thing you are measuring against is actually on screen (a check that passes on a blank frame is
worthless); and let the view settle, including outstanding fetches, before comparing two frames.

`tools/TileRidge.Shoot` writes its PNGs so a change can be reviewed as images, not just as a
number. Look at them.
