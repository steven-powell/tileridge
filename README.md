# TileRidge

A 3D map renderer built on [Mapsui](https://github.com/Mapsui/Mapsui)'s map model and
[BruTile](https://github.com/BruTile/BruTile)'s tile sources: a classic 2D map, or the same map
tilted, over real terrain, with 3D buildings on it.

One engine draws through three backends — **OpenGL**, **Vulkan** and **WebGL2** — and runs in
**Avalonia**, **WPF**, the **browser** (Avalonia on WebAssembly, or a plain canvas you can drop
into an ASP.NET page), and headlessly, as a console renderer that writes video frames.

![2D, tilted and oblique views of the same map](docs/perspectives.png)

## Packages

| Package | What it is |
|---|---|
| `TileRidge.Core` | The engine: camera, tiles, terrain, hillshading, 3D buildings, traffic, markers, shapes. OpenGL; no UI framework. |
| `TileRidge.Avalonia` | An Avalonia control, drawing with OpenGL. |
| `TileRidge.Wpf` | A WPF control, drawing with OpenGL through GLWpfControl. |
| `TileRidge.Vulkan` | The Vulkan backend, and ray-traced shadows where the card has `VK_KHR_ray_query`. |
| `TileRidge.Avalonia.Vulkan` | An Avalonia control drawing with Vulkan. |
| `TileRidge.Web` | A WebGL2 control for WebAssembly. Ships its JavaScript as static web assets, so a host page finds it at `_content/TileRidge.Web/`. |
| `TileRidge.Weather` | Real weather as data fields: cloud, temperature, precipitation and wind, from Open-Meteo and RainViewer. |
| `TileRidge.Planets` | Other worlds: the Moon, Mars, Mercury, Venus, Io, Europa, Ganymede, Titan, Enceladus, Ceres, Vesta and Phobos, with named features from the IAU gazetteer. |
| `TileRidge.Render` | The headless renderer, as a .NET tool. Needs the .NET 10 SDK to install. |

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

Both controls are thin shells: everything lives in `TileRidgeEngine`, reachable as `map.Engine`,
so every host behaves the same.

Drag to pan, wheel to zoom at the cursor, right-drag to tilt and rotate. The controls handle no
keyboard shortcuts, so they never fight a text box or focus traversal in your own UI.

### Using a Mapsui map you already have

TileRidge keeps Mapsui as the **model and tile pipeline** — `Map`, `TileLayer`, projections,
`MPoint`/`MRect`, BruTile schemas and sources — and supplies its own camera and GPU renderer.
2D is not a separate path: it is `Pitch = 0`, held to Mapsui's own `ScreenToWorld` and
`WorldToScreen` to sub-pixel tolerance by unit tests.

```csharp
var source = existingMapsuiMap.FindTileSource();          // first TileLayer in the map
var esri   = KnownTileSources.Create(KnownTileSource.EsriWorldTopo).ToByteSource();
```

## Mapsui vector layers

![A Mapsui polygon and label, draped on a tilted map](docs/vector-layers.png)

A `TileLayer` is raster and goes down the ordinary path. Everything else in a Mapsui map —
geometry, labels, symbols — is styled by Mapsui's own renderers, so Mapsui draws those into tiles
and they are composited over the basemap:

```csharp
engine.SetVectorSource(new MapsuiVectorSource(existingMapsuiMap));
engine.VectorOpacity = 0.9f;
engine.RefreshVectorLayer();   // after the geometry, the styles or the layer list change
```

It takes a slot of its own, so a map can show the road overlay and these at once. Tiles are
cached, evicted and draped on the terrain exactly as the basemap's are, which also means they are
flat: a label leans towards the horizon rather than facing the camera.

### A compass rose

```csharp
var compass = new CompassRoseLayer(engine);                 // keeps itself over the view
engine.SetVectorSource(new MapsuiVectorSource(compass.Map));
```

Painted on the ground, so it turns with the bearing and leans with the pitch and its north arrow
keeps pointing north. `CompassRose.For(camera)` gives the bare features for a layer of your own.

`existingMapsuiMap.UnsupportedLayers()` lists the layers this draws — the ones that would
otherwise be lost. A tile the source finds nothing in is remembered as empty and never rendered
again, which is what makes a mostly empty layer cheap and why a change needs
`RefreshVectorLayer()`.

## Holding the map to one place

A map that is about Toronto should stay in Toronto. Give the control a rectangle and it does:

```csharp
map.MapBounds = MapBounds.Around(-79.3832, 43.6532, 30);      // 30 km square around a point
map.MapBounds = new MapBounds(-79.64, 43.58, -79.12, 43.86);  // or west, south, east, north
map.MapBounds = null;                                          // the whole world again, the default
```

The view cannot be panned or zoomed to look outside it, and no tile outside it is fetched, so
past the edge is background rather than more map. Two things worth knowing: what is held inside
is the view as it would be face-on, so at a tilt the ground runs towards the horizon and some of
it lies beyond the edge; and a tile straddling the boundary is kept whole rather than leaving a
gap, so the drawn map reaches up to a tenth of the rectangle past the line you asked for. For a
city that is a street or two. For a single site, pick the rectangle generously.

The samples take it on the command line:

```
tileridge_avalonia.cmd --bounds -79.3832,43.6532,30
```

## Perspectives

`MapPerspective` presets: `TopDown2D` (orthographic), `TopDownPerspective`, `Tilted30`,
`Tilted45`, `Tilted60`. Transitions are eased by `CameraAnimator`, with zoom interpolated
geometrically and bearing turning the short way round.

Pitch is continuous — `engine.SetPitch(37.5)` — and clamped to `Camera.MaxPitch`, 60 by default
and 85 at the ceiling. The horizon enters the frame at `90 - FieldOfView / 2`, so raising the cap
means part of the view is sky: see [Sky](#sky).

A drag in the band just below the horizon is refused rather than followed, because the ray there
is so nearly parallel to the ground that the point it lands on is meaningless;
`engine.MaxDragLeverage` sets where that band starts.

## The globe

Zoom far enough out and the ground curves onto a sphere. Off by default:

```csharp
engine.Globe.Enabled = true;
engine.Globe.StartResolution = 2000;   // ground metres a pixel: flat at this and closer
engine.Globe.FullResolution  = 8000;   // a full sphere at this and further
```

Between the two the plane and the sphere are mixed, so the horizon rolls over rather than
snapping, and the middle of the view stays put while it does.

The resolutions are **ground** metres a pixel, not projected — `Camera.Resolution` divided by
`MercatorElevation.UnitsPerMetre(Camera.CenterY)`. To frame the planet:

```csharp
var radius = 6378137.0 * MercatorElevation.UnitsPerMetre(engine.Camera.CenterY);
engine.Camera.Resolution = 2 * radius / (engine.Camera.Height * 0.8);
engine.Camera.Projection = ProjectionMode.Perspective;
```

### The camera levels itself, and keeps the tilt

A tilted camera over a sphere puts the planet off to one side of the frame with its near limb
cut off, so the camera straightens up as the ground rolls up and the earth sits in the middle of
the frame. It unwinds evenly across the five or so wheel notches the warp itself runs over -
about eleven degrees of a sixty-degree tilt a notch - and it is given up rather than thrown
away: `Camera.Pitch` keeps what was
asked for the whole time, and the view returns to it on the way back in.

```csharp
engine.SetPitch(55);
// zoomed out to the globe
engine.Camera.Pitch;            // 55, the tilt the view will return to
engine.Camera.EffectivePitch;   // 0, the tilt the frame is drawn with
engine.Camera.GlobeLevelling;   // 1, how much of the tilt the globe has taken
engine.Globe.LevelTheView = false;   // to look at a deliberately oblique planet
```

Read `Pitch` for a slider, a saved pose or a recorded tour; `EffectivePitch` is what the eye, the
view matrix and tile selection work from.

### Turning the view turns the planet

The bearing is the wrong axis on a globe — it rolls the planet about the line of sight, tipping
the pole away from the top of the frame. `Rotate` is the relative turn, and on the globe it spins
the planet on its own axis instead: the meridian under the camera moves and a different face
comes round.

```csharp
engine.Rotate(deltaDegrees);    // bearing on the flat map, longitude on the globe
engine.SpinDegreesPerSecond = 8;  // the idle spin goes the same way
```

Route a rotate drag and a pinch-rotate through it; the hosts already do. Across the morph the two
are mixed by the blend, so a drag that starts on the plane and ends on the planet changes hands
without a jump. A round planet is never rolled, whatever bearing the camera arrived with: a
positive turn always carries it eastward past the camera, the way the earth turns, and with
north up that is also the way the pointer moved. `SetBearing` stays an absolute bearing for
anyone who wants one.

Dragging works across the whole planet, antimeridian included, and holds the globe the size it
was as the camera travels north. Wheel zoom goes about the centre of the view rather than the
cursor. Pointer events pick against the sphere, so `e.Ground` and `e.GroundLonLat` are the point
under the cursor and are null over empty space:

```csharp
engine.Clicked += e =>
{
    if (e.GroundLonLat is not { } at) return;   // the cursor was off the limb
    Console.WriteLine($"{at.Lat:F2}, {at.Lon:F2}");
};
```

The Mapsui vector layer is sampled per tile, so it curves with the ground. Markers, shapes, the
sky, the weather and the scene layers are drawn against the plane, so on the globe they stand
down rather than float beside it, and come back as you zoom in.

`Projection = Orthographic` gives the view from infinity: a full hemisphere rather than the 38
percent a 45-degree lens can see.

Web Mercator stops at 85.051 degrees, so the sphere it builds would be open at both ends. The
caps are closed and painted:

```csharp
engine.Globe.CapColour = (0.66f, 0.73f, 0.81f);   // pale ice, the default
```

### Day and night

Follow the sun and the globe gets a terminator: the lit side, the dark side and the dusk between
them, worked out per pixel from where the sun is and where that pixel is on the earth.

```csharp
engine.Sun.Enabled = true;
engine.Sun.TimeScale = 64;        // 64 simulated seconds a second
```

### City lights

```csharp
engine.SetNightLightsSource(Basemaps.NasaBlackMarble(userAgent));
engine.NightLightsOpacity = 1f;
```

NASA's Black Marble, drawn where the sun has set, on the globe and on the flat map alike. It
fades out as you zoom past what the source can resolve. Show
`Basemaps.NasaBlackMarbleAttribution` wherever it is drawn.

## Fields of data over the map

A data layer is a value everywhere over the ground, drawn as colour: cloud, temperature, a trade
figure, income by county. Register as many as you like and show one.

```csharp
engine.DataLayers.Add(MapDataLayer.FromGrid("Income", ColourRamp.Temperature, grid));
engine.DataLayers.Show("Income");
```

Two ways to build one, and they are the same thing underneath.

**From numbers.** A `ValueGrid` is a rectangle of readings over longitude and latitude; a
`ColourRamp` says what a number looks like. The engine renders them into tiles, so the field
gets the cache, the drape over terrain and the curve onto the globe for nothing.

```csharp
var grid = new ValueGrid(west: -100, south: 30, stepLon: 2, stepLat: 2,
                         columns: 40, rows: 20, values: readings);
var ramp = new ColourRamp((0, 0.2f, 0.4f, 0.9f, 0.5f),      // value, r, g, b, a
                          (100, 0.9f, 0.2f, 0.2f, 0.7f));
var layer = MapDataLayer.FromGrid("Something", ramp, grid);
layer.MinResolution = 400;          // ground metres a pixel: not drawn closer in than this
layer.Lit = false;                  // a reading, so it keeps its colours after dark
layer.Attribution = "Whoever the numbers belong to";
```

Replacing `layer.GridSource.Grid` and calling `engine.DataLayers.Invalidate()` redraws the
field, which is how a forecast refreshes: the tiles already drawn were made from the old
numbers, and nothing else can tell.

**From tiles.** Anything that implements `ITileByteSource` - somebody's radar server, a
choropleth you have already rendered:

```csharp
engine.DataLayers.Add(MapDataLayer.FromTiles("Radar", source));
```

A field stops at its own edge: the edge value holds for one post spacing beyond the grid, so the
border is not ragged, and past that a sample is nothing and the map shows through. So a field
fetched for one province does not paint the planet with that province's western column.

For tiles that change under you - radar moves on every scan - call `layer.Refresh()`, and the
engine fetches them again.

Alpha is part of the ramp, not a separate opacity, because the useful fields fade out at one
end: clear sky has to let the map through. `Lit` decides whether the field is part of the world
- cloud, which goes dark when the ground does - or a reading drawn over it, which means what its
legend says at any hour. `MinResolution` and `MaxResolution` are the band it is drawn in.

Symbols go through [the Mapsui vector layer](#mapsui-vector-layers) rather than anything of this
engine's own, so icons, figures and arrows drape over terrain and curve onto the globe on all
three backends with no drawing code at all. There is one vector slot: put everything in one
Mapsui `Map`.

## Weather

```csharp
using var weather = new WeatherOverlay(engine);
engine.SetVectorSource(new MapsuiVectorSource(weather.Map));   // for the icons and arrows
weather.Show(WeatherField.Cloud);
weather.Symbols = WeatherSymbolKind.Temperature | WeatherSymbolKind.Wind;
```

Five fields - `Cloud`, `Temperature`, `Precipitation`, `Wind` and `Radar` - fetched for whatever
is on screen and kept up with it. The first four are Open-Meteo's numbers, keyless and global;
`Radar` is RainViewer's, which is what is actually falling rather than what a model expects.

Because the first four are numbers rather than pictures, the field, the icons, the figures and
the arrows are all the same readings and cannot disagree. `weather.Latest` is the snapshot, and
`Nearest(lon, lat)` gives the reading at a place, with an `Intensity` meant for driving
particles.

```csharp
weather.Symbols = WeatherSymbolKind.Precipitation | WeatherSymbolKind.Amounts;
weather.Layer(WeatherField.Cloud).Opacity = 0.7f;
weather.MaxAge = TimeSpan.FromMinutes(5);
```

The model fields are drawn at 400 ground metres a pixel and wider, because an eleven-kilometre
model cell has nothing to say about a street. How much detail they have is what one call buys:
about a hundred readings across the view, so a province is sampled every few tens of kilometres
and the whole planet every forty degrees. At planet scale temperature still reads true, because
it varies smoothly with latitude; cloud becomes a wash, because cloud is the detail. Raise
`weather.Columns` and `weather.Rows` for more. Credit both services: `weather.Attribution` has
the wording, and `engine.DataAttribution` gives whichever field is on screen.

## Basemaps and overlays

`TileRidge.Tiles.Basemaps` has keyless sources, all 256-pixel EPSG:3857 quadtrees in OSM row
order. Tile sources must be that shape; a general WMTS schema will mis-select tiles.

```csharp
engine.SetTileSource(Basemaps.Sentinel2Cloudless(userAgent));          // free aerial, CC BY 4.0
engine.SetOverlaySource(Basemaps.EsriWorldTransportation(userAgent));  // roads + labels
engine.OverlayOpacity = 0.8f;                                          // fade without unloading
engine.ClearOverlaySource();
```

`BasemapCatalog` pairs each of them with a matching overlay, a sensible relief strength and its
attribution string, which is what the samples and the console renderer pick from by key:

| Key | Source | Covers |
|---|---|---|
| `sentinel` | Sentinel-2 cloudless, by EOX | global aerial, 10 m, CC BY 4.0 |
| `osm` | OpenStreetMap | global street map |
| `canada` | Natural Resources Canada | Canada, OGL-Canada, with its own labels overlay |
| `topo` | USGS Topo | United States in detail, the world to z12; public domain |
| `usgs` | USGS Imagery | United States aerial; public domain |
| `esri` | Esri World Imagery | global aerial, much sharper in cities; Esri's terms |
| `esri-topo` | Esri World Topographic | global topographic; Esri's terms |

The overlay is composited in the same draw pass as a second sampler, so it shares the basemap's
quadtree and tile selection. Its labels are baked into the tiles, so they drape on the terrain and
lean towards the horizon like everything else.

Imagery coverage is uneven, and the gaps are not 404s: several services answer out-of-coverage
requests with a flat "no data" image and HTTP 200. `PlaceholderTileFilter` recognises the known
ones so the renderer keeps a coarser ancestor instead of painting grey.

## Terrain and relief shading

![Mount Rainier with real elevation and directional relief shading](docs/terrain.png)

```csharp
engine.SetTerrainSource(TerrainSource.AwsTerrarium(userAgent));
engine.TerrainOptions.Exaggeration = 1.5;   // 1.0 is true to life
engine.HillshadeStrength = 0.7;             // 0..1
engine.SetLight(315, 45);                   // azimuth clockwise from north, altitude
```

Elevation comes from AWS Terrain Tiles, or any Terrarium-encoded source, to zoom 15. The ground
is a flat-earth plane in Mercator units with real metres folded in through
`cosh(y / R)`, so a mountain is the right height at any latitude.

Relief shading is per-vertex, lit from the same direction the sun uses. It is strongest on the
flat-coloured basemaps; aerial photography already carries its own light, so the samples default
it to zero there.

## 3D buildings

![Amsterdam, with streets, traffic and extruded buildings](docs/city.png)

Streamed from OpenFreeMap vector tiles, anywhere in the world the data exists:

```csharp
var source = await BuildingSources.OpenFreeMapAsync();
if (source is not null) engine.SetBuildingSource(source);
```

A baked district adds streets with cars and people on them, hundreds of instanced movers that
follow the road centrelines and the terrain under them:

```csharp
engine.Scene = CityScene.TryLoad("cities/amsterdam.json");  // null if the file is not there
engine.ShowMovers = false;                                  // buildings only
```

### Fetching a district from OpenStreetMap

```csharp
var box = OverpassCity.Clamp(south, west, north, east);     // about 2 km, whatever you pass
var result = await OverpassCity.FetchAsync(http, "Here", box.South, box.West, box.North, box.East);
if (result.Json.Length > 0)
{
    using var stream = OverpassCity.ToStream(result.Json);
    engine.Scene = CityScene.Load(stream);
}
```

Overpass takes about a minute, and what it brings that the streamed tiles cannot is the tags:
OpenStreetMap's own `building` tag says what each building is for, and `roof:shape` says whether
its roof is pitched. `result.Classified` counts how many said. The same code bakes the files the
samples ship (`tools/TileRidge.BakeCity`).

Bake another district with `tools/TileRidge.BakeCity`, which fetches one bounding box from
Overpass.

Extrusions over aerial photography double up with the buildings already in the photo, so
OpenStreetMap or a topographic basemap suits them better.

### Pitched roofs

![A Toronto street with hipped roofs on the houses and flat tops on the rest](docs/roofs.png)

```csharp
engine.Roofs.Enabled = true;
engine.Roofs.PitchDegrees = 40;            // steeper
engine.Roofs.MaxHeightMetres = 10;         // only lower buildings
```

Small, low, simply-shaped buildings get a roof; everything else keeps its flat top. There is no
roof shape in the tiles, and in OpenStreetMap itself `roof:shape` is on about 7% of buildings
with a third of that saying "flat", so this is a rule about size and shape rather than data. On a
Toronto suburb the rule picks out 1,738 of 2,928 footprints and 1,731 of those actually get a
roof; the seven it loses are outlines the offset cannot take. The ones the rule passes over are
the larger and more irregular footprints.

The roof is carved out of the building's height rather than added on top, because the tiles
publish one height for the whole building. A roofed building is exactly as tall as a flat one.
Like the colouring, a roof is geometry, so turning this on after a city has loaded rebuilds its
tiles.

### Colouring buildings by what they are for

![A Toronto suburb: housing green, towers blue, retail pink, works yellow, a school violet](docs/building-styles.png)

```csharp
engine.BuildingColours.Enabled = true;
engine.BuildingColours[BuildingStyle.Industrial] = new ShapeColour(0.86f, 0.76f, 0.36f);
```

Housing green, offices blue, shops pink, works yellow, schools and hospitals violet — or
whatever you set. Anything the map cannot place keeps the colour buildings have always had.

There is no building type in the vector tiles: a footprint carries a height, a min-height, a
colour and a hide flag, and nothing else. So what a building is for is read off the tenants
standing on it and the land underneath, both of which come out of the same tile already fetched.
How much that places depends on where you are:

| | buildings classed |
|---|---|
| a suburb | 99% |
| an industrial district | 83–90% |
| a dense city centre | 36–39% |

Downtown most footprints have no tenant of their own and the only polygon over them says which
neighbourhood it is, which is not what the building is for.

Turning it on after a city has loaded rebuilds its tiles, because a building carries its style
in its vertices and only gets one while its tile is decoded. Set it before the map loads and
there is nothing to rebuild. Classifying costs 1 to 12 ms a tile on top of the decode.

## Roads and pavements

![A Manhattan avenue drawn as asphalt with lane dividers and pavements, traffic on it](docs/roads.png)

```csharp
engine.Roads.Enabled = true;
engine.Roads.MaxResolution = 0.8;   // drawn when a pixel is under 0.8 projected metres
```

Carriageways, pavements and lane markings as geometry on the ground, off the same vector tiles
the buildings come from — so this needs a building source, and costs no second fetch. It is for
close range: a basemap's deepest level is about 0.3 projected metres a texel, which is ten screen
pixels at forty metres from the kerb, and geometry stays sharp however close the camera gets.
Best over aerial imagery, where the asphalt covers the photographed road; a basemap that draws
its own roads keeps drawing them underneath.

A street gets a pavement on each side; a motorway, a trunk road and a service lane do not. A
pavement is cut wherever another road's asphalt runs over it, so a side street's kerb stops at
the avenue it joins instead of being drawn straight across it.

Everything a car drives on and that is wide enough for two lanes carries paint, residential
streets included. Two-way roads get a dashed centre line, one-way roads get lane dividers instead
— which is most of a city centre — and the fast classes get edge lines as well. Paint stops short
of a junction, and a stop line is painted across each approach to one. A junction is a node two
different roads share, so a way that merely changes its name mid-block is painted through.

Footways, cycleways and steps are drawn where they are mapped, except where they run along a
street, which is how most of Manhattan publishes its pavements.

| | |
|---|---|
| `Roads.MaxResolution` | the coarsest view they are drawn in, in projected metres per pixel |
| `Roads.Pavements` | a pavement beside the classes that usually have one |
| `Roads.Markings` | centre lines, lane dividers and edge lines |
| `Roads.StopLines` | a bar across each approach to a junction |
| `Roads.Paths` | footways, cycleways and steps |
| `Roads.PavedAreas` | plazas and bridge decks, which are polygons rather than lines; off |
| `Roads.WidthScale` | every width multiplied, for a city wider than the rules assume |
| `Roads.Carriageway`, `.Pavement`, `.Paving`, `.Marking` | the four colours |
| `RoadOptions.WidthMetres(class)` | the carriageway width a class is drawn at |
| `Roads.KerbMetres(class)` | centre to the kerb: where to stand anything beside a road |
| `Roads.BuiltEdgeMetres(class)` | centre to the far edge of the pavement |

Widths are rules, not readings — the schema publishes a class and a one-way flag and no lanes,
width or sidewalk field — so a secondary road is eleven metres because secondary roads usually
are. `WidthScale` and the colours are there for a city that is not like that.

Every surface of one road reads its height off the straight line between the two edges of that
road's own ribbon — asphalt, pavement and paint alike — so the centimetre each is lifted by is
the whole of the difference between them, and paint cannot sink into the asphalt it is painted
on where the road floats over a dip. The road still lies along whatever slope it crosses.

That ribbon is also lifted to clear the ground it spans. A road reads the elevation at its own
edges and is flat between them, and ground that bulges in between — a crowned carriageway, a
bank the road runs across, the creases where the heightfield's own cells meet — would otherwise
come through the asphalt in lens-shaped patches. So each piece is probed inside and raised until
it clears, by that much and no more: over flat ground nothing moves, because every centimetre of
lift is a centimetre of wheel buried in the tarmac.

A tile costs about 20 ms to read and mesh in South Beach, off the thread that draws, for 1 to
4 MB of geometry and four draws. Rough ground adds about a fifth: a road is split to follow the
terrain only where the terrain bends. Probing for the lift adds about a twelfth.

Elevated roads are draped on the ground beneath them and tunnels are not drawn, but a bridge and
the road under it keep their own kerbs: they cross on the map and nowhere in reality, so neither
cuts the other's pavement. Turning roads on after a city has loaded rebuilds its tiles, as the
roofs, the trees and the colouring do.

## Water

```csharp
engine.Water.Enabled = true;
engine.Water.MaxResolution = 8.0;      // drawn when a pixel covers under this many metres
engine.Water.SwimmingPools = true;     // off by default; a city tile is full of them
```

The sea, lakes, rivers and ponds get a surface that catches the sky and the sun from wherever the
camera is, which a painted tile cannot do because it was painted before anyone knew where the
camera would be. The shapes come from the same vector tiles the buildings and roads do, islands
included: an island in a lake is a hole in the water, and it stays dry.

How much you see of it depends on the angle, and that is the whole design. Looked straight down
into, water reflects about two per cent of what is in front of it and all but disappears, so the
basemap's own painting shows through — boat wakes, harbour silt, the shading of a reef. Seen
across, the reflection approaches one and the surface becomes the sky. One number does both, so
plan view is not a flat blue slab laid over a better picture.

Each body is flat at its own level, because water is. The sea needs no elevation sample at all:
it is at sea level, which is where the terrain is clamped to, so the two meet along every coast
without either knowing about the other. Everything else is sampled across its own area and given
one height.

```csharp
engine.Water.Colour = new ShapeColour(0.05f, 0.11f, 0.15f, 0.12f);   // the default
engine.Water.Chop = 0.45;                                           // 0 a smooth swell, 1 choppy
```

The colour is deliberately dark and deliberately faint, and its alpha is how much of it shows at
the steepest angle. Water is not blue because water is blue — it is dark and it reflects the sky,
and a surface painted the blue people expect comes out looking like paint. At a third of that
alpha the same bay came out as a dark slab laid over a turquoise sea.

`Chop` is how finely and steeply the surface is rippled. Nothing moves and the sheet stays
geometrically flat; what changes is the normal the reflection is taken about, which is the whole
difference between a sheet of glass and a sheet of water. It is read when a tile is built, so
changing it takes effect as tiles are rebuilt rather than at once.

Trees keep out of it whether or not the surface is drawn, which is a separate thing from drawing
it: a wood with a lake in it is a wood with a lake in it either way.

## Trees

![Stanley Park from above the trees, with downtown Vancouver beyond it](docs/trees.png)

```csharp
engine.Trees.Enabled = true;
engine.Trees.Density = 1.5;        // 0.25 to 4; 1 is the spacing the land implies
```

Planted over the woodland, parks, gardens and scrub of the same vector tiles the buildings come
from, so this needs a building source and no second fetch. Five shapes, built in code like the
cars and people: conifer, broadleaf, columnar, palm and bush — or a folder of model files
instead, which is below. Which one grows where comes from
the latitude — conifers take over going north, palms stop at about 31 degrees — and from what the
land is: woodland every 13 metres, a park or garden every 24, bushes on scrub every 7.

There are no individual trees in the data. `natural=tree` is an OpenStreetMap node and the tile
schemas drop nodes of that kind, so what a renderer has is the area, and these are planted from
it. Everything about a tree comes from a hash of the tile and the grid cell it stands in, so a
tile dropped and refetched comes back the same wood and a rendered flight is reproducible frame
for frame.

Reading the areas, planting them and packing the instances costs 2 to 5 ms a tile on top of the
decode, all of it off the thread that draws, and about 280 KB of instances for a tile at the cap.

`Trees.MaxPerTile`, `Trees.MaxInstances` and `Trees.MaxTriangles` cap it; over a cap a tile is
thinned evenly rather than cropped. Nothing is drawn above `Trees.MaxMetresPerPixel`, six by
default, where a tree is smaller than a pixel. Turning trees on after a city has loaded rebuilds
its tiles, as the roofs and the colouring do.

### Drawing them from model files instead

```csharp
engine.Trees.Models = TreeModelSet.FromFiles(@"C:\models\low-poly-nature");
```

Any folder of `.glb`, `.gltf` or `.obj` files whose names say what each model is: `pine` or
`spruce` is a conifer, `birch` or `poplar` a columnar tree, `palm` a palm, `bush` or `grass` a
bush, `oak` or `tree` a broadleaf. Several files of one kind become variants picked per tree, so
a wood is a mixture. Anything else in the folder is passed over, stumps and dead trees included,
and a species the folder says nothing about keeps its built-in shape — so dropping one file is
how you reject a model that does not suit. `TreeModelSet.FromModels` says it outright instead.

Each model's materials become its parts, drawn as separate instances in the author's own
colours, and the model is scaled to one unit tall because how tall a tree really is comes from
the species and the land. A material marked `doubleSided` — which is how a flat palm frond or a
blade of grass is modelled — is given triangles facing both ways, because the scene pass culls
back faces and such a part would otherwise half disappear.

The samples and `TileRidge.Render` take `--tree-models <dir>`; the samples also read
`TILERIDGE_TREE_MODELS`.

**No models ship here.** The packs worth using are other people's and most want a credit, which
is not an obligation to put on everybody who depends on TileRidge. Each file's own
`asset.copyright` becomes `TreeModelSet.Attribution`, which `TileRidge.Render --credits` writes
across the frame. That is one line per model, which is a lot of frame for a pack of seven;
packs that allow a single line for the whole set usually say so, and

```csharp
TreeModelSet.FromFiles(folder, attribution: "\"Low Poly Nature\" by …, CC BY 4.0");
```

uses that instead of the files' own.

Models cost more, and the spread is wide — a pine of 80 triangles against an oak of 700 in the
same pack — so `MaxTriangles` caps the frame alongside `MaxInstances`. Over Stanley Park at
1920x1080, built-in against a pack of seven models: **1.8 → 2.9 ms** at density 1, **2.8 → 4.6
ms** at density 4. A tropical view costs relatively more, because no cheap conifer is drawn
there: **1.3 → 3.1 ms**, at 1280x720.

Trees do not cast ray-traced shadows. Only one-instance meshes go into the acceleration
structure, which is what a building tile is and what a wood of eight thousand instances is not.
They are shaded by what does cast, though: a tower or a ridge throws its shadow across them.

## A camera on the map, and what it sees

![A camera on Robson Square at dusk: the plan view with its coverage wedge lit by the camera's own lamp, and what the camera sees](docs/camera-light.png)

```csharp
var pose = new MapCameraPose(x, y, HeightMetres: 8, BearingDegrees: 135,
                             TiltDegrees: 18, FieldOfViewDegrees: 55, RangeMetres: 160);

CameraSimulation.Apply(cameraView.Engine.Camera, pose, groundMetres);     // what it sees
foreach (var piece in CameraSimulation.ViewCone(pose, aspectRatio))        // where it looks
    operatorMap.Engine.Shapes.Add(piece);
```

A pose says where a camera stands rather than where it looks: a position, a height above the
ground beneath it, a compass bearing, a tilt down from the horizon, a lens angle and a useful
range. `Apply` solves that into a map view whose eye lands where the camera actually is, so a
second control shows roughly its picture. `ViewCone` gives the wedge on the ground for the
operator's map.

**Roughly.** It is the map's geometry from the camera's position, not the camera's picture: no
lens distortion, no exposure, and only what the map holds. A view blocked in life by a fence or
a tree the data has no record of is clear here.

`samples/TileRidge.Sample.Nvr` puts the two side by side with sliders for the pose. The two
controls share their tile sources but not their GPU resources — each builds its own engine, and
two Avalonia GL controls get separate contexts, so a texture made in one is not a texture in the
other.

## The sun

```csharp
engine.Sun.Enabled = true;
engine.Sun.TimeScale = 64;                  // 1x to 256x
engine.Sun.SetTime(DateTimeOffset.UtcNow);
```

A real solar position for the date, time and place the camera is over, advancing from the frame
delta so the rate is the same whatever the frame rate. It drives the light direction, the daylight
level and, after dark, the lit windows on the facades.

```csharp
engine.LightLevel = 0.2f;    // how light the whole map is; null hands it back to the sun
```

Reaches the ground, the buildings, the relief shading and the cast shadows together, because they
are all the same daylight.

## Sky

![Mount Rainier under a scattered sky, the far ground fading into the haze](docs/sky.png)

```csharp
engine.Camera.MaxPitch = MapCamera.PitchCeiling;   // 85; the default cap of 60 shows no horizon
engine.Camera.Pitch = 78;
engine.Sky.Enabled = true;
engine.Sky.Haze = 1.0;                             // 0.2 clear air to 4 dusty
```

Rayleigh scattering off air, which makes the sky blue and a low sun red, and Mie scattering off
dust, which makes the glare around the sun. Glass reflects the same sky through the same
function, so a tower at sunset reflects a sunset.

Off by default. The horizon enters the frame at `90 - FieldOfView / 2` — 67.5 degrees at the
default lens — so the tilt cap has to come up with it.

## Lamps on the map

```csharp
engine.Lights.Add(new MapLight(
    worldX, worldY, HeightMetres: 6,
    BearingDegrees: 90,          // compass: 0 north, 90 east
    TiltDegrees: 25,
    ConeDegrees: 60, RangeMetres: 80));
engine.Lights.Enabled = true;

engine.Lights.Add(MapLight.ForCamera(pose, groundMetres));   // the cone a camera can see
```

Spot lights standing somewhere on the map and shining in one direction: street lights,
floodlights, or what a camera covers. Placed and aimed the way a real fitting is, so the same
numbers that describe a camera to `CameraSimulation` describe its light.

They light the ground and the buildings, and only ever add light — so turn `LightLevel` down
first, or a lamp is lost in daylight. Markers and drawn shapes keep their own colour. Up to four,
and they do not cast shadows.

## Facades

![A city at night, lit window by window](docs/city-night.png)

```csharp
engine.Gpu.BuildingFacades = 1.0;    // windows, mullions, floor bands, grain
```

Windows, mullions, floor bands and grain, on every backend. Computed in the fragment shader
from where each pixel sits on its own wall, so there are no texture files, nothing to license,
nothing to download, and they stay sharp at any zoom. The pattern fades out as a pane
approaches the size of a pixel, so a distant city is a flat wall rather than a shimmer.

Each wall carries a whole number of bays and storeys, worked out when the mesh is built, so a
window starts at every corner and ends at the one opposite.

Buildings do not all wear the same facade. The variant comes from the footprint and the heights
the tile published — how tall, how big on the ground, how plain the outline, and how the
building is put together — and `BuildingColours` refines it where the classifier placed the
building, but never depends on it.

| variant | what it looks like | picked for |
|---|---|---|
| domestic | punched windows in a small grid | houses, shops, small blocks |
| curtain wall | wide bands of glass between floor slabs | offices, apartment towers |
| tall | tall narrow windows with a lot of wall between | civic and older stock |
| blank | almost no glass, one high strip | works, depots, warehouses |
| glass | an unbroken glazed skin, slim mullions, no punched window | towers of 18 floors or more on a large, plain floorplate |
| mast | no windows at all, only the grain of the material | shafts, legs, antennae and spires |

![A glass tower, a stone one and a concrete shaft in the same street](docs/glass-towers.png)

A tower is drawn as glass when it has eighteen floors of its own, a floorplate big enough to be
an office or apartment building rather than a stick, is tall for its base, has a plain outline,
and has no stack of tiers above it. That last test is what separates it from a 1930s skyscraper
of the same proportions: nothing in a footprint and a height does. It comes from the `hide_3d`
outline the schema publishes around a multi-part building, the only thing in a vector tile that
says which parts are one building — the Empire State Building has six floorplate-sized tiers
starting above the ground, the Bank of America Tower none, 30 Hudson Yards one.

Where there is an outline, the verdict is the whole building's and all of it wears one skin. A
tower is published as a dozen slabs and fins of differing shapes, and judging them one at a time
gave a building that was glass up one facet and stone up the next.

A mast is anything far too slender to hold floors, judged from its absolute top rather than its
own height, so a six-metre stick standing five hundred metres up is a mast and not a shed. It
also has to have a plain outline and to stand clear of its own building's floorplates, or a
tower's glazed fins would go blank and its spire would not.

After dark the windows light up, each at its own brightness, and roofs stay dark.

### Reflections

![Glass catching the light across a street of towers](docs/glass.png)

```csharp
engine.Gpu.Reflections = 0.7;    // 0..1; needs BuildingFacades, since only glass reflects
```

Glass reflects what is around it, and only as much of it as the angle gives: a pane seen face
on is mostly transparent and shows the room behind, the same pane seen along the wall is a
mirror. How much it reflects depends on what it is made of — a house window a little, the coated
glass of a curtain wall several times that, an all-glass tower several times again, which is why
a tower is a mirror from across the street and a window is not.

What it reflects is the sky, when one is drawn: the same scattering function, the same sun and
the same tonemapping, so a mirrored tower and the sky beside it agree at every hour. Without a
sky it reflects the colour behind the map lifted towards a daylit one, paler towards the horizon
and brighter towards the sun. At night it reflects almost nothing and the lit windows carry the
building instead.

On Vulkan with `VK_KHR_ray_query` the reflected ray is traced against the same structure the
shadows use, so a pane pointed at the tower opposite reflects the tower rather than the sky.
A ray query returns what was hit and how far away, not its colour, so this is not a mirror
image: it is the difference between a street of glass and a street of mirrors.

It is deliberately restrained at the angles a map is usually seen from. Looking steeply down at
a city, most walls are near enough face on that Fresnel gives a sheen rather than a mirror; the
reflection shows most at a low tilt and on the sun side.

## Ray-traced shadows

![Manhattan, towers shadowing the avenues and each other](docs/city-shadows.png)

Vulkan only, where the card has `VK_KHR_ray_query`. The other backends report it unavailable
rather than quietly ignoring the setting.

```csharp
engine.Gpu.RayTracedShadows = 0.75;   // 0..1, off by default
```

Hillshading asks which way the ground faces; this asks what stands between a point and the sun,
so a peak throws a shadow across the valley beyond it and a tower throws one down the avenue and
across the building opposite. Terrain, buildings, traffic, people and placed models are all
shadowed; terrain and buildings are what cast.

A shadow ray starts a little off the surface it is shading, along the normal, or every point
shadows itself. How far off is set by the shape of the ground: how far one quad of the terrain
mesh climbs across its own width. That goes to nothing where the ground is level, so a tower's
shadow still reaches the street, and comes to hundreds of metres on a mountainside drawn at
hundreds of metres to a post - which is what it takes to keep the steepest faces from filling
with black.

## Drawing on the map

Lines, rings, circles, rectangles and points, draped over the terrain. Nothing is rasterised:
every shape becomes real triangles, so the depth buffer hides a line behind a hill and a filled
zone wraps over one.

```csharp
engine.Shapes.Add(MapShapes.Line([(51.50, -0.12), (48.85, 2.35), (52.37, 4.89)]));
engine.Shapes.Add(MapShapes.Circle(46.8523, -121.7603, radiusMetres: 2000,
                                   fill: ShapeColour.FromBytes(0, 120, 255)));
engine.Shapes.Add(MapShapes.Rectangle(40.70, -74.02, 40.80, -73.93));

engine.Shapes.AddRange(ShapeFile.Load("route.gpx"));   // the format is sniffed, not assumed
ShapeFile.Save("drawn.geojson", engine.Shapes.Shapes);
```

GeoJSON and GPX both load, and the format is sniffed from the file rather than from its name.

A colour carries an alpha, and it is drawn: a zone or a camera's field of view can lie over the
map rather than paint a slab on it.

```csharp
engine.Shapes.Add(new MapShape
{
    Kind = ShapeKind.Polygon,
    Points = wedge,
    Fill = new ShapeColour(1f, 0.2f, 0.1f, 0.35f),   // a third opaque
});
```

A translucent shape reads the depth buffer without writing it, so it never hides what is behind
it and two of them stay visible through each other. What that costs is exact ordering between two
that overlap at different heights, and a draped shape on a slope that folds over itself blends
where it does - measured, a third opaque reads 35% of solid on flat ground and 53% over a
mountainside.

## A picture pinned to the ground

A drone photograph of the site, a plan, a survey - placed by its corners and draped on the
terrain with everything else.

```csharp
var pictures = new GroundImageSource();
pictures.Add(GroundImage.FromFile("drone.jpg", west, south, east, north));
engine.SetVectorSource(pictures);
```

Four corners rather than a box, because a photograph is rarely square to north. Give them in the
order they appear in the picture and it is warped onto the ground to match:

```csharp
pictures.Add(GroundImage.FromBytes(bytes,
    topLeft: (-79.3901, 43.6440), topRight: (-79.3860, 43.6447),
    bottomRight: (-79.3852, 43.6412), bottomLeft: (-79.3893, 43.6405)));
```

`Opacity`, `Visible` and `ZOrder` are per picture, and the engine redraws when any of them is
added or removed. It is a tile source rather than a layer of its own, so it goes down the path
the basemap already takes - draped, cut to the right level of detail, cached, and drawn on every
backend. There is one slot and it takes one source, so to show pictures and Mapsui's own vector
layers at once put both through a composite:

```csharp
engine.SetVectorSource(new CompositeTileSource(pictures, new MapsuiVectorSource(map)));
```

## Other worlds

![Twelve bodies, every published mosaic, drawn by the sample](docs/planets-worlds.png)

```csharp
PlanetView.Show(engine, PlanetaryBodies.Mars);                       // imagery, size, polar colour
PlanetView.Show(engine, PlanetaryBodies.Moon, PlanetaryBodies.Moon.Layers[1]);   // a different mosaic
```

Twelve bodies, all keyless, from NASA's Solar System Treks: Mercury, Venus, the Moon, Mars,
Phobos, Vesta, Ceres, Io, Europa, Ganymede, Titan and Enceladus. `PlanetaryBodies.All` lists
them, each with the mosaics that were verified to serve tiles and the deepest level the service
actually published.

No drawing path is planet-aware - not the pyramid, the camera, the terrain or any of the three
backends. Map space is 2 pi R across for every world, so a smaller body is not a smaller globe:
it is the same globe with more of its own metres wrapped onto it.
What a body changes is the one conversion between map units and real metres:

```csharp
engine.Body = new MapBody("Europa", 1_560_800);     // name and mean radius, and that is all
```

After that a scale bar, a camera height, an elevation and the globe's own resolution band all
read in that world's metres. `MapBody.Earth` is the default and nothing moves on it.

Planetary services publish in simple cylindrical rather than Web Mercator, so `EquirectangularSource`
reprojects: both grids are cylindrical and share their columns exactly, so all that differs is
which row of the source a row of the output comes from. Wrap any equirectangular source in it and
the existing pyramid, terrain, globe and all three backends carry over unchanged.

```csharp
var trek = new TrekTileSource("Mars", "Mars_Viking_MDIM21_ClrMosaic_global_232m", "jpg", maxLevel: 7);
engine.SetTileSource(new EquirectangularSource(trek, "Mars", sourceMaxLevel: 7, maxLevel: 8));
```

**Names.** The IAU Gazetteer of Planetary Nomenclature, embedded, so it works with no network -
up to 1,500 features a body, largest first.

```csharp
foreach (var f in PlanetaryNames.Worth(PlanetaryBodies.Mars, camera.GroundResolution))
{
    if (drawn >= 28) break;                       // cap on what is on screen, not before
    ...
}
```

`Worth` keeps what is bigger than its own label and smaller than the frame, so a whole-planet view
names the great basins and a close one names the craters in them, from one table and one rule. It
returns them largest first and takes no limit by default, deliberately: cap it here and you get
the largest in the band *anywhere on the body*, which on a close view is a list of things over the
horizon - so the frame comes back with no names at all.

To place a name on the ground, use `SurfaceProjector` rather than `GroundProjector`: it runs the
tile shader's own globe warp forward, and reports a point round the far side as not visible - which
a flat projection cannot do, since a crater on the far side still projects to a plausible pixel.

```csharp
var surface = new SurfaceProjector(camera);
var (x, y, visible) = surface.ToScreenLonLat(feature.Longitude, feature.Latitude);
```

**Which way it is facing** is an input, not something worked out here. Whatever already knows
where the planets are knows this too, and two programs computing it separately is two chances to
disagree quietly.

```csharp
BodyView.Face(engine, new BodyOrientation(subEarthLon, subEarthLat, polePositionAngle));
BodyView.Fit(engine, 0.8);                       // fills 80% of the shorter side
var across = BodyView.ApparentDiameterPixels(engine);
```

Web Mercator cannot reach a pole, so about five degrees at each end is painted
`Globe.CapColour` rather than drawn - the same hole it leaves on the earth, more noticeable where
the cap is the most recognisable thing on the body. Each body carries a colour to suit.

**Relief** works, and you supply the scale. The underlying products are real - Trek's catalogue
gives the lunar LOLA DEM as a single 2.2 GB `Float32` raster - but the *tile* service serves an
8-bit rendering of it and nothing says what grey 0 and grey 255 mean. The shape is there (102
distinct values in one 256-pixel tile, a continuous ramp rather than a shaded picture); only the
two ends are missing, and inventing them gives convincing relief that is wrong by an unknown
factor. So they come from you:

```csharp
PlanetView.Show(engine, PlanetaryBodies.Moon);
PlanetaryTerrain.Show(engine, PlanetaryBodies.Moon, PlanetaryBodies.Moon.Layers[1],
                      minMetres: -9100, maxMetres: 10800);   // from the product's own description
```

Eight bits over that range is about 78 m a step, so expect terracing on a gentle slope. It is
approximate relief, not a survey. `PlanetView.Show` leaves terrain off until you ask.

### Several bodies at once

A planetarium drawing a planet and its moons wants something else: one image per body on one
sphere each, not a tile pyramid. No cache, no camera, no hole at the poles - and a gas giant,
which has no surface to map and no tiles published anywhere, becomes just another picture.

```csharp
var level = BodyTexture.LevelFor(PlanetaryBodies.Io, diameterPixels: 240);
var io = await BodyTexture.BuildAsync(PlanetaryBodies.Io, level: level);   // RGBA8, 2:1
var (positions, texCoords, indices) = BodyTexture.UnitSphere(segments: 64);
```

The image is handed back rather than uploaded, and the mesh is a unit sphere with +Z through the
north pole: scale it by the body's radius and draw it on whatever surface the stars are already
being drawn on. `BodyOrientation` turns it.

## Markers

Pins that stand on the terrain, keep their size on screen, and answer clicks:

```csharp
engine.Markers.Add(new MapMarker(x, y, id: "depot-7"));
engine.MarkerClicked += marker => Console.WriteLine(marker.Id);
```

From a web page, with no .NET on the page at all:

```js
tileridge.AddMarkerLonLat('empire-state', -73.9857, 40.7484, '#28a745');
```

A pin is a surface of revolution rather than a billboard, so it looks the same from every bearing,
the depth buffer hides one behind a ridge, and it goes through the same instanced pipeline as the
cars and the buildings.

## Picking, and what the pointer did

Screen-to-ground marches the ray against the heightfield rather than intersecting a plane, and the
same pick drives panning and zoom-at-cursor, so the ground you grab stays under the cursor on a
slope. Markers are hit-tested separately, in screen space.

Every pointer event reaches the application, on all four hosts:

```csharp
engine.Clicked += e =>
{
    var (lon, lat) = e.GroundLonLat ?? default;
    if (e.Button == MapPointerButton.Right && e.Shape is { } shape)
    {
        ShowMenuFor(shape);
        e.Handled = true;        // and the map does not act on it
    }
};
engine.DoubleClicked += e => ZoomTo(e.Ground);
engine.PointerMoved  += e => ShowReadout(e.GroundLonLat);
```

`Shape` and `Marker` are worked out only when they are read, because `PointerMoved` runs on every
move. Shapes are hit-tested against the ground, which for a draped shape is the same answer a
pixel read would give and needs no frame to have been drawn; a shape lifted or extruded is hit by
its footprint. `engine.ShapeAt(x, y)` and `ShapesAt` ask the same question directly.

### Buildings

`e.Building` and `engine.BuildingAt(x, y)` answer with the building the pixel shows:

```csharp
engine.Clicked += e =>
{
    if (e.Building is not { } b) return;

    // On its roof, on a three-metre mast. A pose's height is above the ground beneath it, which
    // is the figure the hit carries alongside the roof.
    var pose = new MapCameraPose(b.Centre.X, b.Centre.Y,
        HeightMetres: b.RoofMetres - b.GroundMetres + 3,
        BearingDegrees: 180, TiltDegrees: 25, RangeMetres: 200);

    CameraSimulation.Apply(cameraView.Engine.Camera, pose, b.GroundMetres);
};
```

```csharp
public readonly record struct MapBuildingHit(
    MPoint Point,             // where the ray met it, in world Mercator
    double HeightUnits,       // that point's height in render units
    double RoofMetres,        // the top, above sea level
    double BaseMetres,        // the underside
    double GroundMetres,      // the ground it stands on
    MPoint Centre,            // the centre of its footprint's box
    double FloorplateMetres,  // ground area
    bool OnRoof);             // roof rather than wall
```

This is a ray against the buildings, not a test of which footprint the ground point falls in. The
two agree only in plan view: at a tilt, a click halfway up a tower's wall has its ground point
behind the tower, often in the next street. The terrain is picked first, so a hillside hides what
stands behind it.

It answers for buildings from the vector tiles. A baked district, a placed model and an instance
set are not in it, and a pitched roof is picked as though it were flat — `RoofMetres` is the eaves,
which is where anything standing on the roof belongs. The index costs about 17 MB at the full
48-tile capacity, measured on Manhattan's 4,192 buildings.

## Panning, zooming and pinching

Left-drag pans, the wheel zooms about the cursor, right-drag tilts and turns. Two fingers pinch
to zoom on Avalonia and in the browser, where there are two fingers to pinch with; WPF takes the
mouse only. On the globe the turn half of a right-drag spins the planet on its axis and the tilt
half stands down, so a spin leaves the tilt the view will return to alone.

## Knowing when the map moved

An application drawing its own things over the map has to keep them in step with it.

```csharp
engine.ViewChanged += view =>
{
    var (lon, lat) = view.CentreLonLat;
    Reposition(view.Resolution, view.BearingDegrees, view.PitchDegrees);
};
```

`PitchDegrees` is the tilt that was asked for, so a view saved from here can be restored as it
was; on the globe the frame is drawn levelled, which `Camera.EffectivePitch` reports.

Raised once a frame, after it is drawn, and only when the view actually differs - sub-pixel
movement does not. It is a frame-by-frame comparison rather than a notification on each method
because there is no single door the camera moves through: a drag, the wheel, an animation part
way along, a resize, a bounds clamp and a caller setting `Camera.CenterX` by hand all reach it.

## Framing an area

```csharp
engine.FitToLonLat(west, south, east, north, paddingFraction: 0.08, animate: true);
engine.FitTo(extentInMercator);
```

Finds the resolution that fills the window with a rectangle of ground, at any tilt and bearing,
by projecting its corners and halving the interval. There is no closed form that is right for
every pitch: at a tilt the ground in view is a trapezium and is not centred on the camera's own
centre either.

## Models from files

`TileRidge.ModelFiles.ModelImport` reads `.glb`, `.gltf` and `.obj`, and makes the model the size
the real thing is, the right way up and the right way round to stand on the map. Nothing in a
model file says how big the thing it depicts is, so `ModelFit` requires one of
`HeightMetres`, `WidthMetres`, `DepthMetres` or `Scale`.

```csharp
var pyramid = ModelImport.Load("khufu.glb", new ModelFit { HeightMetres = 138.5 });
engine.PlacedModels.Add(new MapModelPlacement("khufu", x, y, pyramid, yawDegrees: 45));
```

Each material becomes one part with one flat colour, lit by the renderer's own lighting. A model
stands on the highest ground its footprint covers, found from the terrain once elevation for its
spot arrives.

A model arrives facing north, so a placement's `YawDegrees` turns it clockwise from there. That
follows the glTF specification, which says the front of an asset faces +Z. glTF 1.0 had the front
at -Z and plenty of assets are still authored that way; one that comes in back to front is one of
those, and `ModelFit.YawDegrees = 180` turns it round.

Much of what a free model library hands out is one material with a white base colour and all its
paint in a texture, which arrives white. `TextureColours` reads the picture instead: every triangle
is sampled at the middle of its texture coordinates and the triangles are dealt into one part per
colour found, so a red car comes in as red bodywork, black tyres and grey glass. About 12 suits a
vehicle or a figure.

```csharp
var car = ModelImport.Load("police-car.glb", new ModelFit { HeightMetres = 1.4, TextureColours = 12 });
```

It costs draws rather than frames: the model becomes a dozen parts instead of one, and each part is
still drawn once however many copies are standing on the map. Setting `Tint` on a placement
overrides all of them with the one colour, which undoes it.

It suits a model whose texture is its paint. A texture that is a sheet of decals or a logo gives
a dozen meaningless colours instead, and the model is better off plain and tinted.

### Flying, and things that move

`MetresAboveGround` lifts a model off the ground it stands on. It is a real number of metres and
stays one whatever the terrain exaggeration is set to, and it works with the terrain switched off.

```csharp
engine.PlacedModels.Add(new MapModelPlacement("heli", x, y, helicopter, metresAboveGround: 450));
```

Every placement is reachable by its id in constant time, so a live feed moves things rather than
replacing them. `MoveTo` changes only the parts you pass; `Upsert` adds the ones it has not seen
before, which is what a sweep wants; `Retain` drops whatever a sweep no longer sees. A
`BeginUpdate` block raises one redraw for the whole batch instead of one apiece.

```csharp
using (engine.PlacedModels.BeginUpdate())
{
    foreach (var track in radar.Tracks)
        engine.PlacedModels.Upsert(track.Id, track.X, track.Y, MeshFor(track.Kind),
            yawDegrees: track.Heading, metresAboveGround: track.MetresAboveGround);

    engine.PlacedModels.Retain(radar.Tracks.Select(t => t.Id).ToHashSet());
}
```

Moving something makes the renderer look up the ground under its new spot, which is most of what
moving it costs: ten thousand tracks moving every tick is about 16 ms with the lookup and 2 ms
without. Pass `groundMetres` to skip it.

`GroundMetres` is an elevation above sea level, and `MetresAboveGround` is measured up from it, so
what you pass decides what your altitude means. For an altitude reported above sea level, state
both:

```csharp
var ground = engine.GroundMetresAt(track.X, track.Y) ?? 0f;
engine.PlacedModels.Upsert(track.Id, track.X, track.Y, mesh,
    metresAboveGround: track.AltitudeMetres - ground, groundMetres: ground);
```

Passing `groundMetres: 0f` is not a way of saying the thing is flying and the ground does not
matter. It says sea level is the ground, so a helicopter 450 m up over Calgary, where the ground
is 1,048 m, is drawn 600 m inside the hillside.

Things in the world are drawn at the size they are, so a car is a fraction of a pixel across a
city-wide view. `MinimumPixels` puts a floor under that, scaling anything smaller up to the size
given. It is off by default, because inflating a model is a lie about its size that only a
tracking display wants.

```csharp
engine.PlacedModels.MinimumPixels = 8;      // a car stays a car-shaped symbol at any range
```

### Walking, and other animation

A model with a skeleton in it is read, skinned and baked into a ring of poses at import.

```csharp
var walker = ModelAnimation.Load("person.glb",
    new ModelFit { HeightMetres = 1.8 }, clipName: "Walk", poses: 12);

var crowd = engine.Instances.AddAnimated("crowd", walker);
crowd.Set(copies, phaseSeconds);      // each person at their own point in the stride
```

`ModelAnimation.ClipNames` lists what a file holds. Asking for a clip that is not there is an
error rather than a silent fallback.

The skinning itself — the joint hierarchy, the inverse bind matrices, the weighted sum over four
joints a vertex — happens on the processor, once, at a fixed number of moments through the clip.
What comes out is ordinary `ModelMesh`, so nothing downstream learns anything new: the vertex
layout does not change, no shader changes, and a walking figure costs the same to draw as a
standing one. A thousand people each at a different point in their stride cost one draw per pose,
which is the thing a crowd needs.

What you give up is that the poses are discrete and nothing can be posed at run time. Twelve
poses of a one-second walk is a step every other frame at twenty-four a second, which at the size
a person is on a map nobody can see, but it is not an animation system: clips cannot be blended
and a limb cannot be driven by code.

Drive the phase from distance walked rather than from the clock, or the feet skate:

```csharp
phase[i] = (float)(distanceWalked / strideMetres * walker.DurationSeconds);
```

### Thousands of them

`ModelLayer` keeps an object per thing and works out what to draw each frame, which is the easier
shape for a few dozen that each have a name. For thousands that your own simulation already
tracks, `engine.Instances` asks for nothing it does not need: register a mesh once, hand over a
block of copies, and the renderer uploads them when they change.

```csharp
var cars = engine.Instances.Add("traffic", carMesh);

var copies = new MapInstance[tracks.Count];
for (var i = 0; i < tracks.Count; i++)
    copies[i] = new MapInstance
    {
        X = tracks[i].X, Y = tracks[i].Y,
        GroundMetres = groundHere,
        YawDegrees = tracks[i].Heading,
        Colour = tracks[i].Hostile ? Red : Blue,
    };
cars.Set(copies);           // replaces the lot; copied, so your array stays yours
```

The copies are kept relative to their own middle rather than to the camera, so panning and zooming
do not touch them. That is what it buys: **100,000 copies holding still cost 0.36 ms a frame while
the map is panned, against 7.76 ms through `ModelLayer`**, whose positions are relative to the
camera and so are rebuilt whenever it moves. With everything moving every tick it is 4.78 ms
against 14.62. Below about ten thousand the two are much of a muchness for a set that holds still.

The stretch used is the anchor's own, so a set covers a place rather than a hemisphere: a city, a
port, a radar's range. `Visible` hides one without giving its buffers back; `Remove` gives them
back on the next frame.

**One thread.** Both layers take no locks, and the renderer walks its list while drawing. A feed
arriving on its own thread must not touch it directly: hand the positions to the thread that
drives your map - the one you add markers and shapes from, which for the desktop hosts means the
UI thread - and apply them there inside a `BeginUpdate` block. `Snapshot()` gives a copy that is
safe to hold while the layer changes underneath it.

## Searching for a place

34,288 towns and cities, baked from [GeoNames](https://www.geonames.org/) `cities15000`
(CC BY 4.0), with the credit line written into the file.

```csharp
using var file = File.OpenRead("places/places.bin.gz");
var places = PlaceIndex.Load(file);
foreach (var hit in places.Search("zurich", limit: 5))
    Console.WriteLine($"{hit.Describe()}  {hit.Latitude}, {hit.Longitude}");
```

Accents are folded by hand rather than through `String.Normalize`, which needs ICU that the
browser runtime is routinely built without, so "sao paulo" finds São Paulo in a browser too.
Rebuild the file with `tools/TileRidge.BakePlaces`.

## Rendering a video

![A frame rendered headlessly, with facades and ray-traced shadows](docs/render-vulkan.png)

```bash
dotnet tool install -g TileRidge.Render
tileridge-render --path flight.geojson --out frames      # numbered PNGs
```

Or straight into ffmpeg, as raw frames on standard output:

```
tileridge-render --path flight.gpx --out - ^
  | ffmpeg -f rawvideo -pixel_format rgba -video_size 1280x720 -framerate 30 ^
           -i - -c:v libx264 -pix_fmt yuv420p flight.mp4
```

On Windows run that from `cmd`, not PowerShell, which rewrites bytes going through a pipe.

Every frame waits for its tiles before it is written, so a video has no half-loaded frames in it.
`--backend vulkan` adds the ray-traced shadows; `--selftest` renders twice and
compares, and `--sheet N` writes one contact sheet per leg instead of the frames.

### Tour files

A GeoJSON file with several lines becomes a tour: `--all-lines` flies each in turn. Any line, and
any Point that carries one of them, can set these in its `properties`:

| | |
|---|---|
| `title`, `titleSeconds`, `titleSize` | words across the middle of the frame as the leg opens, then fading |
| `seconds`, `ease` | how long the leg lasts, and how it is paced |
| `pitch`, `pitchTo` | camera tilt at the leg's start and end, eased between |
| `metresPerPixel`, `metresPerPixelTo` | the view zooms between the two |
| `spin`, `bearing` | turn as it flies, or hold a fixed heading |
| `basemap`, `buildings` | draw this leg differently from the rest |
| `model`, `modelHeightMetres`, `modelYaw` | stand a model file on the map at a Point |

A Point that sets a bearing, a spin, a pitch or a scale becomes a leg that holds over that spot,
which is how a tour orbits a peak rather than crossing it.

The camera is given the ground's upper envelope rather than the ground itself, so a flight climbs
smoothly towards a summit instead of following every hollow on the way. `--altitude-smoothing`,
`--altitude-climb` and `--altitude-clearance` control it, and `--no-smooth-altitude` turns it off.

`tileridge-render --help` lists every flag.

## Graphics-card features

Off by default, because each costs something, and each reports itself rather than failing:

Ask the device what it can do before deciding anything:

```csharp
var caps = engine.Capabilities;        // null until the Initialized event fires
Console.WriteLine(caps!.DeviceClass);          // Discrete, Integrated, Software, Unknown
Console.WriteLine(caps.MaxSamples);            // highest multisample count on offer
Console.WriteLine(caps.MaxAnisotropy);
Console.WriteLine(caps.SupportsRayQuery);      // Vulkan with VK_KHR_ray_query only
Console.WriteLine(caps.SupportsTimerQuery);
Console.WriteLine(caps.FeatureSummary);        // all of it on one line, for a startup log
```

Then set what you want:

```csharp
engine.Gpu.Multisampling = 4;                   // 0 off, or 2, 4, 8, 16
engine.Gpu.Anisotropy = 16f;                    // 1 to whatever the context allows
engine.Gpu.GpuTiming = true;                    // adds "gpu N.Nms" to the frame stats
engine.Gpu.SizeCachesFromVideoMemory = true;    // where the driver reports free memory

foreach (var f in engine.GpuFeatures.Unavailable)
    Console.WriteLine($"{f.Name}: {f.Reason}");
```

Anisotropy is the one that always pays: a tilted map is the textbook case for it, and ground near
the horizon is otherwise a blur.

### Letting the renderer choose them

The four hosts do not get the same context, so a set of numbers good on one is a guess on the
next. Set one property and the settings are read off the device instead:

```csharp
map.AutoConfigureGpu = GpuPreset.Balanced;   // on any of the controls
engine.AutoConfigureGpu = GpuPreset.Quality; // or on the engine directly
```

`Balanced` takes everything the device can do without changing how fast the map feels: full
anisotropy, multisampling scaled to the kind of device, facades where the backend draws them, and
caches sized from video memory where the driver reports it. `Quality` adds ray-traced shadows
where the device can trace. `Off` is the default and changes nothing.

It runs once per device — on the first frame after a context arrives, and again only if a later
context turns out to be a different device. A tab switch in Avalonia drops the context and hands
the same card back, and re-running there would undo everything set since, so it does not. Anything
you set afterwards stands. `engine.GpuPresetApplied` fires when it runs,
which is what a settings panel needs to show what was chosen. To do it by hand:

```csharp
engine.Gpu.ApplyRecommended(engine.Capabilities!, GpuPreset.Quality);
```

## Backends

One `IGlDevice` interface, three implementations, one set of shaders.

| Host | Context |
|---|---|
| WPF | desktop OpenGL 3.3 |
| Avalonia | GLES 3.0 through ANGLE, or Vulkan with `TileRidge.Avalonia.Vulkan` |
| Browser | WebGL2, which is GLES 3.0, through WebAssembly |
| Console renderer | desktop OpenGL or Vulkan, offscreen |

`tools/TileRidge.VulkanCheck` renders the same view with both desktop backends and compares them
pixel by pixel with the validation layer on, which is what keeps them in step.

On Vulkan, tiles are uploaded from a worker thread on a second queue, and the images they go
into are pooled rather than allocated one per tile. Both are on by default and both have a
switch:

```csharp
var vk = (VulkanGlDevice)engine.Device!;
vk.UseTransferQueue = false;   // upload on the drawing thread instead
vk.MaxPooledImages = 0;        // and allocate an image per tile
```

The worker is used only where the graphics queue family offers a second queue; otherwise uploads
go inline. A tile whose pixels have not landed goes on borrowing its coarser ancestor, so nothing
blinks while one is in flight.

The Vulkan control needs its host in Vulkan rendering mode: Avalonia's default ANGLE/Direct3D 11
compositor accepts no Vulkan image handle, so the sample puts Avalonia into
`Win32RenderingMode.Vulkan` itself, and the control says why it cannot start rather than leaving a
blank rectangle.

## On the web

The same engine, compiled to WebAssembly, drawing through WebGL2. Nothing is ported to JavaScript.

```bash
dotnet publish samples/TileRidge.Sample.Web -c Release           # the embeddable control
dotnet publish samples/TileRidge.Sample.Avalonia.Web -c Release  # Avalonia, in the browser
```

Serve the published `wwwroot` from any static web server that sends `application/wasm` for
`.wasm`. There is no server-side .NET requirement. The integration surface is one canvas:

```html
<canvas id="tileridge" style="width:100%; height:100%"></canvas>
<script type="module" src="main.js"></script>
```

```csharp
var view = await TileRidgeView.CreateAsync("tileridge");   // null when there is no WebGL2
view.UseDefaultSources();
view.GoTo(centerX: -13554253, centerY: 5912730, resolution: 24, pitch: 55);
```

`_content/TileRidge.Web/` carries the two JavaScript modules, and module paths resolve relative to
the application base, so mounting the app under `/maps/` works unchanged.

Avalonia's browser backend does not give a custom control a GL context, so the Avalonia sample
keeps its own `<canvas>` and renders its UI beside it, in the same page and the same WebAssembly
module. The two canvases cannot overlap, so panels sit beside the map rather than on top of it.

**Publish, do not build.** `RunAOTCompilation` is honoured by `dotnet publish` and ignored by
`dotnet build`, and a built app runs under the WebAssembly interpreter. Over New York with the
world buildings on, spinning: 15.9 ms a frame interpreted against 4.6 ms compiled, with the
drawing itself at 0.2 ms either way. The browser head waits for C#, not for the graphics card, so
the build type is the single biggest thing about how fast it feels.

`engine.BuildingTiles.BuildStatistics` reports what building the tile geometry costs, per layer.
It is worth watching in the browser, where WebAssembly's single thread means a build happens
between frames rather than beside them. The web sample prints it at the end of its status line.

```csharp
var builds = engine.BuildingTiles.BuildStatistics;     // builds, mean, worst, and the split
engine.BuildingTiles.ResetBuildStatistics();           // so a reading covers a known stretch
```

## Caching

Tiles are cached in memory, sized from the view, and on disk between runs:

```csharp
engine.SetTileSource(MapsuiInterop.OpenStreetMapSource(userAgent).WithDiskCache());
engine.SetTerrainSource(TerrainSource.AwsTerrarium(userAgent).WithDiskCache());
```

The disk cache lives under `%LOCALAPPDATA%\TileRidge\tiles` (or the XDG equivalent), one folder per
source, with a size ceiling and an age limit. Not every service permits caching, so it is opt-in
per source rather than global.

## Architecture

```
TileRidge.Core                     no UI dependency; fully testable
├── Camera/MapCamera           centre, resolution, bearing + pitch; view/projection matrices
├── Camera/CameraGeometry      screen↔ground rays, ground footprint, per-point resolution
├── Camera/CameraAnimator      eased transitions between perspectives
├── Tiles/TilePyramid          quadtree descent → per-tile level of detail, budgeted
├── Tiles/TileLoader           async fetch + Skia decode off-thread, cancellation, dedupe
├── Rendering/TileRenderer     one shared unit quad, per-tile uniforms, coarse→fine
├── Rendering/TileTextureStore GPU textures with LRU eviction
├── Terrain/                   Terrarium decode, height tiles, meshes, gradients
├── Scene/                     buildings, movers, markers, shapes, models — all instanced
├── Gl/IGlDevice               the whole GPU surface, implemented three times
└── Interop/MapsuiInterop      Viewport ↔ camera, Mapsui/BruTile sources
```

Tiles are selected per-tile rather than per-level: fine near the viewer, coarse towards the
horizon, within a budget scaled to the viewport.

## Running the samples

```bash
dotnet run --project samples/TileRidge.Sample.Avalonia
dotnet run --project samples/TileRidge.Sample.Wpf
dotnet run --project samples/TileRidge.Sample.Avalonia.Vulkan
```

Each opens on an aerial basemap with terrain on. The control panel is one scrolling column:
**Presets** at the top sets most of it in a single choice -- Low for bare terrain, Medium for the
everyday map, High for everything the renderer can draw -- and touching any switch below puts it
to Custom. The sun and the time of day are left out of it. Every control has a tooltip, and the
whole panel hides.

### Planets

```bash
dotnet run --project samples/TileRidge.Sample.Planets
```

![Mars, read back off the card](docs/planets-mars.png)

Another world in the same renderer, on Vulkan. Pick a body, drag to look around it, pull back
until it rolls up into a sphere. No buildings, no roads, no weather, because none of them is on
any of these worlds - what is left is the pyramid, the camera and the globe. Names come from the
IAU gazetteer and sit on the surface itself, so one goes round the limb with the ground it
belongs to.

### Miami

```bash
dotnet run --project samples/TileRidge.Sample.Miami -- path/to/models
```

![A chase along Collins Avenue, with the crowd on the pavements](docs/miami.jpg)

South Beach on Vulkan, with no controls at all: the card is asked what it can manage and that is
what runs, and the map goes no further than Miami. Police cars chase sports cars round a loop of
Ocean Drive and Collins Avenue, several hundred people walk the pavements, and the light bars on
the police cars throw red and blue across the road and up the buildings.

The cars are driven rather than wound round: a speed profile worked out from the shape of the
road decides what each corner allows, and every car on the route brakes into it and accelerates
out — about 74 km/h down Collins and 19 through the tightest turn.

It is there to show the two ways of putting your own things on the map side by side. The four cars
are named and are moved where they stand, one `MoveTo` each; the crowd has no names and goes over
as blocks of copies, one `InstanceSet` per figure.

The models are not included. Point it at a folder holding `red-sports-car.glb`,
`blue-sports-car.glb`, `black-and-white-police-car.glb`, `man-in-business-suit.glb`,
`realistic-man.glb` and `police-officer-character.glb` and it reads those, splitting each one's
texture into twelve colours; with no folder, or for any file it cannot find, it builds its own
shapes instead. The one in uniform is kept out of the crowd and used only for the two officers
who get out of the police cars.

## Building and checking

```bash
dotnet build TileRidge.sln -c Release
dotnet test TileRidge.sln
dotnet run --project tools/TileRidge.Shoot -- shots           # offscreen render checks
dotnet run --project tools/TileRidge.VulkanCheck -c Release   # Vulkan against OpenGL
dotnet pack TileRidge.sln -c Release -o artifacts/nuget
```

`TileRidge.Core.Tests` covers the camera (including parity with Mapsui at pitch 0), tile selection
and budgets, terrain, shapes and the loader's retry behaviour. `TileRidge.Avalonia.Tests` uses
`Avalonia.Headless` to drive real pointer input with no window on screen. `TileRidge.Shoot` renders
headlessly and asserts what a clean build cannot — that terrain changes the picture, that
exaggeration 0 collapses back to exactly the flat plane, that a north-west light brightens the
north-west face — and writes the PNGs so a rendering change can be reviewed as images.

## Requirements

.NET 9 · Mapsui 5.3 · BruTile 6.0 · Silk.NET 2.23 · SkiaSharp 4.151 · Avalonia 12.2 ·
OpenTK.GLWpfControl 4.3

The libraries and the desktop samples build on the .NET 9 SDK alone. Three things need more:

- **The web heads** target `net10.0-browser`, so they need the **.NET 10 SDK** and the
  `wasm-tools` workload — `dotnet workload install wasm-tools`, which wants an elevated prompt on
  Windows. Without it those two projects fail to restore and the solution build stops.
- **`TileRidge.Render`** is packaged as one .NET tool per platform, which needs the **.NET 10 SDK**
  to install. Running it from the repository needs only .NET 9.
- **`tools/TileRidge.VulkanCheck`** needs the Vulkan SDK's validation layer
  (`VK_LAYER_KHRONOS_validation`). Running the Vulkan *renderer* needs only a Vulkan driver;
  ray-traced shadows additionally need `VK_KHR_ray_query`, and fall back cleanly without it.

SkiaSharp is on 4.151.2 deliberately: `Avalonia.Browser` requires it, and a WebAssembly app can
link only one SkiaSharp native build, so the desktop uses the same one.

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
  Both strings are constants on `Basemaps`; display them wherever the tiles are shown.
- Sentinel-2 cloudless by [EOX IT Services](https://cloudless.eox.at/), CC BY 4.0, containing
  modified Copernicus Sentinel data.
- Canadian basemaps from Natural Resources Canada under the
  [Open Government Licence – Canada](https://open.canada.ca/en/open-government-licence-canada).
- Building footprints, heights and street centrelines from
  [OpenStreetMap](https://www.openstreetmap.org/copyright) contributors, under the
  [Open Database Licence](https://opendatacommons.org/licenses/odbl/). Streamed buildings come
  from [OpenFreeMap](https://openfreemap.org/), built with
  [OpenMapTiles](https://openmaptiles.org/) from the same data; the required string is
  `BuildingSources.OpenFreeMapAttribution`.
- Elevation from [AWS Terrain Tiles](https://registry.opendata.aws/terrain-tiles/), carrying data
  from SRTM, GMTED2010, NED, Natural Earth and others.
- Place names from [GeoNames](https://www.geonames.org/), CC BY 4.0.

## Tile usage

The samples use public tile services. OpenStreetMap's is volunteer-funded and has a
[tile usage policy](https://operations.osmfoundation.org/policies/tiles/). Esri's basemaps are
reached here through keyless endpoints; **check Esri's current terms of use yourself before
relying on them** — this project makes no claim about what they permit. All of them are fine for
development; use your own tile source or a commercial provider for anything real.

Always pass a user agent that identifies **your application** — never the person using it.
