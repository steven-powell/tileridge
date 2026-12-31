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
pwsh tools/scripts/publish-nuget.ps1                          # dry run: pack and list a release
pwsh tools/scripts/publish-nuget.ps1 -Push                    # publish it to nuget.org
```

**A release is one `dotnet nuget push`, not one upload per package.** It takes many paths at once,
and its `--no-symbols` flag exists because it otherwise sends each `.snupkg` to the symbol server
alongside its own `.nupkg` — so naming the symbol packages as well would upload each one twice. A
folder source has no symbol server, so that part cannot be rehearsed locally and rests on the
documentation, not on a measurement here.

`publish-nuget.ps1` wraps it for the things that cannot be undone. **A version on nuget.org can be
unlisted but never deleted and never replaced**, so the script asks the flat container which
packages already exist at `<Version>` and refuses to push a version that is wholly or partly live;
and `artifacts/nuget` accumulates **every** version ever packed, so it packs into
`artifacts/publish/<version>`, which holds one version by construction, records the commit beside
the packages, and refuses if anything else is in there. The Render packages are held back by
default on size (about 160 MB against about 1 MB). The key is read from `NUGET_API_KEY`, never as
an argument and never in a `NuGet.config`, because this repository is public.

**NuGet's own wildcard expansion needs backslashes on Windows.** Measured against a folder source,
15 packages staged: `artifacts\publish\0.3.2\*.nupkg` pushes 15, and the same path written with
forward slashes reports `File does not exist` and pushes nothing, absolute or relative. A forward
slash is fine for a literal filename — only the glob breaks — and a version in the pattern
(`*.0.3.2.nupkg`) is accepted either way. Selecting the files before the call, as the script does,
avoids the question.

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
and both copies of the shader. **A new raster layer is more than that**: `BeginFrame`, `Trim`,
the uploaded total, the budget-exhausted redraw beside it, and `TilesInFlight`. The data field
and the city lights were missing from all five. `BeginFrame` is where a pending clear is acted
on, so a layer outside it never drops a tile it has been told to drop; `TilesInFlight` is what
every settle loop in this repository waits on, so a layer outside that one has its tiles still
in the air when a view is called finished. Measured: a render check photographing 91.73% of a
half it should have painted entirely, and a live view that came out in rectangles - which
looked like the basemap having a bad day and was this. `TileRidge.Core` has no UI dependency and the engine never knows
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

## Data fields take the fifth texture, and a grid pretends to be a tile server

`DataLayers` is a list of registered fields and exactly one is drawn, through a `uData` sampler
the tile shader composites after the road overlay and before the Mapsui vector layer. That cost
the usual six changes plus the Vulkan push block from 96 to 112 bytes and its texture descriptor
set from four bindings to five. **The two new frame uniforms went in front of `PolarR` first**,
which moved the polar colour from float 34 to 36 in a run the browser indexes by hand - the
comment beside them had said "append last" since the night lights went in, and `DataOpacity` and
`DataLit` are now where it says.

**One field, not several, and that is a decision.** Two fields over the same ground are two
colours over the same pixel and the second one wins, which tells you neither. Things that are
genuinely about different subjects stack as symbols instead, through the vector layer, as deep
as you like.

**A grid of numbers is drawn by pretending to be a tile server.** `GridFieldSource` implements
`ITileByteSource` and answers with pixels rather than a PNG, behind a four-byte mark
(`TRG1`) so one decoder can take either. That is what buys the cache, the eviction, the
coarse-ancestor borrowing, the drape over terrain and the curve onto the globe without a second
way to draw anything. A tile costs 512 projections rather than 65,536, because longitude depends
only on the column and latitude only on the row.

**A field has to stop at its own edge.** `ValueGrid` holds its edge value for one post spacing
and then answers `NaN`, which a ramp draws as nothing. Holding it everywhere - which is how it
was first written, for the sound reason that a fetched field is always a shade smaller than the
tiles drawn from it - means a field fetched for one province paints the planet with that
province's western column. It painted Mount Rainier, two thousand kilometres outside the grid,
solid magenta, and took four unrelated ray-traced shadow checks down with it in the backend
comparison.

**A tile layer whose server answers differently over time cannot say so by itself**: the source
object is the same one and its tiles are still there. `MapDataLayer.Refresh()` is how the holder
says it and `Version` is what the engine watches, next to the grid's `Generation`. The weather
overlay calls it when RainViewer's frame time moves.

**Nothing of that is visible in a test of one tile.** A field is one picture cut into tiles, and
a wrong corner, a flipped row or the same extent for every tile still leaves each tile looking
like a plausible smear - it is the seams between them that come apart.
`TilesSideBySideJoinAlongTheEdgeTheyShare` builds a field that rises east and walks both seams
of three neighbouring tiles; it also checks the two are not the same picture, which is what a
stale extent would give.

**A new grid cannot reach the screen by itself.** Replacing `GridFieldSource.Grid` leaves the
layer pointing at the same source object, so nothing in the raster layer knows its tiles are now
yesterday's weather - they would be replaced only where the camera happened to move.
`Generation` moves on every replacement and `UpdateDataLayer` clears the layer when it does.

**The samples have one Mapsui map, not one per feature.** There is a single vector slot, so the
compass rose and the weather symbols each calling `SetVectorSource` meant whichever was switched
on second took the other off the screen. Both now go into `WeatherOverlay.Map`, and the slot is
filled only while something is in it: an empty Mapsui map still costs a Skia rasterisation for
every tile on screen.

**Weather is a package rather than part of the engine**, because it is the worked example of the
framework and not a feature of it. Open-Meteo gives numbers - a hundred places in one keyless
call, 50 KB, CORS `*` when an `Origin` header is present - which is what lets the field, the
icons, the figures and the arrows agree: they are the same readings. RainViewer adds radar,
whose frame path moves every ten minutes and comes from a manifest. Its `satellite.infrared`
list was empty when this was written, so cloud comes from the numbers; keyless global cloud
*imagery* does not really exist - NASA GIBS has GOES-East GeoColor for the Americas and daily
products elsewhere.

## The globe is a vertex warp, and everything else assumes a plane

`GlobeOptions` curves the tile mesh onto a sphere in the tile vertex shader. The warp itself is
small - `sin(lat) = tanh(y/R)`, `cos(lat) = 1/cosh(y/R)`, no inverse trigonometry - and is built
in the view centre's own tangent frame, so the centre stays at the origin and `GetViewMatrix` is
untouched. Three things about it are not obvious:

- **The radius is `R * UnitsPerMetre(CenterY)`, not `R`.** Mercator's scale factor at the centre
  is `sec(lat)` and the sphere's is `cos(lat)`, so the two cancel and the warp is length-preserving
  exactly at the view centre. Verified by rendering: a 90-pixel window at the centre
  cross-correlates between the flat and round frames at **dx=0, dy=0**. With a plain `R` the map
  would resize under the cursor as the morph ran.
- **The blend is driven by *ground* resolution, not projected.** `Camera.Resolution /
  UnitsPerMetre(CenterY)`. Measured in projected metres, a camera over Svalbard unrolls at 17 km
  a pixel while looking at a 1,400 km patch - and the sphere, carrying the same stretch, comes
  out eleven times too wide for the frame. That is what a first polar shot looked like.
- **The default band is 2,000 to 8,000 ground metres a pixel**, which is over a hundred times
  coarser than the 12 m/px where building tiles start. Buildings, roads, water, trees and
  shadows therefore never meet a curved vertex, and none of them needed changing. Keep it that
  way; `NothingCurvesAnywhereNearTheResolutionBuildingsAreBuiltAt` is the test that says so.

**Tile selection needs the visible cap, and the flat quad is not a superset of it.** Over London
with the whole globe in frame the quad reaches 115 degrees of longitude either side where the cap
reaches 180 - that missing 65 degrees is the straight edge that cut the planet off - while the
quad runs down to 47 degrees south where only 24 is in view. Neither contains the other, so
`TilePyramid` hulls `GetGroundPolygon` and `GetGlobeCapPolygon` together and over-selects a band
behind the limb rather than losing half the planet. `TileSelectionOptions.GlobeBlend` must be set
**before** `SelectionKey.For` is taken, and is part of that key: resolution moves the blend by
itself, but switching the globe off at a still camera does not move the resolution.

**Moving the camera is not just moving the centre.** `Drag` goes through `MoveCentreNorth`,
which holds `Resolution / UnitsPerMetre(CenterY)` while the blend is above zero. Without it a
drag from a fit at 51.5 degrees north grew the drawn disc **61%** and dropped the blend from
1.00 to 0.75 - the planet swelled and unrolled as the camera travelled. `ZoomAt` gives up its
cursor anchor on the globe for a related reason: the anchor comes from `TryScreenToPlane`, so it
is wrong once the ground is a sphere, and applying it would move `CenterY` and rescale the
planet on every wheel click.

**The camera levels itself on the globe, and there is only ever one pitch.** `MapCamera.Pitch`
stays the tilt that was asked for and nothing overwrites it; `EffectivePitch` is `Pitch` times
one minus `GlobeOptions.LevellingAt`, and every piece of geometry works from that one - the eye,
the up vector, the projection's two thresholds, the footprint, and the selection key. That is
the whole of the "remember the tilt": there is no stored copy to get out of step.

The two halves of that are each load-bearing. **Writing a reduced pitch into `Pitch` does not
work**: the sample's stats tick copies `Camera.Pitch` into the pitch slider and the slider calls
`SetPitch`, so the memory would be gone within a frame, and `TourRecorder` and the animator's
snapshot would both capture the flattened value. **Pushing a levelling factor onto the camera
once a frame does not work either**: `Drag`, `ZoomAt` and picking all run between frames, and
`ZoomAt` changes the resolution and then re-casts the cursor inside the same call. So the camera
is handed the `GlobeOptions` itself (`CurveOnto`, from the engine's constructor) and works out
`GlobeBlend` and `GlobeLevelling` from its own state at every read. A camera built on its own has
no globe, and `EffectivePitch` is then `Pitch` exactly.

**The levelling ramps in the logarithm of the resolution, and that is the whole of "gradually".**
The band is 2,000 to 8,000 ground metres a pixel and a wheel notch is 1.3 on every host, so
there are about five notches to unwind a tilt in however the ramp is shaped - which means the
shape's only job is to spread the tilt evenly over those five. Worst single notch, from a
60-degree tilt:

| ramp | worst notch | from 60 degrees |
|---|---|---|
| linear in resolution | 17.1 | 60.0 54.0 46.2 36.1 22.9 5.7 0 |
| smoothstepped in resolution | **19.4** | 60.0 58.3 51.9 39.0 19.5 1.5 0 |
| smoothstepped in log resolution | 16.8 | 60.0 54.4 40.7 23.9 8.9 0.5 0 |
| **linear in log resolution** | **11.4** | 60.0 48.6 37.3 25.9 14.6 3.2 0 |

So the obvious choice is the worst one: smoothstep's flat ends are spent inside a single notch
where nobody can see them, and it pays for them with a steeper middle. Notches are a constant
ratio, so even steps in the logarithm are even steps under the hand - 11.4 degrees on every one.
`TheTiltComesOffEvenlyAcrossTheWheel` walks real notches and refuses anything over 12.5, which
both rejected shapes fail. Easing it over a wider band than the warp was considered and
rejected separately: the tilt would start leaving while the ground was still flat, with nothing
on screen to explain why.

`CameraView` and `TourRecorder` deliberately report `Pitch`, so a saved pose round-trips, and the
compass rose - which is drawn through the vector layer and so is on screen on the globe - reads
the bearing from the same place. The bearing is **not** levelled for that reason: the drawn frame
and the reported view would then disagree about which way is north, which is worse than a rolled
planet. Turning the view handles the roll instead, below.

`Globe.LevelTheView = false` is the opt-out, and it is also the control in the render check: a
check that only looks at the levelled arm passes just as well on a renderer that has never heard
of pitch, so the Shoot block draws the same tilted camera both ways. Levelled it must match the
pitch-0 frame to under 1% of pixels with the disc inside 8 px of the frame centre; oblique, the
identical camera must move over 10% of the frame and put the disc more than 30 px off centre.
**The tilted-globe measurements further down are reached through that flag**, not by a pitch alone.

**Turning the view is a relative gesture, and on the globe it is not the bearing.** `Rotate` is
the one entry point: `Bearing +=` at blend 0, `MoveCentreEast` at blend 1, split by the blend in
between so a drag that starts on the plane and ends on the planet changes hands without a jump.
Bearing on a sphere rolls the planet about the line of sight - the pole swings away from the top
of the frame and the earth tips over rather than turning - where a change of longitude is what
spinning a globe looks like. The three hosts' rotate drags and the idle spin all route through
it; `SetBearing` stays absolute for a slider, and is labelled as one ("which compass direction
is up the screen"), so it is left to roll the planet if that is what someone asks it for.

A positive turn always carries the planet eastward past the camera, the way the earth itself
turns, and with north up - the ordinary case - that is also the way the pointer moved. Measured
on screen rather than argued, by matching a row across the middle of the disc before and after
a six-degree turn and taking the shift that fits best: 14 px at the 0.8 fit in a 900x600 frame.

**A round planet is never rolled, whatever bearing the camera arrived with**, and every
right-drag on the flat map leaves one behind, so arriving with a bearing is the ordinary case
rather than the odd one. Screen-right is east only at bearing 0, so scaling the spin by
`cos(bearing)` - to keep the surface under the pointer at every bearing - looks like the
thorough answer and is wrong twice. It leaves the planet barely able to turn through a third of
all bearings, cos being under a half from 60 to 120 degrees. And whatever is not spent on the
spin has to go somewhere, which is a roll, which **ratchets**: a positive turn only ever raises
the bearing, and the roll is strongest exactly where the spin is weakest, so 90 is not a
crossing but a slope into 180. The control that asks for this is literally labelled "Rotate the
view" and turns continuously - sixty seconds of it at eight degrees a second took the bearing
from **37 to 164.6**, which is the tipping-over the spin exists to replace. Both are pinned:
`TurningTheGlobeNeverRollsIt` at 37, 90 and 180, and `TheIdleSpinDoesNotRatchetTheBearingRound`,
each watched red against the cosine version. The tilt half of a right-drag is scaled by `1 - GlobeLevelling` in each host, or every
spin of the planet would quietly rewrite the tilt the view returns to.

**`CenterX` wraps, and that is not cosmetic.** `MoveCentreEast` brings the centre back inside
the world on every drag while the blend is above zero. On the globe a centre at 200 degrees east
draws perfectly, because tiles move to the copy nearest the camera - and then the globe goes off,
or the camera comes down to a city, and the pyramid has no tile anywhere near it, so the map is
blank. A drag round the planet in Chrome is how you reach that state in about four seconds.

**Tiles wrap at the antimeridian, and only on the globe.** `TilePyramid.NearestCopy` shifts each
extent by a whole world to the copy nearest `CenterX`, after the schema test and before the
footprint test, `Measure` and the draw rect. `GetGlobeCapPolygon` deliberately clamps y and not
x: latitude genuinely stops at 85 degrees, longitude comes round. Centred on 170 degrees east the
globe was sliced clean in half - drawn disc 170 pixels of radius against the 279 a London view
gives, 18.6% of the frame against 30.2%.

**The hull is what makes a tilted globe work, and that is luck worth knowing about.** (Reaching
a tilted globe at all now means `Globe.LevelTheView = false`; with the default the camera
straightens up and none of what follows is on screen.)
`GetGlobeCapPolygon` centres the cap on the view centre, but a pitched eye is not above the view
centre - at pitch 60 its subpoint is a couple of radii off to one side, so the cap is both too
small and in the wrong place. Nothing is missing anyway, because the flat quad at a tilt is a
long trapezoid reaching back towards the eye and covers exactly the near side the cap gives up.
If the cap is ever changed to replace the quad rather than join it, this breaks.

Measuring it needs a frame the whole disc fits inside. The obvious tilt shots use the same 0.8
fit as the plan views, which pushes the near limb off the bottom - and the near side is exactly
where a cap centred on the wrong point would come up short, so those shots cannot see the fault
they are meant to be looking for. At a 0.4 fit, where the disc is 168 pixels of radius inside a
900-pixel frame, the drawn area is **101% of a whole disc** at pitch 60 from the equator at
bearing 0 and 180, from London, and from 160 degrees east at bearing 90 - 58, 58, 28 and 64
tiles. (Over 100% because the bounding box of an antialiased edge is a shade wider than the
circle it encloses; what matters is that nothing is missing.)

**No level cap is needed at globe zoom.** Measured over London with the whole planet in frame:
`MaxLevel` 4, 5 and uncapped all select exactly **48 tiles**. Both sample buttons used to set 4
and one of them never put it back, which left a city view at level 4 afterwards. Selection is
already error-driven; leave it alone.

**Picking goes through `TryScreenToGlobe` at a full blend, and reports nothing part way.**
`PointerArgs` is the single place a pointer location is made, and it chooses by blend: 0 is the
plane, 1 is ray-sphere, and in between is `null`, because the drawn surface is a mix of the two
and there is nothing closed-form to intersect. A wrong latitude is worse than none - before this
a cursor over Mongolia reported 106 degrees west, and an application acting on `Clicked` would
have acted on it. `TryScreenToGlobe` runs the shader's own mapping backwards, so if the warp
changes it must change with it. `BuildingAt` is suppressed on the globe rather than fixed:
buildings stop at 12 metres a pixel and the morph starts at 2,000, so there is never one there.

**Every other pass stands down above zero blend**, through `GlobeBlendNow()`: the sky, the
weather, the markers, the shapes and the whole scene pass. None of them has been taught the warp,
and the alternative to skipping is a marker hanging in space beside the planet. Measured over
London: flat draws 1 marker and 24,000 instances, the globe draws 0 and 0; the sky draws at pitch
70 on the flat map and not on the globe. The sky is the one worth arguing about - a blue frame
would hide the silhouette the globe is a disc against, which is most of what makes it read as a
planet. **The Mapsui vector layer is the exception and needs no guard**: it is sampled per tile through
`uVector` in the tile shader, from `vVectorUv` built out of `aGrid`, so it is painted onto the
tile's own geometry and curves with it. Across the seam it is still right, because `RasterLayer`
requests by `TilePyramid.TryGetExtent(Source.Schema, key, ...)` - the *unshifted* extent - so
`MapsuiVectorSource` rasterises the tile's true ground and only the placement moves. That is
read from the code rather than seen in a frame; a vector feature across 180 degrees has not
actually been rendered on the globe.

`Drag` and `ZoomAt` deliberately keep the flat `ScreenToSurface` - they need an answer on every
frame of a gesture, including mid-morph where there is no honest one, and null would stop a drag
dead. `ScreenToGround` is the surface-aware one, and everything public goes through it.

**The poles are closed by the warp and painted by the shader, and neither alone is enough.**
The vertices sitting on Mercator's edge (`abs(yr) > 3.14059`, a tolerance and not a test for
equality, since yr is a float built from two values of order 1e7) are pulled onto the axis, which
turns the top row of quads into a fan. That closes the geometry and leaves the top row of texels
smeared across the cap, so the fragment shader paints over it: full strength from 86.5 degrees
inwards, feathering out to 78 -- seven degrees past Mercator's edge and well onto real imagery.
A narrower feather was tried and looked like a sticker: a basemap paints open water right up to
85, so any crisp-edged disc dropped on it reads as a second kind of hole.

`Globe.CapColour` is flat, and has to be. The first version scaled a pale ice towards the
basemap's own brightness at each pixel, so a dark basemap would not get a glaring white disc --
and that put the streaks straight back, because the brightness it was reading was the brightness
of the smear. A cap whose colour varies with what it is painting over cannot hide it.

**Colour cannot find a hole in a planet.** There is no back-face culling, so what shows through a
hole at the north pole is the INSIDE of the southern hemisphere, in ordinary map colours. An
instrument that counted background-coloured pixels enclosed by map reported *the same 120 pixels
in 58 blobs, to the same centroid*, with the fix in and with it deleted -- it was reading dark
ocean elsewhere on the planet and never saw the pole at all. The depth buffer sees it at once:
through a closed cap the nearest surface is the cap, through a hole it is the far side of the
globe. Measured at the pole against a ring 70 px out: **+0.001773 broken, -0.000024 fixed**, and
the sign matters, because the apex of a cap really is nearer than a ring around it.

**The terminator is per pixel, and the sun that draws it must not be the one the hillshade uses.**
`TerrainOptions.LightDirection()` clamps the altitude to at least one degree so the ground is
never lit from underneath; the night side of a globe is exactly where that altitude is negative,
so `TileFrameUniforms.SunGeo` is built from the unclamped angle. The sun is far enough away to be
at infinity, so one vector is its direction at every point on the earth at once, and the dot
product with a point's own geocentric normal is the sine of the sun's elevation there. That
normal comes back out of the position rather than riding down as another varying: the warp sets
`pos = n * (radius + h) - (0, 0, radius)`, so adding the radius back on the up axis leaves `n`
times a positive length -- and it is the *snapped* normal, which is what the cap needs too.

A zero-length `SunGeo` means nothing is following the sun and the frame keeps its one daylight
value. It cannot mean "the sun is straight up": that would put a terminator on the limb of every
globe ever drawn, because a point on the limb is ninety degrees from the view centre at noon as
much as at midnight. `SetDaylightForTest` zeroes it for the same reason -- a test holding the
whole frame at one value wants that value everywhere, not only at the centre.

**Measuring the terminator by colour does not work either, and for the same reason as the poles.**
At midnight the night side is nearly black and so is the space around it, so a background test
throws the night side away and averages the lit crescent that is left: 212 at noon against 174 at
midnight, which reads as a terminator that barely works while the engine's own diagnostics say
`daylight 0.000 blend 1.00`. Mask with the depth buffer instead -- anything the rasteriser wrote
is planet, however dark.

**And a mean over the whole disc is not a check, whatever it is masked with.** The view centre's
normal is (0,0,1), so a mean is dominated by the sun's UP component and barely sees the other
two: the one whole-frame daylight value this feature replaced passes it, and so does a terminator
with its east or its north sign reversed.

**Comparing two halves of one frame does not work either** -- a quarter turn east of the equinox
sun, the west half of the disc is African desert and the east half is Pacific ocean, so the
bright half is the bright half whatever the light is doing. What works is each band against
*itself* at another time: same camera, same pixels, same imagery, only the sun has moved, so
albedo cancels exactly. The two bands must then move in OPPOSITE directions, which one light
level for the whole frame cannot do and a reversed sign gets backwards. Measured:

| | | |
|---|---|---|
| east/west, twelve hours apart, equator a quarter turn east of the sun | west **x6.55** | east **x0.15** |
| north/south, June against December, midnight meridian from the equator | top **x1.93** | bottom **x0.58** |

The north-south pair has two traps of its own. Taken from 45 north the frame does not reach the
antarctic, so its southern end is dark in June and dark in December alike and the bottom read
exactly **x1.00** -- a check that could not fail in one direction. And the bands have to be cut
from the DISC, not the frame: at this framing the limb lands at about 0.31 of the frame height
rather than the 0.4 the arithmetic suggests, so bands taken as a sixth of the frame fell outside
the planet and both ends reported **zero pixels**. Shoot prints the pixel count in each band for
that reason.

All four were watched going red three ways: `day` forced to `uDaylight` (all four fail, and both
halves move together by the same x0.94), the sun vector's east component negated (the two
east-west checks fail with the ratios exactly swapped, north-south untouched), and its north
component negated (the mirror of that). Each axis is pinned independently.

### The trap this feature walked into three times

`VulkanCheck --globe` printed **VULKAN MATCHES OPENGL** three times before it meant anything:

- the `else if (!water)` chain put the camera back on Rainier while `MaxLevel = 4` stayed behind,
  so both backends drew one tile stretched over a mountainside and agreed about it perfectly;
- `engine.Camera.Height` is **zero inside `Configure`**, which runs before the first frame sizes
  the camera, so dividing by it gave an infinite resolution and two empty frames;
- and switching terrain off there silently failed the three ray-traced shadow checks further
  down, which read whatever `Configure` last left set.

Only the third announced itself. Look at `shots/vk/vk.png` before believing a pass. What finally
made the check mean something is a prediction rather than a pixel count: the limb's radius
follows from the camera alone - `height/2 * tan(asin(radius / (distance + radius))) /
tan(fov/2)` - and the drawn disc matches it to a pixel, 186 against 186.1. Forcing the Vulkan
blend to 0 then moves 94.11% of the pixels.

## Another planet is a scalar, not a second map space

`MapBody` is a name and a radius, and `engine.Body` is the whole of what makes the map be of
somewhere other than the earth. The thing that makes that possible is a decision: **map space is
the same size for every body.** A Web Mercator world is 2 pi R across whatever R is, so scaling
the map per body would move every resolution, every zoom band and the globe's own radius together
and nothing on screen would differ - the Moon would be a differently painted earth. Fixed instead,
a smaller world is the same globe with more of its own metres wrapped onto it, and what a body
changes is the single conversion between map units and real metres: `MapBody.UnitScale`, which is
`R_earth / R_body` and reaches everything through `MercatorElevation.UnitsPerMetre(y, scale)`.

**The engine and the camera go through `Camera.UnitsPerMetreAt(y)`**, so no conversion in the
frame path can be left behind on the earth when the camera moves. The scale is `1` on the earth
and the default parameter makes every untouched call read exactly as it did.

**Shapes and markers carry the scale too**, because those are how an application draws its own
things and a planetarium will. `ShapeLayer.Rebuild`, `ShapeHitTest.At`/`AllAt`/`Hits`,
`MapShape.OutlinePoints` and `MarkerLayer.GroundUnits` each take a `unitScale` that defaults to
1, and the engine passes `Body.UnitScale` at every one of its own call sites. Left out, a circle
of a given radius in metres came out 1.88 times too small on Mars with nothing to warn you.

**What is still in earth metres, and why.** The city layers - `BuildingTileLayer`, `CityScene`,
`RoadMesh`, `StreetTraffic`, `WaterMesh` - are deliberate: they come from OpenStreetMap vector
tiles, which exist for one planet, and `PlanetView.Show` turns all of them off. `CameraView` and
`CameraSimulation` are a genuine gap: a pose saved on Mars round-trips its resolution correctly
but reports `MetresPerPixel` in earth metres. Neither has a body in scope, so fixing them means
carrying one into the pose.

**There are two radii and mixing them is the fault to watch for.** Mercator's R is the earth's on
every body, because the projection is defined that way - `GlobeYr`, `GlobeInvR`, the northing
limit and `LatitudeDegrees` all keep it. The *sphere* is the body's. Three places had to change
together: the `GlobeRadius` frame uniform, `TryScreenToGlobe`'s ray target and
`GetGlobeCapPolygon`'s half-angle. `R_body * unitsPerMetre` comes out at exactly the earth's
radius in map units on every world, which is the point; `R_earth * unitsPerMetre` is 1.88 times
too wide on Mars and draws a globe the camera cannot be pulled far enough back to see. **No unit
test can see that one** - it lives in a frame uniform - so the check for it is in Shoot: the same
camera and imagery with `engine.Body` set to a body half the size must draw a disc of the same
width.


### Two ways to draw a planet, and which is which

`PlanetView` puts a body in the tile pyramid: one world, zoomable, the globe warp, the whole
engine. `BodyTexture` builds one equirectangular image and a unit sphere instead: several bodies
at once, a few hundred pixels each, no pyramid and no cache - which is what a planetarium drawing
a planet and its moons actually wants, and incidentally has **no hole at the poles**, because an
equirectangular image covers them. A gas giant needs no catalogue entry at all through that path;
it is a single picture.

`BodyTexture.UnitSphere` **repeats the seam rather than wrapping it**: the last column of
vertices is the first again with `u = 1`. A single wrapped column puts the whole map into the one
strip of triangles between `u = 1` and `u = 0`, as a thin bright line - and it is invisible in a
still of the other side.

**Cap a label list on what is on screen, not before.** `PlanetaryNames.Worth` returns largest
first and takes no limit by default, because the caller is the only thing that knows what is
visible. Capping inside it took the 28 largest in the band *anywhere on the body*, and on a close
view every one of those is over the horizon - so the frame came back with no names at all and the
table looked empty when it had hundreds of candidates. Raising the table size "fixed" nothing,
which is how a limit in the wrong place hides itself.

### Which way a body faces is an input, and the sign of it is the whole risk

`BodyView.Face` takes the sub-observer longitude and latitude and the pole's position angle, and
is three assignments: on a globe the view centre *is* the point facing the camera. The third is
`Bearing = -PolePositionAngle`, and the negation is not a slip - `Bearing` turns the **map**
clockwise where a position angle is measured anticlockwise from north on the **sky**, so the two
conventions run opposite ways. Either sign draws a plausible planet, which is why
`APositionAngleOfNinetyTurnsTheWholeBodyAnticlockwise` puts Mare Crisium on the screen and says
which side of the middle it has to be on; it was watched failing with the negation removed.

The IAU rotation elements are deliberately *not* implemented here. They are published per body,
change with every report, and whatever already knows where the planets are knows these too -
two programs each computing them is two chances to disagree quietly.

**Planetary relief works, and the scale is the caller's.** Trek's elevation layers are **8-bit
greyscale renderings with no documented minimum or maximum** - neither the WMTS capabilities nor
the catalogue record carries one, though the record does say the underlying product is `Float32`
and 2.2 GB. Decoded, one tile holds 102 distinct values over 256 pixels square, so it is a
continuous height ramp and not a shaded picture: the shape is usable and only the two ends are
missing. Inventing them gives relief that looks entirely right and is wrong by a factor nobody
can spot, so `PlanetaryTerrain.GreyscaleDecoder(min, max)` takes them from whoever is asking.
`TerrainProvider.SetSource` grew an optional decoder for this; left out it is Terrarium exactly
as before.

**Twelve bodies is the whole of what Trek publishes**, checked rather than assumed: Callisto,
Triton, Pluto, Charon, Deimos, Mimas, Tethys, Dione, Rhea and Iapetus all answer "no service",
and Jupiter and Saturn have no surface to map.

### Planetary tiles are equirectangular, and that is a tile source rather than a projection

NASA's Solar System Treks and the USGS planetary services publish simple cylindrical: linear in
longitude *and* in latitude, **two tiles across and one down at level zero**, each 180 degrees
square, 256 pixels, and the RESTful WMTS path is `{z}/{y}/{x}` - **row before column**, the
opposite way round from the XYZ tiles everything else here speaks.

`EquirectangularSource` resamples that into the Mercator pyramid. Both grids are cylindrical and
share their columns exactly, so the whole of the difference is which source row an output row
comes from - which is why this is a tile source and not a change to the engine. The alternative,
a second map space linear in latitude, would have touched the warp, the camera, the selection and
three backends.

Four things about the services, each of which fails silently:

- **The image format differs per layer** - JPEG for most photographic mosaics, PNG for others -
  and the wrong one is a 404 the loader records as a permanently absent tile.
- **A request outside a layer's grid answers 200 with a blank tile**, not 404. A maximum level
  taken from anywhere but that layer's own `WMTSCapabilities.xml` shows up as black ground.
- **The gazetteer publishes longitude 0 to 360 east.** Left as it comes every feature past the
  antimeridian lands on the far side of the world and still looks like a label.
- **The level is chosen from the output tile's latitude span, not from its level.** Mercator and
  equirectangular disagree by sec(lat), so matching levels reads the equator too coarsely and the
  high latitudes too finely. `MercatorLevelFor` is `sourceMax + 1`: a source tile is 180 degrees
  across and a Mercator one 360, so the two match one level apart.

**The reprojection must be checked against a ruler, not a photograph.** A mirrored Mars is a
perfectly plausible Mars. `ReprojectionTests` feeds it a source that paints its own longitude and
latitude into every pixel, so an output pixel can be read back and compared with the projection
directly; both axes are then flipped on purpose and the checks must go red. They were watched
doing so. The live confirmation is independent but weaker, and worth labelling as such: six
landmarks from the IAU gazetteer were used to predict their own pixel in a stitched level-2 sheet
and the imagery was then compared **by eye** - Hellas Planitia predicted at 712 px of 1024 and
read as the bright oval at about 710. Nothing measured that; the measured check is the ruler.

`EquirectangularSource` **fetches its source tiles before the pixel loop**. The first version
awaited per pixel - 65,536 awaits and dictionary lookups for one tile - where the set actually
involved is two or three each way. `OneOutputTileAsksForOnlyAHandfulOfSourceTiles` is what stops
that coming back.

**`RawTile` is the shared transport for pixels that were never an image.** It was private to
`GridFieldSource`; the reprojection needs the same thing, and `ImageTileDecoder.Decode` now
recognises the mark, so a raw tile works in the basemap slot as well as the data slot - and one
reprojection can be stacked on another.

### A screen grab of an Avalonia-on-Vulkan window comes back white

The window chrome captures correctly, other windows at the edges capture correctly, and the
client area is pure white - with the application demonstrably drawing: **245 frames presented, 0
present failures, `Unavailable` null, 80 of 80 tiles drawn.** `CopyFromScreen` and `PrintWindow`
with `PW_RENDERFULLCONTENT` give the same white, as does minimising and restoring to force a
repaint. It is the same quirk already noted for WPF here, and it says nothing whatever about the
code under test.

**It is not a second-instance problem**, which is what it looked like at first: a fresh Miami
came up white while another sample was open, and I wrote that down. Then a single instance, on
its own, with the GPU otherwise idle, did it too. The first explanation fitted three
observations and was still wrong.

**Read the frame back off the device instead.** `VulkanGlDevice.Readback` into a byte array and
encode it - `samples/TileRidge.Sample.Avalonia.Vulkan` has had a button for this all along, and
the planets sample has `TILERIDGE_SHOT` and `TILERIDGE_SWEEP` for doing it without a pointer.
The sweep walks every body and layer, settles each and writes a PNG, which is how twelve worlds
were checked when not one of them could be photographed.

What the readback cannot show is anything Avalonia draws **over** the control - the planets
sample's labels are a `Canvas` on top, so they are on screen and not in the readback.

## The demos' panel

One scrolling column of open groups, with a Presets box at the top. It was a settings window
behind a gear plus a column of collapsible expanders, and both are gone: collapsing answered the
wrong question, because what made the panel hard to use was never its length -- a scroll bar
deals with length -- but that half of it was shut at any moment and the control you wanted was
usually in a shut half.

- **`PanelGroup` exists as a type so a control can be asked which group it is in.**
  `FindLogicalAncestorOfType<PanelGroup>()` is how `SamplePanelTests` catches a control that has
  drifted under the wrong heading, which is a fault nothing else notices: every group still has a
  name and something in it. `WpfPanelGroup` is its twin, because the two toolkits' controls are
  unrelated types. `UiText` is shared, so the labels cannot drift apart.
- **A preset must not read as the person having moved each switch in turn.** Applying one sets a
  guard; every owned control's handler drops the box to Custom only when the guard is down.
  Without it, picking High sets the first switch, that switch reports a change, the box falls to
  Custom, and the remaining eight are set under a label reading Custom.
- **The table is the `Own` calls**, each written beside the `panel.Add` of the control it names,
  so a new feature is one more line rather than an edit in three places that have to agree.
- **The sun is deliberately not owned.** What time it is is something a person is choosing to
  look at, not a quality setting.
- **Not through `GpuPreset.Quality`.** High sets multisampling, anisotropy, facades and
  reflections by hand and leaves ray-traced shadows alone, because that preset still draws
  hard-edged shadow rectangles over cities.
- The WPF panel declares each group where its controls are built, so it sorts the column
  afterwards with `Reorder`; the Avalonia one declares them up front and does not need to.

**A WPF window's constructor has no SynchronizationContext.** WPF installs its
`DispatcherSynchronizationContext` when the dispatcher starts running, not when a window is
built, so `SynchronizationContext.Current` is null inside the constructor and an `await` there
resumes on the thread pool. The world-buildings switch is an async handler that awaits
OpenFreeMap's tile URL; applying a preset from the constructor ticked it, and the continuation
set a WPF property from a pool thread -- "the calling thread cannot access this object", before
the first frame. Ticking it by hand was always fine. Anything the panel does to itself at
start-up goes in `Loaded`, not in the constructor.

Separately, and not from this work: on this machine the WPF window's client area captures white
in both `CopyFromScreen` and `PrintWindow` while its title bar captures correctly, at `v0.3.3`
as much as at HEAD. Whatever that is, it is not new.

## The browser has one thread, and the frame timings cannot see it

This is where every browser performance question has ended up, so start here rather than with the
GPU.

- **A tile build is not "off the frame" in WebAssembly.** `BuildingTileLayer` starts each build
  with `Task.Run`, which on the desktop goes to the thread pool and on the web goes to the only
  thread there is. One build becomes one macrotask, uninterruptible, and nothing is drawn for the
  whole of it. Measured over New York with buildings, roads, water and trees: the frame timings
  reported **9 ms** while a long-task observer saw **over 100% of a 14-second sample inside tasks
  whose median was 579 ms** — 2 fps, with `FramePhases` reporting a healthy frame throughout.
  `FramePhases` measures what `RenderFrame` does and nothing else; a build is invisible to it.
- **So measure with `BuildingTiles.BuildStatistics`** (`BuildStats`, printed at the end of the web
  sample's status line) and a `PerformanceObserver` on `longtask`, never with the frame timings
  alone. `mean` there is what a browser frame has to wait for. The split that mattered first time:
  `road 35152ms` of a `tot 38942ms` across 61 builds — **90% of all tile-build time was roads**.
- **Roads are the expensive tile layer, by an order of magnitude.** Toggling layers while spinning,
  as cost per build rather than fps: buildings ~90 ms, water ~180 ms, roads ~650 ms.

### What the elevation sampler cost, and the shape of the fix

`TerrainProvider.SampleWithLevel` walked the pyramid from `MaxLevel` down on **every** sample,
taking `_cacheLock` and doing two dictionary operations at each level it tried. A tile build asks
for tens of thousands of samples — **80,000 for one Manhattan tile** — a few metres apart, so
almost all of them wanted the tile the one before had found. Measured at **7.8 microseconds a
sample**, which put one tile's road geometry at **576 ms** against about 20 ms on the desktop.

A remembered lookup per level (`LevelMemo`) took it to **1.44 microseconds**, the mean build from
**638 ms to 157 ms**, and spinning over New York from **2.1 to 10.5 fps**. Three things about it:

- It is **per thread**, because builds run concurrently on the desktop.
- It is **discarded whenever `_version` moves**, and every `_cache.Clear()` now bumps that version.
  Without the guard a point sampled before a finer tile arrives keeps answering from the coarse
  one, which is the fault `GroundLevels` exists to prevent.
- **A test of it that awaits is worthless.** The memory is per-thread and `await Task.Delay` hops
  threads, so the second sample starts with nothing remembered and the test passes however broken
  the invalidation is — which is exactly what the first version did. Do the whole sequence inside
  one `Task.Run` with `Thread.Sleep`.

### Measuring can cost more than what it measures

A `Stopwatch.GetTimestamp()` either side of every road's trace, emission and indexing cost
**11.4 ms of a 45 ms Manhattan build — 25%**. Per-build timestamps (five, in `BuildStats`) are
free; per-item ones are not. A `Func` wrapper to count ground samples has the same problem: it puts
a delegate hop in front of the thing being optimised. Count inside a closure that already exists —
`RoadMesh.GroundSamples` does.

### Where a road build's time goes, with the sampler out of the picture

Measured on the desktop against real tiles with a sampler that returns a constant, median of
fifteen: **Manhattan's 2,356 roads cost 24 ms, of which emission is 57%, the coverage indexes 32%
and tracing 10%.** So after the memo the sampler is no longer the road build's problem; `Emit`,
`EmitClear`, `AsphaltIndex` and `PavedMask` are, and those are untouched. The browser's ~116 ms
for the same work is about the ordinary WebAssembly-to-native ratio, not an anomaly on top of it.

**Replacing `MeshBuilder`'s `List<float>` with a hand-grown array and a span write was tried and
reverted**: median of fifteen, Manhattan 24.15 ms before and 26.88 after, Amsterdam 16.25 and
13.47. `Array.Resize` copies the whole buffer as it doubles, and `List<float>.Add` is a well
optimised path. Do not try it again without a measurement that says otherwise.

## The scene pass crosses once per tile

`RenderFrame` raises a scene pass for **every** building tile mesh, road surface, patch of water
and kind of tree, because the tile's anchor is a *frame* uniform — 138 crossings and 296 draws a
frame over New York. Three things follow:

- **`tileridge-webgl.js` caches what a run of consecutive scene passes shares**: the program, the
  draw state, the lights, the palette, and every frame uniform whose own floats did not move. The
  cache is dropped by `beginFrame`, `drawTiles`, `drawSky`, `drawWeather` and anything that sets
  the lights or the palette, so no assumption outlives the stretch it is known to hold for. Taking
  it out again reads as **1.2 ms a frame inside JavaScript against 0.5**.
- **A vertex array per mesh-and-instance-buffer pair**, held on the mesh and stamped with the
  buffer's generation from `epochs`, because handle slots are reused. Before this, 4,353 of the
  frame's ~9,000 GL calls were re-pointing the same nine attributes.
- **Do not memoise `Camera.GetViewProjection`**, although all eleven call sites ask for the same
  matrix with the same argument. It was tried: 138 passes cost **16.6 microseconds a frame built
  every time against 1.8 remembered**, on the desktop, which is 15 microseconds of an 8 ms frame.
  Against that, the camera is written from the UI thread and read from Avalonia's render thread —
  `BuildingAt` reaches it through `CameraGeometry` on a pointer event — so a cache pairing one
  thread's inputs with the other's matrix would stick on a settled view, which is a far worse
  failure than the saving is worth.

What is left in the scene pass is mostly not the GL calls: with the cache in place, **0.5 ms of a
frame is inside JavaScript and 0.2 ms is managed work between the passes**. Collapsing the
crossings further needs the anchor moved out of the frame uniforms and into the instance data,
which is a vertex-layout change on three backends.

## Both web heads need `RunAOTCompilation`, and only on publish

`RunAOTCompilation` is honoured by `dotnet publish` and **silently ignored by `dotnet build`**, and
the dev-server launchers build. Measured over New York, spinning: **15.9 ms a frame interpreted
against 4.6 ms compiled, with drawing at 0.2 ms either way.** `Demo	ileridge_web_fast.cmd`
publishes and serves it; the ordinary launcher is for iterating on code, not for judging speed.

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
