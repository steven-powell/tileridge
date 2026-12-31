using System.Diagnostics;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.Windowing;
using SkiaSharp;
using TileRidge;
using TileRidge.Camera;
using TileRidge.Data;
using TileRidge.Interop;
using System.Text;
using System.Globalization;
using TileRidge.Scene;
using TileRidge.Terrain;
using TileRidge.Gl;
using TileRidge.Geo;
using TileRidge.Tiles;
using TileRidge.ModelFiles;

// Renders the map offscreen and writes PNGs, so rendering changes can be reviewed as images.
// Amsterdam is flat, so terrain is exercised over Mount Rainier: a flat-ground bug there is
// obvious, whereas every Amsterdam shot would pass with terrain entirely broken.

var outDir = args.Length > 0 ? args[0] : "shots";
Directory.CreateDirectory(outDir);
const int width = 900, height = 600;

static (double X, double Y) ToMercator(double lon, double lat)
{
    const double r = 6378137.0;
    return (lon * Math.PI / 180.0 * r, r * Math.Log(Math.Tan(Math.PI / 4 + lat * Math.PI / 360.0)));
}

var amsterdam = (X: 544000.0, Y: 6868000.0);
var rainier = ToMercator(-121.7603, 46.8523);
// On the steep south flank, not the summit: zoomed in here the eye sits close to the reference
// plane, so nearby ground can rise past it.
var rainierFlank = ToMercator(-121.7360, 46.8300);
var manhattan = ToMercator(-73.9855, 40.7580);      // dense roads, deep imagery coverage
var midAtlantic = ToMercator(-40.0, 30.0);          // open ocean: no imagery at any depth

var options = WindowOptions.Default with
{
    Size = new Vector2D<int>(width, height),
    IsVisible = false,
    Title = "TileRidge.Shoot",
    API = new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.Default, new APIVersion(3, 3)),
    PreferredDepthBufferBits = 24,
};

using var window = Window.Create(options);
window.Initialize();
if (window.GLContext is null) { Console.Error.WriteLine("no GL context"); return 1; }
window.GLContext.MakeCurrent();
var gl = GL.GetApi(window.GLContext);

using var engine = new TileRidgeEngine();
engine.InitializeGl(gl);
Console.WriteLine($"GL: {engine.Capabilities}");

const string ua = "TileRidge-Shoot/0.1 (+https://github.com/steven-powell/tileridge)";
engine.SetTileSource(MapsuiInterop.OpenStreetMapSource(ua));
engine.SetTerrainSource(TerrainSource.AwsTerrarium(ua));
engine.Camera.MaxPitch = 70;

var shots = new List<(string name, (double X, double Y) at, double res, double pitch, ProjectionMode mode, bool terrain, double exaggeration)>
{
    ("00-flat-2d",        amsterdam, 19.1, 0,  ProjectionMode.Orthographic, false, 0),
    ("03-tilt45",         amsterdam, 19.1, 45, ProjectionMode.Perspective,  false, 0),
    ("04-tilt60",         amsterdam, 19.1, 60, ProjectionMode.Perspective,  false, 0),
    ("10-rainier-flat",   rainier,   24.0, 60, ProjectionMode.Perspective,  false, 0),
    ("11-rainier-x1",     rainier,   24.0, 60, ProjectionMode.Perspective,  true,  1.0),
    ("12-rainier-x2",     rainier,   24.0, 60, ProjectionMode.Perspective,  true,  2.0),
    ("13-rainier-x0",     rainier,   24.0, 60, ProjectionMode.Perspective,  true,  0.0),
    ("14-rainier-2d",     rainier,   24.0, 0,  ProjectionMode.Orthographic, true,  1.0),
    ("15-rainier-2d-off", rainier,   24.0, 0,  ProjectionMode.Orthographic, false, 0),
    ("16-steep-2d-x3",    rainierFlank, 3.0, 0,  ProjectionMode.Orthographic, true, 3.0),
    ("17-steep-60-x3",    rainierFlank, 3.0, 60, ProjectionMode.Perspective,  true, 3.0),
};

int failures = 0;
foreach (var (name, at, res, pitch, mode, terrain, exaggeration) in shots)
{
    engine.Camera.CenterX = at.X;
    engine.Camera.CenterY = at.Y;
    engine.Camera.Resolution = res;
    engine.Camera.Projection = mode;
    engine.Camera.Pitch = pitch;
    engine.SetTerrainEnabled(terrain);
    engine.TerrainOptions.Exaggeration = exaggeration;

    FrameStats stats = default;
    var sw = Stopwatch.StartNew();
    int stable = 0;
    while (sw.Elapsed < TimeSpan.FromSeconds(40) && stable < 14)
    {
        stats = engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
        bool complete = stats.TilesInFlight == 0 && stats.TilesUploaded == 0 && stats.TilesDrawn >= stats.TilesSelected;
        stable = complete ? stable + 1 : 0;
        Thread.Sleep(40);
    }

    gl.Finish();
    var path = Path.Combine(outDir, name + ".png");
    SavePng(gl, width, height, path);

    var coverage = Coverage(path);
    Console.WriteLine($"{name,-18} {stats}  ground={engine.Camera.GroundHeight,8:F0}u  -> {Path.GetFileName(path)}  content={coverage:P1}");
    if (coverage < 0.5) { Console.Error.WriteLine($"  !! {name}: only {coverage:P1} of the frame has map content"); failures++; }
}

// ---- on-demand parity ----
// Both hosts draw only when something asks them to. A continuous loop hides any work that is
// capped per frame but never requests the next one, so these shots drive the engine the way a
// real host does: render once, then only when InvalidateRequested fires.

bool dirty = true;
engine.InvalidateRequested += () => Volatile.Write(ref dirty, true);

int SettleOnDemand(int maxSeconds = 45)
{
    var clock = Stopwatch.StartNew();
    int idle = 0, frames = 0;
    while (clock.Elapsed < TimeSpan.FromSeconds(maxSeconds) && idle < 40)
    {
        if (Volatile.Read(ref dirty))
        {
            Volatile.Write(ref dirty, false);
            engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
            frames++;
            idle = 0;
        }
        else idle++;
        Thread.Sleep(25);
    }
    gl.Finish();
    return frames;
}

// Settling once can return while tiles are still arriving, which makes any baseline taken from
// it meaningless. Keep going until nothing is in flight.
int SettleFully(int rounds = 8, int secondsEach = 30)
{
    int frames = 0;
    for (int i = 0; i < rounds; i++)
    {
        frames += SettleOnDemand(secondsEach);
        if (engine.LastFrame.TilesInFlight == 0) break;
        Volatile.Write(ref dirty, true);
    }
    return frames;
}

engine.Camera.CenterX = rainier.X; engine.Camera.CenterY = rainier.Y;
engine.Camera.Resolution = 24; engine.Camera.Projection = ProjectionMode.Perspective;
engine.Camera.Pitch = 60;
engine.SetTerrainEnabled(true);
engine.TerrainOptions.Exaggeration = 1.0;

engine.ClearCache();
Volatile.Write(ref dirty, true);
SettleOnDemand();
SavePng(gl, width, height, Path.Combine(outDir, "20-ondemand-x1.png"));
Console.WriteLine($"20-ondemand-x1     {engine.LastFrame}  meshes={engine.TerrainMeshCount}");
var meshesAfterLoad = engine.TerrainMeshCount;
var tilesAfterLoad = engine.LastFrame.TilesSelected;   // captured now, not at the end of the run

// Now do what the samples do when the controls are touched.
int Toggle(Action act) { act(); return SettleOnDemand(15); }
Console.WriteLine($"   terrain off: {Toggle(() => engine.SetTerrainEnabled(false))} frames, meshes={engine.TerrainMeshCount}");
var offFrames = Toggle(() => engine.SetTerrainEnabled(true));
// Measured here, immediately after the toggle settles: later activity would quietly repair a
// stall and hide it. This is the exact moment a user sees after pressing T in the samples.
var meshesAfterToggle = engine.TerrainMeshCount;
var tilesAfterToggle = engine.LastFrame.TilesSelected;
Console.WriteLine($"   terrain on : {offFrames} frames, meshes={meshesAfterToggle} of {tilesAfterToggle} tiles");
foreach (var e in new[] { 1.2, 1.6, 2.0, 1.0 })
{
    engine.TerrainOptions.Exaggeration = e;
    Volatile.Write(ref dirty, true);
    SettleOnDemand(10);
}
var meshesAfterExaggeration = engine.TerrainMeshCount;
SavePng(gl, width, height, Path.Combine(outDir, "21-ondemand-toggled.png"));
Console.WriteLine($"21-ondemand-toggled {engine.LastFrame}  meshes={engine.TerrainMeshCount}");

// ---- aerial basemap and the road overlay ----
// Selection runs against the basemap, so the overlay has to cover the same tiles despite ending
// at a shallower level and loading through a second, independent pipeline.
Console.WriteLine();
engine.SetTileSource(Basemaps.EsriWorldImagery(ua));
engine.ClearCache();
engine.Camera.CenterX = manhattan.X; engine.Camera.CenterY = manhattan.Y;
engine.Camera.Resolution = 2.0; engine.Camera.Projection = ProjectionMode.Perspective;
engine.Camera.Pitch = 55;
// Terrain stays off until the overlay has been measured. A terrain mesh rebuild asks for a frame
// of its own, and those spare frames would carry a stalled overlay to completion and hide the
// very thing the coverage check is for.
engine.SetTerrainEnabled(false);
engine.TerrainOptions.Exaggeration = 1.0;
Volatile.Write(ref dirty, true);
SettleFully();
var aerialNoRoads = Path.Combine(outDir, "30-aerial-noroads.png");
SavePng(gl, width, height, aerialNoRoads);
Console.WriteLine($"30-aerial-noroads  {engine.LastFrame}  baseFailed={engine.BaseLayer.FailedCount}");
Histogram("terrain off");

void Histogram(string label)
{
    var levels = new SortedDictionary<int, int>();
    foreach (var t in engine.SelectedTiles) levels[t.Key.Level] = levels.GetValueOrDefault(t.Key.Level) + 1;
    Console.WriteLine($"   levels [{label}] relief={engine.Camera.ReliefRange:F0} ground={engine.Camera.GroundHeight:F0}: "
        + string.Join(" ", levels.Select(kv => $"z{kv.Key}={kv.Value}")));
}
var aerialDrawn = engine.LastFrame.TilesDrawn;

var roadsSource = Basemaps.EsriWorldTransportation(ua);
engine.SetOverlaySource(roadsSource);
// One kick, then a pure on-demand settle with no further prodding: the basemap is loaded and
// silent, so if the overlay does not ask for its own frames it will stop part-loaded. Re-kicking
// here would quietly repair exactly the stall this is meant to catch.
Volatile.Write(ref dirty, true);
var roadFrames = SettleOnDemand();
var aerialRoads = Path.Combine(outDir, "31-aerial-roads.png");
SavePng(gl, width, height, aerialRoads);
Console.WriteLine($"31-aerial-roads    {engine.LastFrame}  settled in {roadFrames} frames");
var roadsCovered = engine.LastFrame.TilesWithOverlay;
var roadsDrawn = engine.LastFrame.TilesDrawn;

// Now the picture everyone actually wants to look at: roads following 3D ground.
engine.SetTerrainEnabled(true);
Volatile.Write(ref dirty, true);
SettleFully();
SavePng(gl, width, height, Path.Combine(outDir, "35-aerial-roads-terrain.png"));
Console.WriteLine($"35-roads-on-terrain {engine.LastFrame}  baseFailed={engine.BaseLayer.FailedCount}");
Console.WriteLine($"   phases: {engine.LastFrame.Phases}");

// Repeat a settled frame a few times to get a steady-state cost with nothing to load.
{
    var times = new List<double>();
    for (int i = 0; i < 20; i++)
    {
        var st = engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
        times.Add(st.FrameMs);
    }
    times.Sort();
    Console.WriteLine($"   settled frame: median {times[times.Count / 2]:F2} ms over 20 frames, " +
                      $"phases {engine.LastFrame.Phases}");
}
Histogram("terrain on");

var terrainOnDeepest = engine.SelectedTiles.Max(t => t.Key.Level);
var terrainOnFailed = engine.BaseLayer.FailedCount;

// Opacity is a draw-time uniform. Changing it must not drop or refetch a single tile: the slider
// in both samples used to re-set the source, which cleared the whole overlay cache on every tick.
var ovBefore = engine.LastFrame.OverlayTexturesCached;
var coveredBefore = engine.LastFrame.TilesWithOverlay;
engine.OverlayOpacity = 0.5f;
// Re-setting the very same source is what the opacity slider used to do on every tick. It must
// be a no-op; otherwise each tick drops the whole overlay cache and refetches it from Esri —
// and, because the loader owns its source, hands back a disposed one.
engine.SetOverlaySource(roadsSource);
Volatile.Write(ref dirty, true);
SettleOnDemand(8);
var ovAfterOpacity = engine.LastFrame.OverlayTexturesCached;
var coveredAfterOpacity = engine.LastFrame.TilesWithOverlay;
engine.OverlayOpacity = 1f;
Console.WriteLine($"   opacity + same-source re-set: overlay textures {ovBefore} -> {ovAfterOpacity}, covered {coveredBefore} -> {coveredAfterOpacity}");

// Turning roads off and on again must come back fully covered, with a source that still works
// after the previous loader disposed the old one.
engine.ClearOverlaySource();
Volatile.Write(ref dirty, true);
SettleOnDemand(8);
var coveredWithRoadsOff = engine.LastFrame.TilesWithOverlay;
engine.SetOverlaySource(Basemaps.EsriWorldTransportation(ua));
Volatile.Write(ref dirty, true);
SettleOnDemand();
var coveredAfterToggle = engine.LastFrame.TilesWithOverlay;
var drawnAfterToggle = engine.LastFrame.TilesDrawn;
Console.WriteLine($"   roads off/on: covered {coveredWithRoadsOff} off, {coveredAfterToggle} of {drawnAfterToggle} back on");

// Past level 19 Esri serves fully transparent road tiles, so the overlay must stretch its
// deepest level rather than lose the roads entirely.
engine.Camera.Resolution = 0.12;     // beyond level 19
Volatile.Write(ref dirty, true);
SettleOnDemand();
var deepRoads = Path.Combine(outDir, "32-aerial-roads-deep.png");
SavePng(gl, width, height, deepRoads);
Console.WriteLine($"32-roads-past-z19  {engine.LastFrame}");
var deepCovered = engine.LastFrame.TilesWithOverlay;
var deepDrawn = engine.LastFrame.TilesDrawn;

// Open ocean past level 13: every imagery request there comes back as the grey "no data"
// placeholder with a 200 status. Shot twice — with the filter and without — because the deep
// ocean tile it should fall back to is almost the same colour as the background, so only the
// difference between the two proves the filter is doing anything.
engine.ClearOverlaySource();
engine.Camera.CenterX = midAtlantic.X; engine.Camera.CenterY = midAtlantic.Y;
engine.Camera.Resolution = 2.0;
engine.SetTerrainEnabled(false);

engine.SetTileSource(Basemaps.EsriWorldImagery(ua, rejectPlaceholders: false));
engine.ClearCache();
Volatile.Write(ref dirty, true);
SettleFully();
var oceanUnfiltered = Path.Combine(outDir, "33-ocean-unfiltered.png");
SavePng(gl, width, height, oceanUnfiltered);
var greyUnfiltered = PlaceholderGrey(oceanUnfiltered);
Console.WriteLine($"33-ocean-unfiltered {engine.LastFrame}  placeholder grey={greyUnfiltered:P1}");

engine.SetTileSource(Basemaps.EsriWorldImagery(ua));
engine.ClearCache();
// Pure on-demand again. Every tile here is a rejected placeholder, so the only thing that can
// drive the fallback to coarser imagery is the engine asking for a frame after a failure.
Volatile.Write(ref dirty, true);
SettleOnDemand();
var ocean = Path.Combine(outDir, "34-ocean-filtered.png");
SavePng(gl, width, height, ocean);
var oceanDrawn = engine.LastFrame.TilesDrawn;
var greyFiltered = PlaceholderGrey(ocean);
Console.WriteLine($"34-ocean-filtered  {engine.LastFrame}  placeholder grey={greyFiltered:P1}");

// ---- relief shading ----
// On a flat-coloured basemap, where the imagery carries no lighting of its own. Shot straight
// down so the result is shading alone, with no silhouette to confuse it.
Console.WriteLine();
engine.ClearOverlaySource();
engine.SetTileSource(MapsuiInterop.OpenStreetMapSource(ua));
engine.ClearCache();
engine.Camera.CenterX = rainier.X; engine.Camera.CenterY = rainier.Y;
engine.Camera.Resolution = 24; engine.Camera.Projection = ProjectionMode.Orthographic;
engine.Camera.Pitch = 0; engine.Camera.Bearing = 0;
engine.SetTerrainEnabled(true);
engine.TerrainOptions.Exaggeration = 1.0;
engine.HillshadeStrength = 0;
Volatile.Write(ref dirty, true);
SettleFully();
var shadeOff = Path.Combine(outDir, "40-shade-off.png");
SavePng(gl, width, height, shadeOff);
var meshesBeforeShade = engine.TerrainMeshCount;
Console.WriteLine($"40-shade-off       {engine.LastFrame}  meshes={meshesBeforeShade}");

// Strength is a uniform. Changing it must produce a frame on its own and rebuild nothing.
engine.HillshadeStrength = 0.75;
var shadeFrames = SettleOnDemand(10);
var shadeNw = Path.Combine(outDir, "41-shade-nw.png");
SavePng(gl, width, height, shadeNw);
var meshesAfterShade = engine.TerrainMeshCount;
Console.WriteLine($"41-shade-nw        {engine.LastFrame}  meshes={meshesAfterShade}  settled in {shadeFrames} frames");
var (nwLight, seLight) = Quadrants(shadeNw);
Console.WriteLine($"   NW light: nw={nwLight:F1} se={seLight:F1}");
var blownOff = Clipping(shadeOff);
var blownOn = Clipping(shadeNw);
Console.WriteLine($"   clipping: unshaded {blownOff.High:P2} white / {blownOff.Low:P2} black, shaded {blownOn.High:P2} / {blownOn.Low:P2}");

// Same relief, light from the opposite side: the bright and dark sides must swap.
engine.SetLight(135, 45);
SettleOnDemand(10);
var shadeSe = Path.Combine(outDir, "42-shade-se.png");
SavePng(gl, width, height, shadeSe);
var (nwDark, seDark) = Quadrants(shadeSe);
Console.WriteLine($"   SE light: nw={nwDark:F1} se={seDark:F1}");
engine.SetLight(315, 45);

// Back to zero: must return to exactly the unshaded picture.
engine.HillshadeStrength = 0;
SettleOnDemand(10);
var shadeZero = Path.Combine(outDir, "43-shade-zero.png");
SavePng(gl, width, height, shadeZero);

// Steep ground at close range, where any elevation-tile seam would show as a straight line.
engine.HillshadeStrength = 1.0;
engine.Camera.CenterX = rainierFlank.X; engine.Camera.CenterY = rainierFlank.Y;
engine.Camera.Resolution = 8;
Volatile.Write(ref dirty, true);
SettleFully();
var shadeSeams = Path.Combine(outDir, "44-shade-seams.png");
SavePng(gl, width, height, shadeSeams);

// Where do the elevation tiles actually meet on screen? Derived from the keys in use, not
// guessed: the whole point is to look at the one column where the artefact can occur.
var boundaryColumns = new List<int>();
{
    var cols = new SortedSet<int>();
    int demLevel = -1;
    foreach (var t in engine.SelectedTiles)
        if (engine.Terrain.TryGetHeights(t.Key, out var hs)) { cols.Add(hs.Tile.Key.Col); demLevel = hs.Tile.Key.Level; }
    if (demLevel >= 0)
    {
        const double worldSpan = 40075016.685578488;
        double tileSpan = worldSpan / (1 << demLevel);
        foreach (var col in cols)
        {
            var edgeX = -worldSpan / 2 + col * tileSpan;        // this tile's western edge
            var screen = engine.Camera.GroundToScreen(edgeX, engine.Camera.CenterY);
            int sx = (int)Math.Round(screen.X);
            if (sx > 12 && sx < width - 12) boundaryColumns.Add(sx);
        }
    }
}
Console.WriteLine($"   elevation tile boundaries on screen: {(boundaryColumns.Count == 0 ? "none in frame" : string.Join(", ", boundaryColumns.Select(x => $"x={x}")))}");
var boundarySeam = BoundarySeam(shadeSeams, boundaryColumns);
Console.WriteLine($"   step at those columns vs their surroundings: {boundarySeam:F2}x");

// Control: ordinary imagery tile edges that are *not* elevation tile edges. Every tile edge has
// a skirt and a half-pixel height discontinuity regardless of shading, so a step that is just as
// large there is a tile-edge artefact, not an elevation-boundary one.
var plainTileColumns = new List<int>();
{
    const double worldSpan = 40075016.685578488;
    var seen = new SortedSet<int>();
    foreach (var t in engine.SelectedTiles)
    {
        double tileSpan = worldSpan / (1 << t.Key.Level);
        var edgeX = -worldSpan / 2 + t.Key.Col * tileSpan;
        var sx = (int)Math.Round(engine.Camera.GroundToScreen(edgeX, engine.Camera.CenterY).X);
        if (sx > 12 && sx < width - 12 && boundaryColumns.All(b => Math.Abs(b - sx) > 10)) seen.Add(sx);
    }
    plainTileColumns.AddRange(seen);
}
var plainSeam = BoundarySeam(shadeSeams, plainTileColumns);
Console.WriteLine($"   same measure at {plainTileColumns.Count} ordinary tile edges: {plainSeam:F2}x");

// Control: the identical view with shading off. Real terrain and the basemap already contain
// long straight features — glacier edges, ridges, roads — so the score only means something as
// the amount relief shading *adds*.
engine.HillshadeStrength = 0;
SettleOnDemand(8);
var seamsControl = Path.Combine(outDir, "44b-seams-control.png");
SavePng(gl, width, height, seamsControl);
var seamControl = SeamScore(seamsControl);
engine.HillshadeStrength = 1.0;
SettleOnDemand(8);
Console.WriteLine($"44-shade-seams     {engine.LastFrame}  straight-edge score={SeamScore(shadeSeams):F2}");
Histogram("shade seams");
{
    var demLevels = new SortedDictionary<int, int>();
    var demTiles = new HashSet<string>();
    foreach (var t in engine.SelectedTiles)
        if (engine.Terrain.TryGetHeights(t.Key, out var hs))
        {
            demLevels[hs.Tile.Key.Level] = demLevels.GetValueOrDefault(hs.Tile.Key.Level) + 1;
            demTiles.Add(hs.Tile.Key.ToString());
        }
    Console.WriteLine($"   elevation sources: levels " + string.Join(" ", demLevels.Select(kv => $"z{kv.Key}={kv.Value}"))
        + $"  distinct tiles={demTiles.Count} [{string.Join(", ", demTiles)}]");
    var masks = new SortedDictionary<int, int>();
    foreach (var t in engine.SelectedTiles)
        if (engine.Terrain.TryGetHeights(t.Key, out var hs))
            masks[hs.Neighbours.Mask] = masks.GetValueOrDefault(hs.Neighbours.Mask) + 1;
    Console.WriteLine("   neighbour masks: " + string.Join(" ", masks.Select(kv => $"0x{kv.Key:X}={kv.Value}")));
}
var seamScore = SeamScore(shadeSeams);

engine.HillshadeStrength = 0;

// ---- picking against the terrain, not a plane through it ----------------------------------
//
// The unit tests prove the march on a synthetic slope. What they cannot reach is the units
// conversion: elevation arrives in metres and the renderer draws in Mercator-stretched map
// units, and getting that wrong is invisible in a picture while putting every click out by the
// stretch factor — about 1.46x at this latitude. So this runs against the real DEM, on real
// relief, through the engine's own pick.
Console.WriteLine();
engine.SetTileSource(MapsuiInterop.OpenStreetMapSource(ua));
engine.ClearOverlaySource();
engine.Camera.CenterX = rainier.X; engine.Camera.CenterY = rainier.Y;
engine.Camera.Resolution = 8; engine.Camera.Projection = ProjectionMode.Perspective;
engine.Camera.Pitch = 55; engine.Camera.Bearing = 0;
engine.SetTerrainEnabled(true);
engine.TerrainOptions.Exaggeration = 1.0;
engine.ClearCache();
Volatile.Write(ref dirty, true);
SettleFully();

{
    // A point on the flank, far enough from the centre that the plane through the centre's
    // elevation is demonstrably the wrong surface there.
    var targetX = rainier.X + 1800;
    var targetY = rainier.Y + 2600;
    var metres = engine.Terrain.SampleHeightMetres(targetX, targetY);
    var units = TileRidge.Terrain.MercatorElevation.UnitsPerMetre(targetY) * engine.TerrainOptions.Exaggeration;
    Console.WriteLine($"   target elevation {metres?.ToString("F0") ?? "none"} m"
                    + $"  centre {engine.Terrain.SampleHeightMetres(rainier.X, rainier.Y)?.ToString("F0") ?? "none"} m"
                    + $"  unitsPerMetre {units:F3}");

    failures += Check("the DEM covers the pick target", metres is not null, $"{metres?.ToString("F0") ?? "null"} m");

    if (metres is { } m)
    {
        var heightUnits = m * units;
        var projector = new TileRidge.Camera.GroundProjector(engine.Camera);
        var (sx, sy, visible) = projector.ToScreen(targetX, targetY, heightUnits);
        Console.WriteLine($"   projects to ({sx:F1}, {sy:F1}) visible={visible}");
        failures += Check("the target is on screen", visible && sx > 0 && sx < width && sy > 0 && sy < height,
                          $"({sx:F0}, {sy:F0}) in {width}x{height}");

        if (visible)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var hit = engine.ScreenToSurface(sx, sy);
            sw.Stop();
            var plane = engine.Camera.TryScreenToGround(sx, sy);

            var hitErr = hit is null ? double.NaN
                : Math.Sqrt(Math.Pow(hit.Value.Point.X - targetX, 2) + Math.Pow(hit.Value.Point.Y - targetY, 2));
            var planeErr = plane is null ? double.NaN
                : Math.Sqrt(Math.Pow(plane.X - targetX, 2) + Math.Pow(plane.Y - targetY, 2));

            Console.WriteLine($"   terrain pick off by {hitErr:F1} units, plane pick off by {planeErr:F1} units,"
                            + $" pick took {sw.Elapsed.TotalMilliseconds:F2} ms");

            failures += Check("picking recovers a point on real relief from its own pixel",
                              hit is { OnTerrain: true } && hitErr < 60,
                              $"off by {hitErr:F1} units, onTerrain={hit?.OnTerrain}");
            // Without this the check above could pass on a view with no relief worth picking.
            failures += Check("plane picking would have been materially wrong here",
                              planeErr > 200, $"plane was {planeErr:F1} units out");
            failures += Check("a pick is cheap enough to run per drag event",
                              sw.Elapsed.TotalMilliseconds < 20, $"{sw.Elapsed.TotalMilliseconds:F2} ms");
        }
    }

    // Drag and zoom-at-cursor are what the user actually feels, and they use the pick rather
    // than being the pick: each takes one terrain hit and then works on the plane through it.
    // Checking ScreenToSurface alone would leave both of them untested.
    {
        var fromS = (X: width * 0.42, Y: height * 0.74);
        var toS = (X: width * 0.58, Y: height * 0.60);

        var before = engine.ScreenToSurface(fromS.X, fromS.Y);
        if (before is { } b0)
        {
            var moved = engine.Drag(fromS, toS);
            var after = new TileRidge.Camera.GroundProjector(engine.Camera)
                .ToScreen(b0.Point.X, b0.Point.Y, b0.HeightUnits);
            var dragErr = Math.Sqrt(Math.Pow(after.X - toS.X, 2) + Math.Pow(after.Y - toS.Y, 2));
            Console.WriteLine($"   drag: grabbed ({fromS.X:F0},{fromS.Y:F0}) -> released ({toS.X:F0},{toS.Y:F0}),"
                            + $" the grabbed ground now draws at ({after.X:F1},{after.Y:F1}), off by {dragErr:F2} px");
            failures += Check("dragging puts the grabbed ground under the cursor on terrain",
                              moved && dragErr < 1.0, $"off by {dragErr:F2} px");
        }
        else failures += Check("drag had a surface to grab", false, "no hit under the grab point");

        // Zoom at the cursor: the ground under the pointer must not move.
        var cursor = (X: width * 0.63, Y: height * 0.66);
        var anchorBefore = engine.ScreenToSurface(cursor.X, cursor.Y);
        if (anchorBefore is { } a0)
        {
            engine.ZoomAt(0.5, cursor.X, cursor.Y);
            var back = new TileRidge.Camera.GroundProjector(engine.Camera)
                .ToScreen(a0.Point.X, a0.Point.Y, a0.HeightUnits);
            var zoomErr = Math.Sqrt(Math.Pow(back.X - cursor.X, 2) + Math.Pow(back.Y - cursor.Y, 2));
            Console.WriteLine($"   zoom: anchored at ({cursor.X:F0},{cursor.Y:F0}), after zooming in 2x it draws at"
                            + $" ({back.X:F1},{back.Y:F1}), off by {zoomErr:F2} px");
            failures += Check("zooming keeps the ground under the cursor on terrain",
                              zoomErr < 1.0, $"off by {zoomErr:F2} px");
            engine.ZoomAt(2.0, cursor.X, cursor.Y);
        }
        else failures += Check("zoom had a surface to anchor to", false, "no hit under the cursor");

        // Put the view back where the rest of this section expects it.
        engine.Camera.CenterX = rainier.X; engine.Camera.CenterY = rainier.Y;
        engine.Camera.Resolution = 8;
        Volatile.Write(ref dirty, true);
        SettleFully();
    }

    // With terrain off, picking must be bit-identical to the plane it always was.
    engine.SetTerrainEnabled(false);
    Volatile.Write(ref dirty, true);
    SettleFully();
    var offHit = engine.ScreenToSurface(width * 0.5, height * 0.72);
    var offPlane = engine.Camera.TryScreenToGround(width * 0.5, height * 0.72);
    failures += Check("with terrain off, picking is exactly the plane it always was",
                      offHit is not null && offPlane is not null
                        && Math.Abs(offHit.Value.Point.X - offPlane.X) < 1e-9
                        && Math.Abs(offHit.Value.Point.Y - offPlane.Y) < 1e-9,
                      offHit is null || offPlane is null ? "one was null"
                        : $"dx={offHit.Value.Point.X - offPlane.X:E2} dy={offHit.Value.Point.Y - offPlane.Y:E2}");
    engine.SetTerrainEnabled(true);
}

// ---- streamed 3D buildings -----------------------------------------------------------------
//
// Footprints fetched as vector tiles, so a city exists wherever the source has data rather than
// only where somebody baked a file. Over Manhattan, where nothing is baked.
Console.WriteLine();
{
    var midtown = ToMercator(-73.9855, 40.7580);
    engine.SetTileSource(MapsuiInterop.OpenStreetMapSource(ua));
    engine.ClearOverlaySource();
    engine.Camera.CenterX = midtown.X; engine.Camera.CenterY = midtown.Y;
    engine.Camera.Resolution = 2; engine.Camera.Projection = ProjectionMode.Perspective;
    engine.Camera.Pitch = 55; engine.Camera.Bearing = 20;
    engine.SetTerrainEnabled(true);
    engine.Scene = null;                       // the baked district must not be what we are seeing
    Volatile.Write(ref dirty, true);
    SettleFully();

    var noBuildings = Path.Combine(outDir, "80-manhattan-flat.png");
    SavePng(gl, width, height, noBuildings);

    // Blocking rather than awaiting, deliberately. A console program has no synchronization
    // context, so an await resumes on a thread pool thread — and GLFW's context belongs to the
    // thread that made it, so the next GL call threw "cannot query entry point without a current
    // context". The samples do not have this problem: Avalonia and WPF both post the continuation
    // back to the UI thread, which is their GL thread.
    var source = BuildingSources.OpenFreeMapAsync(ua).GetAwaiter().GetResult();
    failures += Check("the building tile URL resolves from TileJSON", source is not null,
                      source is null ? "no source" : "resolved");

    if (source is not null)
    {
        engine.SetBuildingSource(source);
        Volatile.Write(ref dirty, true);
        SettleFully();

        var withBuildings = Path.Combine(outDir, "81-manhattan-buildings.png");
        SavePng(gl, width, height, withBuildings);
        var layer = engine.BuildingTiles;
        Console.WriteLine($"81-manhattan       {engine.LastFrame}");
        Console.WriteLine($"   {layer.BuildingCount} buildings in {layer.ResidentTiles} tiles,"
                        + $" asked {layer.RequestCount}, absent {layer.NotFoundCount}, in flight {layer.InFlight}");

        failures += Check("buildings arrive over a city with nothing baked",
                          layer.BuildingCount > 2000 && layer.ResidentTiles > 0,
                          $"{layer.BuildingCount} buildings in {layer.ResidentTiles} tiles");
        // An image diff alone would pass on a single stray wall; the count above and the diff
        // below together say a skyline was drawn.
        failures += Check("the buildings change the picture substantially",
                          Diff(noBuildings, withBuildings) > 8.0,
                          $"diff = {Diff(noBuildings, withBuildings):F2}");
        failures += Check("no building tile was asked for twice over",
                          layer.RequestCount <= layer.ResidentTiles + 4,
                          $"asked {layer.RequestCount} for {layer.ResidentTiles} tiles");

        // Wall shading: with it off the walls flatten, so the picture must change.
        var shadeWas = engine.BuildingBaseShadeMetres;
        engine.BuildingBaseShadeMetres = 0;
        Volatile.Write(ref dirty, true);
        SettleOnDemand();
        var noShade = Path.Combine(outDir, "82-buildings-unshaded.png");
        SavePng(gl, width, height, noShade);
        engine.BuildingBaseShadeMetres = shadeWas;
        Volatile.Write(ref dirty, true);
        SettleOnDemand();
        failures += Check("wall shading changes how the buildings read",
                          Diff(withBuildings, noShade) > 0.4,
                          $"diff shaded vs unshaded = {Diff(withBuildings, noShade):F2}");

        // Standing still must not keep asking for tiles, and the page must go quiet.
        var askedBefore = layer.RequestCount;
        var frames = SettleOnDemand();
        Console.WriteLine($"   settled in {frames} frames; asked {layer.RequestCount - askedBefore} more tiles");
        failures += Check("a settled view stops asking for building tiles",
                          layer.RequestCount == askedBefore,
                          $"{layer.RequestCount - askedBefore} more requests while standing still");

        // A tile built before its elevation arrives keeps its footprints and is rebuilt once the
        // ground shows up. Tiles near the horizon never get elevation — they sit inside the visible
        // extent but outside the selected tiles it is requested for — so a retry that is not gated
        // on the heightfield having moved runs for as long as the tile stays resident. Measured at
        // 604 rebuilds of one tile in nine seconds, a full extrude of 1,224 footprints each time,
        // on the thread that has to finish the frame. Nothing in an image shows it: the buildings
        // look right throughout, the frame is just four times slower.
        //
        // Denver, not Manhattan: at sea level a tile that silently fell back to ground zero would
        // look perfectly correct, so a city a mile up is the one that can fail honestly.
        {
            var denver = ToMercator(-104.9903, 39.7392);
            engine.Camera.CenterX = denver.X; engine.Camera.CenterY = denver.Y;
            engine.Camera.Resolution = 1.2; engine.Camera.Pitch = 55;
            engine.SetTerrainEnabled(true);
            Volatile.Write(ref dirty, true);
            SettleFully();
            SettleOnDemand();

            var rebuiltBefore = engine.BuildingTiles.RebuildCount;
            var idleFrames = SettleOnDemand();
            var rebuilds = engine.BuildingTiles.RebuildCount - rebuiltBefore;
            Console.WriteLine($"   Denver: {engine.BuildingTiles.BuildingCount} buildings in"
                            + $" {engine.BuildingTiles.ResidentTiles} tiles;"
                            + $" standing still cost {idleFrames} frames and {rebuilds} rebuilds");
            failures += Check("a settled view stops rebuilding building tiles",
                              rebuilds == 0,
                              $"{rebuilds} rebuilds while standing still");

            // And panning must not reintroduce it: a rebuild per tile that gains elevation is the
            // point, a rebuild per frame is the bug. Driven in real time, since the gate turns on
            // elevation arriving.
            var pannedFrom = engine.BuildingTiles.RebuildCount;
            var panClock = Stopwatch.StartNew();
            int panFrames = 0;
            while (panClock.Elapsed < TimeSpan.FromSeconds(8))
            {
                engine.Drag((width / 2.0, height / 2.0), (width / 2.0 - 24, height / 2.0 - 6));
                engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
                panFrames++;
                Thread.Sleep(16);
            }
            var panRebuilds = engine.BuildingTiles.RebuildCount - pannedFrom;
            Console.WriteLine($"   panning Denver for 8s: {panFrames} frames,"
                            + $" {panRebuilds} rebuilds ({panRebuilds / (double)panFrames:F2}/frame),"
                            + $" {engine.BuildingTiles.BuiltCount} built in all");
            failures += Check("panning rebuilds tiles that gained ground, not every tile every frame",
                              panRebuilds < panFrames / 4.0,
                              $"{panRebuilds} rebuilds over {panFrames} frames");
        }

        // Somewhere with no buildings at all must come back empty rather than wrong.
        engine.Camera.CenterX = rainier.X; engine.Camera.CenterY = rainier.Y;
        engine.Camera.Resolution = 2;
        Volatile.Write(ref dirty, true);
        SettleFully();
        Console.WriteLine($"   over Rainier: {engine.BuildingTiles.BuildingCount} buildings"
                        + $" in {engine.BuildingTiles.ResidentTiles} tiles");

        // ---- traffic away from the baked district ----
        //
        // The cars and people in the sample live in one 600-metre box in Amsterdam. This drives
        // them from the roads that arrive with the very tiles the buildings came from, so they
        // exist wherever the vector source has data. The thing to prove is not that a scene was
        // built — it is that vehicles reach the picture somewhere the baked file knows nothing
        // about, and that the roads came from the tiles rather than from anywhere else.
        Console.WriteLine();
        engine.Camera.CenterX = midtown.X; engine.Camera.CenterY = midtown.Y;
        // Far enough back to be above the roofs. At 0.5 m/px the camera is down among 300-metre
        // towers and the frame is the inside of a wall, with the streets and everything in them
        // out of sight.
        engine.Camera.Resolution = 0.6;
        // Looking down the avenues rather than across the roofs. Tilted further, Manhattan's own
        // towers hide most of the streets and the traffic with them.
        engine.Camera.Pitch = 28; engine.Camera.Bearing = 20;
        engine.Scene = null;
        engine.Traffic.Enabled = true;
        Volatile.Write(ref dirty, true);
        SettleFully();
        // The roads arrive a tile at a time, and each new tile rebuilds the scene; a few more
        // settles let that come to rest rather than catching it mid-stream.
        for (var i = 0; i < 3; i++) { Volatile.Write(ref dirty, true); SettleFully(); }

        // The reference is taken here, with the traffic switched on and only the vehicles
        // hidden. Taken before switching traffic on it was worthless: turning the roads on
        // throws away every decoded tile and fetches them again, so the whole frame differed
        // and a check for "the traffic changed the picture" passed on 97% of the pixels while
        // not one car existed.
        engine.ShowMovers = false;
        Volatile.Write(ref dirty, true);
        SettleFully();
        var noTraffic = Path.Combine(outDir, "85-manhattan-no-traffic.png");
        SavePng(gl, width, height, noTraffic);

        engine.ShowMovers = true;
        Volatile.Write(ref dirty, true);
        SettleFully();
        var withTraffic = Path.Combine(outDir, "86-manhattan-traffic.png");
        SavePng(gl, width, height, withTraffic);
        var trafficScene = engine.Traffic.Scene;
        Console.WriteLine($"86-manhattan-traffic  {engine.LastFrame}");
        Console.WriteLine($"   {engine.Traffic.StreetCount} roads from"
                        + $" {engine.BuildingTiles.StreetTileCount} tiles,"
                        + $" {trafficScene?.CarCount ?? 0} cars and {trafficScene?.WalkerCount ?? 0} on foot,"
                        + $" {engine.Traffic.Rebuilds} rebuilds");

        failures += Check("roads are read out of the same tiles the buildings came from",
                          engine.Traffic.StreetCount > 20,
                          $"{engine.Traffic.StreetCount} roads from {engine.BuildingTiles.StreetTileCount} tiles");
        var trafficPixels = ChangedPixels(noTraffic, withTraffic);
        Console.WriteLine($"   traffic covers {trafficPixels} px of the frame");
        failures += Check("traffic reaches the picture somewhere nothing was baked",
                          trafficPixels > 1500, $"{trafficPixels} px changed");

        // Switching it off must take the vehicles away again, not leave them stranded.
        engine.Traffic.Enabled = false;
        Volatile.Write(ref dirty, true);
        SettleFully();
        var offAgain = Path.Combine(outDir, "87-manhattan-traffic-off.png");
        SavePng(gl, width, height, offAgain);
        failures += Check("switching the streamed traffic off removes it",
                          engine.Traffic.Scene is null && ChangedPixels(noTraffic, offAgain) < 200,
                          $"scene {(engine.Traffic.Scene is null ? "gone" : "still there")},"
                        + $" {ChangedPixels(noTraffic, offAgain)} px differ from the same view"
                        + " with the vehicles merely hidden");

        // Rebuilding the scene reseeds every vehicle, so a rebuild is a teleport. The trigger is
        // the resident tile count and how far the camera has moved, and tiles arrive constantly
        // while panning — so this counts how often it actually happens rather than assuming the
        // gates are wide enough. Last, because panning moves the camera away from the view every
        // check above was measured against.
        engine.Traffic.Enabled = true;
        Volatile.Write(ref dirty, true);
        SettleFully();
        var rebuildsBefore = engine.Traffic.Rebuilds;
        for (var i = 0; i < 240; i++)
        {
            engine.Drag((width / 2.0, height / 2.0), (width / 2.0 - 6, height / 2.0 - 3));
            engine.RenderFrame(0, width, height, 1.0, 1 / 60.0);
        }
        var rebuildsDuringPan = engine.Traffic.Rebuilds - rebuildsBefore;
        Console.WriteLine($"   panning 240 frames rebuilt the traffic {rebuildsDuringPan} times"
                        + $" (radius {engine.Traffic.BuiltRadiusMetres:F0} m)");
        failures += Check("panning does not reseed the traffic on every tile that arrives",
                          rebuildsDuringPan <= 12,
                          $"{rebuildsDuringPan} rebuilds over 240 frames; each one teleports every vehicle");
        engine.Traffic.Enabled = false;

        engine.SetBuildingSource(null);
        Volatile.Write(ref dirty, true);
        SettleOnDemand();
        failures += Check("clearing the building source releases every tile",
                          engine.BuildingTiles.ResidentTiles == 0,
                          $"{engine.BuildingTiles.ResidentTiles} tiles still resident");
    }
}

// ---- markers ------------------------------------------------------------------------------
//
// Pins go through the same instanced pipeline as the traffic, so the risks are the ones an image
// cannot see: that they draw nothing at all and the basemap looks fine underneath, that they sit
// at the view centre's elevation instead of on the slope they mark, that a click misses them, or
// that having them on screen stops the page ever going quiet.
Console.WriteLine();
engine.Camera.CenterX = rainier.X; engine.Camera.CenterY = rainier.Y;
engine.Camera.Resolution = 8; engine.Camera.Projection = ProjectionMode.Perspective;
engine.Camera.Pitch = 55; engine.Camera.Bearing = 0;
engine.SetTerrainEnabled(true);
Volatile.Write(ref dirty, true);
SettleFully();

{
    var noPins = Path.Combine(outDir, "70-no-markers.png");
    SavePng(gl, width, height, noPins);
    var framesBefore = SettleOnDemand();

    // Three pins across the flank, far enough apart to stand on visibly different ground.
    var pins = new[]
    {
        new TileRidge.Scene.MapMarker(rainier.X - 1500, rainier.Y + 1200, "west"),
        new TileRidge.Scene.MapMarker(rainier.X,        rainier.Y,        "summit"),
        new TileRidge.Scene.MapMarker(rainier.X + 1700, rainier.Y - 900,  "east"),
    };
    engine.Markers.AddRange(pins);
    SettleFully();

    var withPins = Path.Combine(outDir, "71-markers.png");
    SavePng(gl, width, height, withPins);
    Console.WriteLine($"71-markers         {engine.LastFrame}");

    failures += Check("every marker is drawn", engine.LastFrame.MarkersDrawn == pins.Length,
                      $"{engine.LastFrame.MarkersDrawn} of {pins.Length} drawn");
    failures += Check("markers change the picture", Diff(noPins, withPins) > 0.05,
                      $"diff = {Diff(noPins, withPins):F3}");

    // Each pin must stand on its own ground, not on a plane through the view centre.
    var heights = pins.Select(p => p.GroundMetres).ToArray();
    Console.WriteLine("   pin elevations: " + string.Join(", ",
        pins.Select(p => $"{p.Id}={p.GroundMetres?.ToString("F0") ?? "none"} m")));
    failures += Check("every marker found the ground under it", heights.All(h => h is not null),
                      string.Join(", ", heights.Select(h => h?.ToString("F0") ?? "null")));
    var spread = heights.All(h => h is not null)
        ? heights.Max(h => h!.Value) - heights.Min(h => h!.Value) : 0;
    failures += Check("markers stand on their own elevation, not a shared plane", spread > 50,
                      $"{spread:F0} m between the highest and lowest pin");

    // A click on a pin's head must find it; the same click with the pins gone must not.
    {
        var projector = new TileRidge.Camera.GroundProjector(engine.Camera);
        var exaggeration = engine.TerrainOptions.Enabled ? engine.TerrainOptions.Exaggeration : 0.0;
        int hits = 0, misses = 0;
        foreach (var pin in pins)
        {
            if (!engine.Markers.TryHeadPosition(pin, projector, exaggeration, out var hx, out var hy))
            { misses++; continue; }
            var found = engine.MarkerAt(hx, hy);
            if (ReferenceEquals(found, pin)) hits++; else misses++;
            // Well clear of every pin: must hit nothing.
            if (engine.MarkerAt(12, 12) is not null) misses++;
        }
        Console.WriteLine($"   clicks: {hits} pins found by clicking their heads, {misses} misses");
        failures += Check("clicking a pin's head finds that pin", hits == pins.Length && misses == 0,
                          $"{hits} hits, {misses} misses");
    }

    // Where the pins actually drew, read off the frame rather than asked of the code that places
    // them. Both halves matter: the centre proves the hit test aims at the pixels the user sees,
    // and the width proves a pin is the size it was asked to be.
    {
        var blobs = ChangedBlobs(noPins, withPins);
        var projector = new TileRidge.Camera.GroundProjector(engine.Camera);
        var exaggeration = engine.TerrainOptions.Enabled ? engine.TerrainOptions.Exaggeration : 0.0;
        var expectedWidth = 2 * 0.26 * engine.Markers.PixelHeight;      // see Models.Pin

        Console.WriteLine($"   drew {blobs.Count} blobs: " + string.Join(", ",
            blobs.Select(bl => $"({bl.X:F0},{bl.Y:F0}) {bl.Width:F0}px wide, {bl.Pixels}px")));

        int matched = 0;
        double worstOffset = 0, worstWidthError = 0;
        foreach (var pin in pins)
        {
            if (!engine.Markers.TryHeadPosition(pin, projector, exaggeration, out var hx, out var hy)) continue;
            // Nearest blob to where the hit test thinks this pin's head is.
            var near = blobs
                .Select(bl => (bl, d: Math.Sqrt(Math.Pow(bl.X - hx, 2) + Math.Pow(bl.Y - hy, 2))))
                .OrderBy(t => t.d)
                .FirstOrDefault();
            if (near.bl.Pixels == 0) continue;
            worstOffset = Math.Max(worstOffset, near.d);
            worstWidthError = Math.Max(worstWidthError, Math.Abs(near.bl.Width - expectedWidth));
            if (near.d <= 8) matched++;
        }

        Console.WriteLine($"   head position vs drawn blob: worst offset {worstOffset:F1} px,"
                        + $" worst width error {worstWidthError:F1} px (expected {expectedWidth:F1} px wide)");
        failures += Check("the hit test aims at the pixels a pin actually drew",
                          matched == pins.Length && worstOffset <= 8,
                          $"{matched} of {pins.Length} within 8 px, worst {worstOffset:F1} px");
        failures += Check("a pin is drawn the size it was asked to be",
                          worstWidthError <= 4, $"worst width error {worstWidthError:F1} px");
    }

    // The pin count must not depend on the city's switches: markers are not city furniture.
    var moversWere = engine.ShowMovers;
    engine.ShowMovers = false;
    Volatile.Write(ref dirty, true);
    SettleOnDemand();
    failures += Check("markers are unaffected by the traffic switch",
                      engine.LastFrame.MarkersDrawn == pins.Length,
                      $"{engine.LastFrame.MarkersDrawn} of {pins.Length} with movers off");
    engine.ShowMovers = moversWere;

    // Pins do not move, so a page with pins on it must still fall quiet.
    Volatile.Write(ref dirty, true);
    var framesWithPins = SettleOnDemand();
    Console.WriteLine($"   frames to settle: {framesBefore} without pins, {framesWithPins} with them");
    failures += Check("a page with markers on it still goes quiet",
                      framesWithPins <= framesBefore + 3,
                      $"{framesWithPins} frames with pins vs {framesBefore} without");

    engine.Markers.Clear();
    Volatile.Write(ref dirty, true);
    SettleOnDemand();
    failures += Check("clearing the markers stops drawing them", engine.LastFrame.MarkersDrawn == 0,
                      $"{engine.LastFrame.MarkersDrawn} still drawn");
}

// ---- Mapsui's own vector layers ----------------------------------------------------------
//
// Mapsui styles its vector layers with renderers this project does not reimplement, so they are
// rendered by Mapsui into tiles and composited as a third raster layer. What can go wrong is not
// that nothing draws: it is that the tiles are rendered for the wrong extent, in which case the
// polygon lands somewhere off screen and the frame is identical to the one without it.
//
// So the measurement is where the change is. A polygon is placed on the view centre, and the
// middle of the frame must change far more than the edges.
Console.WriteLine();
{
    engine.SetTileSource(MapsuiInterop.OpenStreetMapSource(ua));
    engine.ClearVectorSource();
    engine.ClearOverlaySource();
    engine.ClearCache();
    engine.Camera.CenterX = amsterdam.X; engine.Camera.CenterY = amsterdam.Y;
    engine.Camera.Resolution = 20; engine.Camera.Projection = ProjectionMode.Perspective;
    engine.Camera.Pitch = 45; engine.Camera.Bearing = 0;
    engine.SetTerrainEnabled(false);
    Volatile.Write(ref dirty, true);
    SettleFully();
    var withoutVectors = Path.Combine(outDir, "90-vector-off.png");
    SavePng(gl, width, height, withoutVectors);
    Console.WriteLine($"90-vector-off      {engine.LastFrame}");

    // A Mapsui map of exactly the kind this renderer used to skip: a polygon with a fill and an
    // outline, and a label. Nothing here is a TileLayer, so UnsupportedLayers returns all of it.
    const double half = 1500;
    var ring = new NetTopologySuite.Geometries.LinearRing(
    [
        new NetTopologySuite.Geometries.Coordinate(amsterdam.X - half, amsterdam.Y - half),
        new NetTopologySuite.Geometries.Coordinate(amsterdam.X + half, amsterdam.Y - half),
        new NetTopologySuite.Geometries.Coordinate(amsterdam.X + half, amsterdam.Y + half),
        new NetTopologySuite.Geometries.Coordinate(amsterdam.X - half, amsterdam.Y + half),
        new NetTopologySuite.Geometries.Coordinate(amsterdam.X - half, amsterdam.Y - half),
    ]);
    var zone = new Mapsui.Nts.GeometryFeature(new NetTopologySuite.Geometries.Polygon(ring));
    zone.Styles.Add(new Mapsui.Styles.VectorStyle
    {
        Fill = new Mapsui.Styles.Brush(new Mapsui.Styles.Color(220, 30, 30, 170)),
        Outline = new Mapsui.Styles.Pen(new Mapsui.Styles.Color(0, 0, 0), 4),
    });
    var pin = new Mapsui.Layers.PointFeature(amsterdam.X, amsterdam.Y);
    pin.Styles.Add(new Mapsui.Styles.LabelStyle
    {
        Text = "ZONE A",
        ForeColor = Mapsui.Styles.Color.White,
        BackColor = new Mapsui.Styles.Brush(Mapsui.Styles.Color.Black),
    });

    var mapsuiMap = new Mapsui.Map();
    mapsuiMap.Layers.Add(new Mapsui.Layers.MemoryLayer("zones") { Features = [zone, pin] });

    var unsupported = mapsuiMap.UnsupportedLayers().Count;
    using var vectors = new MapsuiVectorSource(mapsuiMap);
    engine.SetVectorSource(vectors);

    // One kick, then a pure on-demand settle: if the vector layer does not ask for its own
    // frames it stops part-loaded, exactly as the road overlay must.
    Volatile.Write(ref dirty, true);
    var vectorFrames = SettleOnDemand();
    var withVectors = Path.Combine(outDir, "91-vector-on.png");
    SavePng(gl, width, height, withVectors);
    Console.WriteLine($"91-vector-on       {engine.LastFrame}  settled in {vectorFrames} frames, "
                      + $"{vectors.RenderCount} tiles rendered, {vectors.EmptyCount} empty, "
                      + $"{unsupported} layer(s) Mapsui would otherwise have lost");

    var changed = ChangedFraction(withVectors, withoutVectors);
    var centreChanged = ChangedFractionInRegion(withVectors, withoutVectors, 0.30, 0.70);
    var edgeChanged = ChangedFractionInRegion(withVectors, withoutVectors, 0.00, 0.12);
    Console.WriteLine($"   changed: whole frame {changed:P2}, centre {centreChanged:P2}, edge {edgeChanged:P2}");

    failures += Check("Mapsui's vector layers reach the screen",
                      changed > 0.01, $"{changed:P2} of the frame changed");
    failures += Check("the vector tiles land where the geometry is, not somewhere else",
                      centreChanged > edgeChanged * 4 + 0.05,
                      $"centre {centreChanged:P2} against edge {edgeChanged:P2}");
    // Only the tiles the geometry touches may carry one. Let this layer borrow a coarser
    // ancestor the way imagery does and every tile in the frame carries one, because they all
    // fall back to the level-6 stand-in — whose few dark pixels then magnify into a smear
    // sitting nowhere near the polygon. 42 of 42 before, 5 of 42 after.
    failures += Check("only the tiles holding geometry carry a vector texture",
                      engine.LastFrame.TilesWithVector > 0
                      && engine.LastFrame.TilesWithVector < engine.LastFrame.TilesDrawn,
                      $"{engine.LastFrame.TilesWithVector} of {engine.LastFrame.TilesDrawn} tiles carry one");
    failures += Check("empty tiles are never uploaded",
                      vectors.EmptyCount > 0 && engine.LastFrame.VectorTexturesCached < vectors.RenderCount,
                      $"{vectors.EmptyCount} empty of {vectors.RenderCount} rendered, "
                      + $"{engine.LastFrame.VectorTexturesCached} cached");

    // And it comes off again, back to the frame it started from.
    engine.ClearVectorSource();
    Volatile.Write(ref dirty, true);
    SettleFully();
    var removed = Path.Combine(outDir, "92-vector-removed.png");
    SavePng(gl, width, height, removed);
    var afterRemoval = ChangedFraction(removed, withoutVectors);
    Console.WriteLine($"92-vector-removed  {engine.LastFrame}  {afterRemoval:P2} from the original");
    failures += Check("clearing the source takes the vector layer off again",
                      afterRemoval < 0.002, $"{afterRemoval:P2} of pixels still differ");
}

// ---- the compass rose the samples draw through that layer --------------------------------
//
// A compass makes a claim, and the claim is the thing to check: that the red north point is on
// the side of the frame where north actually is. Guessing which way the bearing turns is exactly
// how this would go wrong unnoticed, so the expected side is not written down here at all --
// it is read out of the engine's own ground-to-screen projection of a point due north of the
// view centre, and the rose has to agree with it at two different bearings.
Console.WriteLine();
{
    engine.SetTileSource(MapsuiInterop.OpenStreetMapSource(ua));
    engine.ClearVectorSource();
    engine.ClearOverlaySource();
    engine.ClearCache();
    engine.Camera.CenterX = amsterdam.X; engine.Camera.CenterY = amsterdam.Y;
    engine.Camera.Resolution = 20; engine.Camera.Projection = ProjectionMode.Perspective;
    engine.Camera.Pitch = 0;
    engine.SetTerrainEnabled(false);

    // One reference per bearing, because a frame taken at another bearing differs everywhere.
    var offShots = new Dictionary<double, string>();
    foreach (var bearing in new double[] { 0, 115 })
    {
        engine.Camera.Bearing = bearing;
        Volatile.Write(ref dirty, true);
        SettleFully();
        var off = Path.Combine(outDir, $"93-compass-off-{bearing:F0}.png");
        SavePng(gl, width, height, off);
        offShots[bearing] = off;
        Console.WriteLine($"93-compass-off-{bearing:F0}{(bearing < 100 ? "  " : "")} {engine.LastFrame}  "
                          + $"the basemap's own red: {RedPixels(off)} px");
    }

    var compassMap = new Mapsui.Map();
    compassMap.Layers.Add(new Mapsui.Layers.MemoryLayer("compass")
    {
        Features = TileRidge.Overlays.CompassRose.For(engine.Camera),
    });
    using var rose = new MapsuiVectorSource(compassMap);
    engine.SetVectorSource(rose);

    foreach (var bearing in new double[] { 0, 115 })
    {
        engine.Camera.Bearing = bearing;
        engine.RefreshVectorLayer();
        Volatile.Write(ref dirty, true);
        SettleOnDemand();
        var shot = Path.Combine(outDir, $"94-compass-{bearing:F0}.png");
        SavePng(gl, width, height, shot);

        // Where the engine itself puts a point 2 km due north of the view centre.
        var projector = new GroundProjector(engine.Camera);
        var north = projector.ToScreen(amsterdam.X, amsterdam.Y + 2000);
        var expectX = north.X / width - 0.5;
        var expectY = north.Y / height - 0.5;

        var mass = RedGainedCentre(shot, offShots[bearing]);
        var gotX = mass.X - 0.5;
        var gotY = mass.Y - 0.5;
        var changed = ChangedFraction(shot, offShots[bearing]);

        Console.WriteLine($"94-compass-{bearing:F0}{(bearing < 100 ? "   " : " ")} {engine.LastFrame}  "
                          + $"{changed:P2} of the frame changed");
        Console.WriteLine($"   north projects to ({expectX:+0.000;-0.000}, {expectY:+0.000;-0.000}), "
                          + $"red gained at ({gotX:+0.000;-0.000}, {gotY:+0.000;-0.000}) from {mass.Count} px");

        // Measured: 419 px at bearing 0 and 463 at 115, for a north point about 96 pixels long.
        // The bar is well under that rather than just under it, because a threshold a hair
        // below the reading is a check that will flake on a basemap tile that arrives darker.
        failures += Check($"the compass draws at bearing {bearing:F0}",
                          changed > 0.012 && mass.Count > 250,
                          $"{changed:P2} of the frame changed, {mass.Count} px newly red");
        // The angle between the two directions, not their components. Comparing components
        // sign by sign reads as a failure on whichever axis is degenerate -- at bearing 0 north
        // is exactly straight up, so its horizontal component is zero and its sign means
        // nothing -- while the angle is well defined at every bearing. Fifteen degrees is far
        // tighter than any confusion of convention could survive: getting the sign of the
        // bearing wrong puts it 230 degrees out at this bearing, and swapping the axes 90.
        var expectLen = Math.Sqrt(expectX * expectX + expectY * expectY);
        var gotLen = Math.Sqrt(gotX * gotX + gotY * gotY);
        var degrees = expectLen > 1e-6 && gotLen > 1e-6
            ? Math.Acos(Math.Clamp((expectX * gotX + expectY * gotY) / (expectLen * gotLen), -1, 1))
              * 180 / Math.PI
            : 999;
        Console.WriteLine($"   {degrees:F1} degrees apart");

        failures += Check($"the north point lies where north is at bearing {bearing:F0}",
                          degrees < 15 && gotLen > 0.02,
                          $"{degrees:F1} degrees apart, expected "
                          + $"({expectX:+0.000;-0.000}, {expectY:+0.000;-0.000}), "
                          + $"got ({gotX:+0.000;-0.000}, {gotY:+0.000;-0.000})");
    }

    // Leaning the camera over must not change how big the rose is. Sized from the visible
    // ground it would: a tilted view's extent reaches the horizon, so the rose swelled to tens
    // of kilometres across and covered everything. Sized from the resolution at the view centre
    // it stays put, which is what this measures.
    {
        engine.Camera.Bearing = 0;
        engine.Camera.Pitch = 0;
        Volatile.Write(ref dirty, true);
        SettleOnDemand();
        var planView = Path.Combine(outDir, "95-compass-flat.png");
        SavePng(gl, width, height, planView);
        var flatRed = RedGainedCentre(planView, offShots[0]).Count;

        engine.ClearVectorSource();
        engine.Camera.Pitch = 60;
        Volatile.Write(ref dirty, true);
        SettleFully();
        var tiltedOff = Path.Combine(outDir, "95-compass-tilt-off.png");
        SavePng(gl, width, height, tiltedOff);

        // A source of its own, built now, so the geometry is whatever CompassRose makes of a
        // camera at pitch 60. Re-attaching the one built at pitch 0 would have asked a question
        // about Mapsui's enumeration rather than about the rose.
        var tiltedMap = new Mapsui.Map();
        tiltedMap.Layers.Add(new Mapsui.Layers.MemoryLayer("compass-tilted")
        {
            Features = TileRidge.Overlays.CompassRose.For(engine.Camera).ToList(),
        });
        using var tiltedRose = new MapsuiVectorSource(tiltedMap);
        engine.SetVectorSource(tiltedRose);
        Volatile.Write(ref dirty, true);
        SettleOnDemand();
        var tilted = Path.Combine(outDir, "96-compass-tilted.png");
        SavePng(gl, width, height, tilted);
        var tiltedRed = RedGainedCentre(tilted, tiltedOff).Count;
        var tiltedChanged = ChangedFraction(tilted, tiltedOff);

        Console.WriteLine($"96-compass-tilted  {engine.LastFrame}  {tiltedChanged:P2} changed, "
                          + $"north {tiltedRed} px against {flatRed} flat on, "
                          + $"{tiltedRose.RenderCount} tiles rendered, {tiltedRose.EmptyCount} empty");

        // That it is drawn at all when the camera leans over. How big it is when tilted is
        // settled against the geometry in CompassRoseTests, which is a far tighter measurement
        // than counting pixels through a perspective projection.
        failures += Check("the compass is still drawn on a tilted view",
                          tiltedRed > 150,
                          $"{tiltedRed} px of north point, {tiltedChanged:P2} of the frame changed, "
                          + $"against {flatRed} px flat on");
    }

    engine.ClearVectorSource();
    engine.Camera.Bearing = 0;
    engine.Camera.Pitch = 45;
}

// ---- lamps standing on the map -----------------------------------------------------------
//
// A light is a claim about a direction, and this project has lost an afternoon to a bearing's
// sign before. So what is measured is not "did the frame change" but "did the half of the frame
// the lamp is aimed at get brighter while the other half did not" -- which a light pointed the
// wrong way fails outright rather than passing with the picture back to front.
//
// At a low light level, because a lamp at noon is invisible and so is a bug in one.
Console.WriteLine();
{
    engine.ClearVectorSource();
    engine.ClearOverlaySource();
    engine.Lights.Clear();
    engine.Lights.Enabled = false;
    engine.Camera.CenterX = amsterdam.X; engine.Camera.CenterY = amsterdam.Y;
    engine.Camera.Resolution = 2; engine.Camera.Projection = ProjectionMode.Perspective;
    engine.Camera.Pitch = 0; engine.Camera.Bearing = 0;
    engine.SetTerrainEnabled(false);
    engine.SetDaylightForTest(0.12f);
    Volatile.Write(ref dirty, true);
    SettleFully();

    var dark = Path.Combine(outDir, "97-lights-off.png");
    SavePng(gl, width, height, dark);
    Console.WriteLine($"97-lights-off      {engine.LastFrame}");

    // A lamp on the view centre, aimed due east, reaching 400 m. At 2 m a pixel that is 200
    // pixels of ground, which is a fifth of the frame and well inside the east half.
    engine.Lights.Add(new MapLight(
        WorldX: amsterdam.X, WorldY: amsterdam.Y,
        HeightMetres: 12, BearingDegrees: 90, TiltDegrees: 25,
        ConeDegrees: 60, RangeMetres: 400, Intensity: 1.6));
    engine.Lights.Enabled = true;
    Volatile.Write(ref dirty, true);
    SettleFully();

    var east = Path.Combine(outDir, "98-lights-east.png");
    SavePng(gl, width, height, east);
    var eastSide = BrightenedInHalf(east, dark, eastHalf: true);
    var westSide = BrightenedInHalf(east, dark, eastHalf: false);
    Console.WriteLine($"98-lights-east     {engine.LastFrame}  "
                      + $"east half +{eastSide:F2}, west half {westSide:+0.00;-0.00}");

    failures += Check("a lamp aimed east lights the ground east of it",
                      eastSide > 2.0, $"east half brightened by {eastSide:F2}");
    failures += Check("and leaves the ground west of it alone",
                      westSide < eastSide * 0.1,
                      $"west {westSide:+0.00;-0.00} against east +{eastSide:F2}");

    // The same lamp turned round. Now it is the west half that must brighten, by about as much
    // -- the frame is symmetrical, so a light that only ever lit one side cannot pass both.
    engine.Lights.Set(0, engine.Lights.Lights[0] with { BearingDegrees = 270 });
    Volatile.Write(ref dirty, true);
    SettleFully();
    var west = Path.Combine(outDir, "99-lights-west.png");
    SavePng(gl, width, height, west);
    var westLit = BrightenedInHalf(west, dark, eastHalf: false);
    var eastDark = BrightenedInHalf(west, dark, eastHalf: true);
    Console.WriteLine($"99-lights-west     {engine.LastFrame}  "
                      + $"west half +{westLit:F2}, east half {eastDark:+0.00;-0.00}");

    failures += Check("turning the lamp round moves the light to the other side",
                      westLit > 2.0 && eastDark < westLit * 0.1,
                      $"west +{westLit:F2}, east {eastDark:+0.00;-0.00}");
    failures += Check("and lights it by about as much as it lit the first side",
                      Math.Abs(westLit - eastSide) < eastSide * 0.25,
                      $"{westLit:F2} against {eastSide:F2}");

    // Nothing past the range, measured ON the beam. The lamp faces west and reaches 400 m; at
    // 2 m a pixel that is 200 of the 450 pixels from the centre to the left edge, so a band
    // straight west of the centre and past 300 of them is along the axis and well outside it.
    // A corner of the frame would say nothing: no corner was ever inside the cone, so a light
    // with no falloff at all would pass that.
    // How far the light actually reaches, rather than whether some hand-placed band changed.
    // A band has to be placed in pixels, and the arithmetic for that is exactly where this went
    // wrong the first time: the camera's resolution is map units a pixel, not metres a pixel,
    // and at this latitude a metre is 1.64 map units. Bands worked out in metres sat a third of
    // the way from where they were meant to be. Measuring the extent needs the same conversion
    // but says so once, out loud, where it can be checked.
    var metresPerPixel = engine.Camera.Resolution
                       / TileRidge.Terrain.MercatorElevation.UnitsPerMetre(engine.Camera.CenterY);
    var reachPx = FurthestLitFromCentre(west, dark);
    var reachMetres = reachPx * metresPerPixel;
    Console.WriteLine($"   the light reaches {reachPx:F0} px, which is {reachMetres:F0} m "
                      + $"at {metresPerPixel:F2} m a pixel; its range is 400 m");

    failures += Check("the beam reaches out in front of the lamp",
                      reachMetres > 150, $"it only reaches {reachMetres:F0} m");
    // Nothing past the range at all. An inverse-square falloff never reaches zero, so this is
    // what says the light has an edge rather than a long invisible tail every pixel pays for.
    failures += Check("and stops at its range",
                      reachMetres <= 400, $"it reaches {reachMetres:F0} m on a range of 400 m");

    // And off again, back to the frame it started from, pixel for pixel. This is what says a
    // map with no lights on it is drawn exactly as it was before lights existed.
    engine.Lights.Enabled = false;
    Volatile.Write(ref dirty, true);
    SettleFully();
    var offAgain = Path.Combine(outDir, "99-lights-off-again.png");
    SavePng(gl, width, height, offAgain);
    var residue = ChangedPixels(offAgain, dark, threshold: 0);
    Console.WriteLine($"99-lights-off-again {engine.LastFrame}  {residue} px differ from before");
    failures += Check("switching the lights off leaves the frame exactly as it was",
                      residue == 0, $"{residue} pixels still differ");

    engine.Lights.Clear();
    engine.SetDaylightForTest(null);
    engine.Camera.Pitch = 45;
}

// ---- what the tags a district carries actually change on screen ---------------------------
//
// ClassifiedCount and RoofedCount are counters, and a counter can go up while nothing is drawn
// differently. What the fetch is for is what OpenStreetMap's own tags put on the screen: a
// building coloured by what it is for, and a roof on the ones whose tags say pitched. So this
// draws one district twice, with the tags honoured and with them ignored, and measures the
// difference in pixels.
Console.WriteLine();
{
    engine.ClearVectorSource();
    engine.ClearOverlaySource();
    engine.Lights.Clear();
    engine.Lights.Enabled = false;
    engine.Shapes.Clear();
    engine.SetTerrainEnabled(false);
    engine.Camera.CenterX = amsterdam.X; engine.Camera.CenterY = amsterdam.Y;
    engine.Camera.Resolution = 0.5; engine.Camera.Projection = ProjectionMode.Perspective;
    engine.Camera.Pitch = 45; engine.Camera.Bearing = 0;

    // A row of six buildings of the same size, one of each style, with the last two tagged for
    // a pitched roof and a flat one. Built here rather than fetched: the thing being measured is
    // what a style does to a pixel, and that needs no network.
    var centre = TileRidge.Geo.GeoJson.ToLonLat(amsterdam.X, amsterdam.Y);
    var sb = new System.Text.StringBuilder();
    sb.Append(CultureInfo.InvariantCulture,
        $$"""{"name":"Styles","bbox":[{{(centre.Lat - 0.01).ToString("R", CultureInfo.InvariantCulture)}},{{(centre.Lon - 0.01).ToString("R", CultureInfo.InvariantCulture)}},{{(centre.Lat + 0.01).ToString("R", CultureInfo.InvariantCulture)}},{{(centre.Lon + 0.01).ToString("R", CultureInfo.InvariantCulture)}}],"buildings":[""");
    const double step = 0.00035, size = 0.00018;
    for (var i = 0; i < 6; i++)
    {
        var lon = centre.Lon - step * 2.5 + i * step;
        var lat = centre.Lat - 0.0004;
        string C(double a, double b) =>
            $"[{a.ToString("R", CultureInfo.InvariantCulture)},{b.ToString("R", CultureInfo.InvariantCulture)}]";
        if (i > 0) sb.Append(',');
        // Styles 0..5, and the last two carry a roof tag: 1 pitched, 0 flat.
        var rf = i == 4 ? 1 : i == 5 ? 0 : -1;
        sb.Append(CultureInfo.InvariantCulture,
            $$"""{"h":9.0,"s":{{i}},"rf":{{rf}},"r":[{{C(lon, lat)}},{{C(lon + size, lat)}},{{C(lon + size, lat + size)}},{{C(lon, lat + size)}},{{C(lon, lat)}}]}""");
    }
    sb.Append("""],"streets":[]}""");
    var districtJson = sb.ToString();

    // Put back on the way out. Everything in this file runs in one engine, and a section that
    // leaves a switch flipped is paid for by whichever section happens to run next -- which is
    // exactly what this one did: ShowMovers stayed false and the baked city check fifty
    // sections later drew one instance instead of 481.
    var moversWere = engine.ShowMovers;
    var roofsWere = engine.Roofs.Enabled;
    var coloursWere = engine.BuildingColours.Enabled;
    var sceneWas = engine.Scene;

    engine.Roofs.Enabled = true;
    engine.BuildingColours.Enabled = false;
    using (var plainStream = OverpassCity.ToStream(districtJson))
        engine.Scene = CityScene.Load(plainStream, cars: 0, walkers: 0);
    engine.ShowMovers = false;
    Volatile.Write(ref dirty, true);
    SettleFully();
    var uncoloured = Path.Combine(outDir, "9e-district-plain.png");
    SavePng(gl, width, height, uncoloured);
    var plainScene = engine.Scene!;
    Console.WriteLine($"9e-district-plain  {engine.LastFrame}  "
                      + $"{plainScene.BuildingCount} buildings, {plainScene.ClassifiedCount} "
                      + $"identified, {plainScene.RoofedCount} roofed");

    engine.BuildingColours.Enabled = true;
    Volatile.Write(ref dirty, true);
    SettleFully();
    var coloured = Path.Combine(outDir, "9f-district-styled.png");
    SavePng(gl, width, height, coloured);
    var changed = ChangedFraction(coloured, uncoloured);
    var shades = DistinctShades(coloured, uncoloured);
    Console.WriteLine($"9f-district-styled {engine.LastFrame}  {changed:P2} of the frame "
                      + $"changed, in {shades} distinct colours");

    failures += Check("the district's own tags identify its buildings",
                      plainScene.ClassifiedCount == 5,
                      $"{plainScene.ClassifiedCount} of 6 identified (one is deliberately unknown)");
    // One pitched roof: the building tagged for one. The flat-tagged one and the four with no
    // tag are all under the rule's thresholds, so only the tag can have made the difference.
    failures += Check("a roof tag puts a roof on, and a flat tag keeps one off",
                      plainScene.RoofedCount == 5,
                      $"{plainScene.RoofedCount} roofed of 6");
    failures += Check("colouring by what a building is for changes the picture",
                      changed > 0.01, $"{changed:P2} of the frame changed");
    failures += Check("and draws them in different colours rather than all one",
                      shades >= 4, $"{shades} distinct colours among the changed pixels");

    engine.BuildingColours.Enabled = coloursWere;
    engine.Roofs.Enabled = roofsWere;
    engine.Scene = sceneWas;
    engine.ShowMovers = moversWere;
}

// ---- the camera's light against the wedge drawn around it ---------------------------------
//
// This is the claim the feature was asked for: that a camera shown as a light illustrates where
// it can see. The outline and the light are built from one MapCameraPose but by different code
// -- ViewCone makes polygons, MapLight makes a cone in a shader -- and they agree only if both
// span the same angle. They did not at first: a pose's field of view is the VERTICAL angle and
// the wedge spans the horizontal one worked out from it and the aspect, so a light built from
// the number as given was narrower than the wedge it was meant to be filling.
Console.WriteLine();
{
    engine.ClearVectorSource();
    engine.ClearOverlaySource();
    engine.Lights.Clear();
    engine.Lights.Enabled = false;
    engine.Shapes.Clear();
    engine.Camera.CenterX = amsterdam.X; engine.Camera.CenterY = amsterdam.Y;
    engine.Camera.Resolution = 0.35; engine.Camera.Projection = ProjectionMode.Perspective;
    engine.Camera.Pitch = 0; engine.Camera.Bearing = 0;
    engine.SetTerrainEnabled(false);
    engine.SetDaylightForTest(null);
    Volatile.Write(ref dirty, true);
    SettleFully();

    var pose = new MapCameraPose(amsterdam.X, amsterdam.Y,
                                 HeightMetres: 6, BearingDegrees: 115, TiltDegrees: 20,
                                 FieldOfViewDegrees: 55, RangeMetres: 90);

    // The wedge in daylight, so its own translucent fill is what is being found.
    var plain = Path.Combine(outDir, "9a-cone-off.png");
    SavePng(gl, width, height, plain);
    foreach (var piece in CameraSimulation.ViewCone(pose, engine.Camera.AspectRatio))
        engine.Shapes.Add(piece);
    Volatile.Write(ref dirty, true);
    SettleFully();
    var wedge = Path.Combine(outDir, "9b-cone.png");
    SavePng(gl, width, height, wedge);
    engine.Shapes.Clear();

    // And the light at dusk, with no wedge drawn at all.
    engine.SetDaylightForTest(0.12f);
    Volatile.Write(ref dirty, true);
    SettleFully();
    var darkBase = Path.Combine(outDir, "9c-lamp-off.png");
    SavePng(gl, width, height, darkBase);

    engine.Lights.Add(MapLight.ForCamera(pose, 0, engine.Camera.AspectRatio)
                      with { Intensity = 2.2 });
    engine.Lights.Enabled = true;
    Volatile.Write(ref dirty, true);
    SettleFully();
    var lamp = Path.Combine(outDir, "9d-lamp.png");
    SavePng(gl, width, height, lamp);

    var (inside, litPx, wedgePx) = LampAgreesWithWedge(lamp, darkBase, wedge, plain);
    Console.WriteLine($"9d-lamp            {engine.LastFrame}");
    Console.WriteLine($"   {litPx} px lit, {wedgePx} px of wedge, {inside:P1} of the light "
                      + $"falls inside the wedge");

    failures += Check("the camera's light is actually drawn",
                      litPx > 2000, $"{litPx} px lit");
    // Not all of it: the wedge is a flat polygon on the ground and the light is a round cone
    // from six metres up, so the two disagree by a rim a few pixels wide at the edges.
    failures += Check("the camera's light falls where the wedge says it can see",
                      inside > 0.85, $"{inside:P1} of the lit pixels are inside the wedge");
    // And it fills a fair part of it, rather than being a bright spot at the camera's feet.
    // An eased falloff reaches most of the way out; a squared one did not.
    failures += Check("and covers most of what the wedge covers",
                      wedgePx > 0 && (double)litPx / wedgePx > 0.5,
                      $"{litPx} lit against {wedgePx} of wedge");

    engine.Lights.Clear();
    engine.Lights.Enabled = false;
    engine.SetDaylightForTest(null);
    engine.Camera.Pitch = 45;
}

// ---- drawn shapes, draped on the terrain -------------------------------------------------
//
// The thing that can go wrong is not that a line fails to draw: it is that the line is placed at
// a height the terrain mesh does not agree with, so it sinks into the mountain or floats above
// it. Neither shows in a pixel count on its own, because a line half-buried still draws a line.
//
// So the measurement is a ratio. The same line is drawn twice: once draped, and once lifted well
// clear of the ground where nothing can occlude it. If the draped line follows the surface, both
// are almost entirely visible and the ratio is near one. If it sinks, the ratio collapses.
Console.WriteLine();
engine.Camera.CenterX = rainier.X; engine.Camera.CenterY = rainier.Y;
engine.Camera.Resolution = 8; engine.Camera.Projection = ProjectionMode.Perspective;
engine.Camera.Pitch = 60; engine.Camera.Bearing = 0;
engine.SetTerrainEnabled(true);
engine.TerrainOptions.Exaggeration = 1.0;
Volatile.Write(ref dirty, true);
SettleFully();

{
    // A line straight up the flank, from well below the summit to past it: it crosses as much
    // vertical relief as the view holds, which is where draping either works or does not.
    TileRidge.Scene.MapShape FlankLine(double liftMetres) => new()
    {
        Kind = TileRidge.Scene.ShapeKind.Polyline,
        Points =
        [
            new Mapsui.MPoint(rainier.X - 300, rainier.Y - 7000),
            new Mapsui.MPoint(rainier.X - 150, rainier.Y - 3500),
            new Mapsui.MPoint(rainier.X,       rainier.Y),
            new Mapsui.MPoint(rainier.X + 150, rainier.Y + 3500),
        ],
        Stroke = new TileRidge.Scene.ShapeColour(1f, 0.1f, 0.9f),
        StrokeWidthPixels = 6,
        HeightMetres = liftMetres,
    };

    var bare = Path.Combine(outDir, "76-no-shapes.png");
    SavePng(gl, width, height, bare);
    var framesBare = SettleOnDemand();

    // How many points of the line were on screen at all for the last measurement.
    var lastLooked = 0;

    // The measurement. Walk the line, work out where on screen each point of it should be if it
    // is lying on the terrain the renderer drew, and look there for the line's own colour.
    //
    // A first attempt compared the pixel count against the same line lifted clear of the ground.
    // That was no measurement at all: lifting a line at a tilt brings its far end up out of the
    // horizon's compression, so the lifted line covered three times the pixels for reasons that
    // have nothing to do with draping, and the "ratio" moved with the zoom.
    double LineCoverage(string file, int samples = 160)
    {
        var path = Path.Combine(outDir, file);
        SavePng(gl, width, height, path);
        using var bmp = SKBitmap.Decode(path);
        if (bmp is null) return 0;

        var shape = engine.Shapes.Shapes[0];
        var projector = new TileRidge.Camera.GroundProjector(engine.Camera);
        var exaggeration = engine.TerrainOptions.Enabled ? engine.TerrainOptions.Exaggeration : 0.0;
        int looked = 0, found = 0;
        for (var i = 0; i <= samples; i++)
        {
            // A point along the polyline, by arc length through its corners.
            var t = i / (double)samples * (shape.Points.Count - 1);
            var seg = Math.Min((int)t, shape.Points.Count - 2);
            var f = t - seg;
            var wx = shape.Points[seg].X + (shape.Points[seg + 1].X - shape.Points[seg].X) * f;
            var wy = shape.Points[seg].Y + (shape.Points[seg + 1].Y - shape.Points[seg].Y) * f;

            var metres = engine.GroundMetresAt(wx, wy);
            if (metres is null) continue;        // no elevation here: nothing to be right about
            var units = (metres.Value + shape.HeightMetres)
                      * TileRidge.Terrain.MercatorElevation.UnitsPerMetre(wy) * exaggeration;
            var (sx, sy, visible) = projector.ToScreen(wx, wy, units);
            if (!visible || sx < 2 || sy < 2 || sx >= bmp.Width - 2 || sy >= bmp.Height - 2) continue;

            looked++;
            // The line is drawn in a colour nothing on a map is: strong red and blue, little green.
            for (var dy = -4; dy <= 4 && looked > found; dy++)
                for (var dx = -4; dx <= 4; dx++)
                {
                    var px = bmp.GetPixel((int)sx + dx, (int)sy + dy);
                    if (px.Red > 150 && px.Blue > 130 && px.Green < 110) { found++; break; }
                }
        }
        // Reported, because "the line is nowhere" and "there was nowhere on screen to look"
        // are different failures and a bare zero does not tell them apart.
        lastLooked = looked;
        return looked == 0 ? 0 : (double)found / looked;
    }

    double DrawAndMeasure(TileRidge.Scene.MapShape shape, string file)
    {
        engine.Shapes.Clear();
        engine.Shapes.Add(shape);
        Volatile.Write(ref dirty, true);
        SettleFully();
        return LineCoverage(file);
    }

    var draped = DrawAndMeasure(FlankLine(0), "77-shape-draped.png");
    var drapedPixels = ChangedPixels(bare, Path.Combine(outDir, "77-shape-draped.png"));
    Console.WriteLine($"77-shape-draped    {drapedPixels} px drawn; the line is visible at"
                    + $" {draped:P0} of the places the terrain says it should be");

    failures += Check("a drawn line reaches the picture at all", drapedPixels > 400, $"{drapedPixels} px");
    failures += Check("a draped line follows the ground rather than sinking into it",
                      draped > 0.80, $"visible at {draped:P0} of its own length");

    // Looking down, nothing can hide a line that is lying on the ground, so this must be whole.
    // Tilted it is not quite, and the reason is worth recording: a ribbon draped on a steep slope
    // is seen nearly edge-on and projects thinner than the pixels it asked for, until pieces of
    // it fall below one pixel and drop out. Measured, at this view: 100% at pitch 0 and 30, 90%
    // at pitch 60, and widening the same line at pitch 60 to 12 px takes it to 99% and to 24 px
    // takes it to 100%. Lifting the line instead changes nothing, which is what rules out the
    // other explanation — that it was sinking into the ground.
    foreach (var pitch in new[] { 0.0, 30.0 })
    {
        engine.Camera.Pitch = pitch;
        var flatOn = DrawAndMeasure(FlankLine(0), $"80-shape-pitch{pitch:F0}.png");
        Console.WriteLine($"   pitch {pitch,4:F0}: visible at {flatOn:P0} of {lastLooked} points");
        failures += Check($"looking down at {pitch:F0} degrees, a draped line is unbroken",
                          flatOn > 0.99, $"{flatOn:P0}");
    }
    engine.Camera.Pitch = 60;
    {
        var wideAtTilt = DrawAndMeasure(new TileRidge.Scene.MapShape
        {
            Kind = TileRidge.Scene.ShapeKind.Polyline,
            Points = FlankLine(0).Points,
            Stroke = new TileRidge.Scene.ShapeColour(1f, 0.1f, 0.9f),
            StrokeWidthPixels = 24,
        }, "80-shape-wide.png");
        Console.WriteLine($"   the same line 24 px wide at pitch 60: {wideAtTilt:P0}");
        failures += Check("a wider ribbon closes the gaps, which is what makes them edge-on thinning",
                          wideAtTilt > 0.99, $"{wideAtTilt:P0} at 24 px against {draped:P0} at 6 px");
    }

    // The control. Pushing the line below the surface must break the check above; without it, a
    // high score could just mean the ground under the line happens to be flat.
    engine.Shapes.DrapeBiasMetres = -400;
    var sunk = DrawAndMeasure(FlankLine(0), "79-shape-sunk.png");
    engine.Shapes.DrapeBiasMetres = 0.35;
    Console.WriteLine($"   sunk 400 m below the surface: visible at {sunk:P0} of its length");
    failures += Check("the drape check can fail: sinking the line hides most of it",
                      sunk < 0.5, $"{sunk:P0} sunk vs {draped:P0} draped");

    // Three zooms and an exaggeration change. The stroke is measured in pixels, so the ribbon is
    // rebuilt on the ground at each one; the exaggeration moves the mountain under it.
    var worst = 1.0;
    foreach (var (res, exaggeration) in new[] { (4.0, 1.0), (16.0, 2.5), (32.0, 1.0), (8.0, 1.0) })
    {
        engine.Camera.Resolution = res;
        engine.TerrainOptions.Exaggeration = exaggeration;
        var here = DrawAndMeasure(FlankLine(0), $"81-shape-res{res:F0}-x{exaggeration:F1}.png");
        worst = Math.Min(worst, here);
        Console.WriteLine($"   {res,4:F0} m/px  x{exaggeration:F1}:  visible at {here:P0}"
                        + $" of the {lastLooked} points of it that were on screen");
    }
    failures += Check("draping holds across zoom levels and exaggeration changes",
                      worst > 0.80, $"worst {worst:P0}");

    engine.TerrainOptions.Exaggeration = 1.0;
    engine.Camera.Resolution = 8;

    // Rings, circles and rectangles go through a different path from lines: a fill is
    // triangulated, and a hole has to be cut into the ring before it can be.
    engine.Shapes.Clear();
    engine.Shapes.Add(new TileRidge.Scene.MapShape
    {
        Kind = TileRidge.Scene.ShapeKind.Polygon,
        Points =
        [
            new Mapsui.MPoint(rainier.X - 3000, rainier.Y - 3000),
            new Mapsui.MPoint(rainier.X + 3000, rainier.Y - 3000),
            new Mapsui.MPoint(rainier.X + 3000, rainier.Y + 3000),
            new Mapsui.MPoint(rainier.X - 3000, rainier.Y + 3000),
        ],
        Holes =
        [
            [
                new Mapsui.MPoint(rainier.X - 1000, rainier.Y - 1000),
                new Mapsui.MPoint(rainier.X + 1000, rainier.Y - 1000),
                new Mapsui.MPoint(rainier.X + 1000, rainier.Y + 1000),
                new Mapsui.MPoint(rainier.X - 1000, rainier.Y + 1000),
            ],
        ],
        Stroke = new TileRidge.Scene.ShapeColour(0.1f, 1f, 0.3f),
        Fill = new TileRidge.Scene.ShapeColour(0.1f, 0.6f, 1f),
        StrokeWidthPixels = 4,
    });
    Volatile.Write(ref dirty, true);
    SettleFully();
    var ringPath = Path.Combine(outDir, "83-shape-ring-with-hole.png");
    SavePng(gl, width, height, ringPath);
    var filled = ChangedPixels(bare, ringPath);
    var holeKept = HoleIsOpen(bare, ringPath, width, height);
    Console.WriteLine($"83-shape-ring      {filled} px filled; the hole {(holeKept ? "stayed open" : "was filled in")}");
    failures += Check("a filled ring is drawn", filled > 5000, $"{filled} px");
    failures += Check("a hole in a ring is left unfilled", holeKept,
                      holeKept ? "the middle still shows the map" : "the hole was painted over");

    // ---- seeing through a shape ----
    //
    // The same ring twice, solid and then a third opaque, measured against the bare map. Two
    // ways for this to be wrong and the one check catches both: an alpha that is ignored makes
    // the translucent frame identical to the solid one, and a shape that has vanished makes it
    // identical to the bare one.
    TileRidge.Scene.MapShape Wedge(float alpha) => new()
    {
        Kind = TileRidge.Scene.ShapeKind.Polygon,
        Points =
        [
            new Mapsui.MPoint(rainier.X - 2500, rainier.Y - 2500),
            new Mapsui.MPoint(rainier.X + 2500, rainier.Y - 2500),
            new Mapsui.MPoint(rainier.X + 2500, rainier.Y + 2500),
            new Mapsui.MPoint(rainier.X - 2500, rainier.Y + 2500),
        ],
        Stroke = null,
        Fill = new TileRidge.Scene.ShapeColour(1f, 0.15f, 0.1f, alpha),
    };

    double DrawWedge(float alpha, string file)
    {
        engine.Shapes.Clear();
        engine.Shapes.Add(Wedge(alpha));
        Volatile.Write(ref dirty, true);
        SettleFully();
        var path = Path.Combine(outDir, file);
        SavePng(gl, width, height, path);
        return Diff(bare, path);
    }

    // On flat ground, where the arithmetic is exact: a sheet lying on a plane covers each pixel
    // once, so an alpha of 0.35 has to change the frame by about 0.35 of what a solid one does.
    engine.SetTerrainEnabled(false);
    engine.Shapes.Clear();
    Volatile.Write(ref dirty, true);
    SettleFully();
    var flatBare = Path.Combine(outDir, "85-wedge-bare-flat.png");
    SavePng(gl, width, height, flatBare);

    double DrawWedgeOn(string baseline, float alpha, string file)
    {
        engine.Shapes.Clear();
        engine.Shapes.Add(Wedge(alpha));
        Volatile.Write(ref dirty, true);
        SettleFully();
        var path = Path.Combine(outDir, file);
        SavePng(gl, width, height, path);
        return Diff(baseline, path);
    }

    var solidFlat = DrawWedgeOn(flatBare, 1f, "85-wedge-solid-flat.png");
    var seeThroughFlat = DrawWedgeOn(flatBare, 0.35f, "86-wedge-translucent-flat.png");
    var flatRatio = solidFlat <= 0 ? 0 : seeThroughFlat / solidFlat;
    Console.WriteLine($"85-wedge           on flat ground: solid changes the frame by {solidFlat:F1} of 255, "
                    + $"a third opaque by {seeThroughFlat:F1} ({flatRatio:P0} of it)");
    failures += Check("a shape with an alpha lets the map through instead of painting a slab",
                      flatRatio > 0.20 && flatRatio < 0.55,
                      $"{flatRatio:P0} of the solid change (1 would mean the alpha is ignored, 0 that nothing was drawn)");

    engine.SetTerrainEnabled(true);
    Volatile.Write(ref dirty, true);
    SettleFully();

    // And the same thing over a mountain. A draped sheet on a slope folds over itself where the
    // camera looks along the hill, and with the depth buffer read but not written every one of
    // those layers blends - so a third opaque reads about half rather than a third. Which is the
    // right trade: writing depth would fix it and would stop two overlapping translucent shapes
    // being visible through each other, which is the thing they are usually drawn for.
    var solidWedge = DrawWedge(1f, "85-wedge-solid.png");
    var seeThrough = DrawWedge(0.35f, "86-wedge-translucent.png");
    var ratio = solidWedge <= 0 ? 0 : seeThrough / solidWedge;
    Console.WriteLine($"   over a mountainside, where the drape folds over itself: {ratio:P0}");
    failures += Check("and it is still see-through over terrain, if less so",
                      ratio > 0.12 && ratio < 0.95,
                      $"{ratio:P0} of the solid change");

    // Shapes must not keep an on-demand host awake once they have settled.
    Volatile.Write(ref dirty, true);
    var framesWithShapes = SettleOnDemand();
    Console.WriteLine($"   frames to settle: {framesBare} with nothing drawn, {framesWithShapes} with a shape");
    failures += Check("a page with a drawn shape on it still goes quiet",
                      framesWithShapes <= framesBare + 3,
                      $"{framesWithShapes} frames vs {framesBare}");

    engine.Shapes.Clear();
    Volatile.Write(ref dirty, true);
    SettleFully();
    var cleared = Path.Combine(outDir, "84-shapes-cleared.png");
    SavePng(gl, width, height, cleared);
    failures += Check("clearing the shapes removes them", Diff(bare, cleared) < 1.0,
                      $"diff after clearing = {Diff(bare, cleared):F2}");

    // ---- a picture pinned to the ground ----
    //
    // Served through the vector slot, which means it takes the same path as the basemap: draped
    // on the terrain, cut to the right level of detail, cached and drawn on every backend. What
    // this checks is that the path works end to end, and that the picture lands where it was
    // put rather than somewhere else.
    var imageSource = new TileRidge.Overlays.GroundImageSource();
    using (var paint = SKSurface.Create(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Premul)))
    {
        paint.Canvas.Clear(new SKColor(255, 0, 255));
        var picture = paint.Snapshot();
        // A patch about a kilometre and a half across, centred on the mountain: small
        // enough that where it lands on screen is a question with an answer.
        var sw = TileRidge.Geo.GeoJson.ToLonLat(rainier.X - 700, rainier.Y - 700);
        var ne = TileRidge.Geo.GeoJson.ToLonLat(rainier.X + 700, rainier.Y + 700);
        imageSource.Add(TileRidge.Overlays.GroundImage.FromLonLatBox(
            picture, sw.Lon, sw.Lat, ne.Lon, ne.Lat));
    }
    engine.SetVectorSource(imageSource);
    Volatile.Write(ref dirty, true);
    SettleFully();
    var withPicture = Path.Combine(outDir, "87-ground-image.png");
    SavePng(gl, width, height, withPicture);

    long magenta = 0;
    var onTheSpot = false;
    var clearOfIt = false;
    {
        using var bmp = SKBitmap.Decode(withPicture);
        static bool IsPicture(SKColor px) => px.Red > 150 && px.Blue > 150 && px.Green < 110;
        for (var y = 0; y < bmp!.Height; y++)
            for (var x = 0; x < bmp.Width; x++)
                if (IsPicture(bmp.GetPixel(x, y))) magenta++;

        // Where the middle of the patch should be, and a point well outside it, worked out from
        // the camera rather than from the picture. A patch drawn in the wrong place fails both.
        var projector = new TileRidge.Camera.GroundProjector(engine.Camera);
        var ground = engine.GroundMetresAt(rainier.X, rainier.Y) ?? 0;
        var units = ground * TileRidge.Terrain.MercatorElevation.UnitsPerMetre(rainier.Y)
                  * (engine.TerrainOptions.Enabled ? engine.TerrainOptions.Exaggeration : 0.0);
        var (cx, cy, centreVisible) = projector.ToScreen(rainier.X, rainier.Y, units);
        var (ox, oy, outsideVisible) = projector.ToScreen(rainier.X + 4000, rainier.Y, units);
        onTheSpot = centreVisible && IsPicture(bmp.GetPixel((int)cx, (int)cy));
        clearOfIt = outsideVisible && !IsPicture(bmp.GetPixel((int)ox, (int)oy));
    }
    Console.WriteLine($"87-ground-image    {magenta} px of the picture on screen; "
                    + $"its middle {(onTheSpot ? "is where it was pinned" : "is NOT where it was pinned")}, "
                    + $"four kilometres away {(clearOfIt ? "is clear of it" : "IS covered by it")}");
    failures += Check("a picture pinned to the ground is drawn", magenta > 2000, $"{magenta} px");
    failures += Check("and it lands where it was pinned, not somewhere else",
                      onTheSpot && clearOfIt,
                      onTheSpot ? (clearOfIt ? "centre covered, outside clear" : "it spreads past its own corners")
                                : "its middle is not drawn");

    engine.ClearVectorSource();
    imageSource.Dispose();
    Volatile.Write(ref dirty, true);
    SettleFully();
    var pictureGone = Path.Combine(outDir, "88-ground-image-cleared.png");
    SavePng(gl, width, height, pictureGone);
    failures += Check("and clearing it takes it away again", Diff(bare, pictureGone) < 1.0,
                      $"diff after clearing = {Diff(bare, pictureGone):F2}");
}

// ---- coverage when the view jumps somewhere new ----
// This is the "black tiles" complaint: land somewhere unvisited and the renderer has neither the
// tile nor any coarser ancestor to stand in for it, so the background shows through.
Console.WriteLine();
engine.SetTileSource(Basemaps.EsriWorldImagery(ua));
engine.ClearOverlaySource();
engine.SetTerrainEnabled(false);
engine.ClearCache();
Volatile.Write(ref dirty, true);
SettleFully();

int JumpCoverage(string label, (double X, double Y) at, double res, double pitch)
{
    engine.Camera.CenterX = at.X; engine.Camera.CenterY = at.Y;
    engine.Camera.Resolution = res;
    engine.Camera.Pitch = pitch;
    engine.Camera.Projection = pitch > 0 ? ProjectionMode.Perspective : ProjectionMode.Orthographic;
    var first = engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);

    // Then give it one second, the time a coarse stand-in needs to arrive over the network.
    var clock = Stopwatch.StartNew();
    FrameStats st = first;
    while (clock.Elapsed < TimeSpan.FromSeconds(2.5))
    {
        Thread.Sleep(30);
        st = engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
        if (st.TilesSelected > 0 && st.TilesDrawn >= st.TilesSelected) break;
    }
    var pct = st.TilesSelected == 0 ? 0 : 100.0 * st.TilesDrawn / st.TilesSelected;
    Console.WriteLine($"   jump to {label,-14} instant {first.TilesDrawn}/{first.TilesSelected}, " +
                      $"after {clock.Elapsed.TotalSeconds:F1}s: {st.TilesDrawn}/{st.TilesSelected} ({pct:F0}%)");
    return st.TilesSelected == 0 ? 0 : (int)Math.Round(pct);
}

var jumpAlps = JumpCoverage("Alps", ToMercator(7.42, 45.98), 40, 55);
var jumpCanyon = JumpCoverage("Grand Canyon", ToMercator(-112.1, 36.1), 30, 55);
var jumpManhattan = JumpCoverage("Manhattan", manhattan, 2.0, 55);
var worstJump = Math.Min(jumpAlps, Math.Min(jumpCanyon, jumpManhattan));
Console.WriteLine($"   worst first-frame coverage after a jump: {worstJump}%");

// ---- spinning in one place ----
// The centre and the zoom never change, so after one full turn every tile the view can possibly
// need has already been fetched. A second turn should therefore cost nothing. If it refetches,
// something is throwing the work away: either the cache is smaller than the swept area, or
// in-flight fetches are being cancelled as tiles rotate out and re-requested as they come back.
Console.WriteLine();
engine.SetTileSource(Basemaps.EsriWorldImagery(ua));
engine.ClearOverlaySource();
engine.SetTerrainEnabled(false);
engine.ClearCache();
engine.Camera.CenterX = rainier.X; engine.Camera.CenterY = rainier.Y;
engine.Camera.Resolution = 24;
engine.Camera.Projection = ProjectionMode.Perspective;
engine.Camera.Pitch = 55;
engine.Camera.Bearing = 0;
Volatile.Write(ref dirty, true);
SettleFully();

long SpinOnce(string label)
{
    var startRequests = engine.BaseLayer.RequestCount;
    var startCancels = engine.BaseLayer.CancelledCount;
    var startEvictions = engine.BaseLayer.EvictionCount;
    for (int deg = 0; deg < 360; deg += 10)
    {
        engine.Camera.Bearing = deg;
        Volatile.Write(ref dirty, true);
        SettleOnDemand(6);              // let each step actually load
    }
    var fetched = engine.BaseLayer.RequestCount - startRequests;
    Console.WriteLine($"   {label}: {fetched} fetches, " +
                      $"{engine.BaseLayer.CancelledCount - startCancels} cancelled, " +
                      $"{engine.BaseLayer.EvictionCount - startEvictions} evicted, " +
                      $"cache {engine.BaseLayer.TextureCount}/{engine.TextureCacheSize}");
    return fetched;
}

var spin1 = SpinOnce("first turn ");
var spin2 = SpinOnce("second turn");
Console.WriteLine($"   second turn cost {(spin1 == 0 ? 0 : 100.0 * spin2 / spin1):F0}% of the first");

// Now the way a person actually spins: everything switched on, a full-size window, and the
// bearing moving every frame instead of pausing for tiles to land.
Console.WriteLine();
Console.WriteLine("   --- as a user spins: terrain and roads on, dragging without pausing ---");
engine.SetOverlaySource(Basemaps.EsriWorldTransportation(ua));
engine.SetTerrainEnabled(true);
engine.TerrainOptions.Exaggeration = 1.0;
engine.Camera.Bearing = 0;
Volatile.Write(ref dirty, true);
SettleFully();

var sweptKeys = new HashSet<TileKey>();

long SpinFast(string label)
{
    var r0 = engine.BaseLayer.RequestCount; var c0 = engine.BaseLayer.CancelledCount;
    var e0 = engine.BaseLayer.EvictionCount;
    for (int deg = 0; deg < 360; deg += 5)
    {
        engine.Camera.Bearing = deg;
        engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);   // one frame, no waiting
        foreach (var t in engine.SelectedTiles) sweptKeys.Add(t.Key);
    }
    SettleFully();                                              // then let it catch up
    var fetched = engine.BaseLayer.RequestCount - r0;
    Console.WriteLine($"   {label}: {fetched} fetches, " +
                      $"{engine.BaseLayer.CancelledCount - c0} cancelled, " +
                      $"{engine.BaseLayer.EvictionCount - e0} evicted, " +
                      $"cache {engine.BaseLayer.TextureCount}/{engine.TextureCacheSize}");
    return fetched;
}

var fast1 = SpinFast("fast turn 1");
Console.WriteLine($"   distinct tiles a full turn needs: {sweptKeys.Count} " +
                  $"(cache holds {engine.TextureCacheSize})");
var fast2 = SpinFast("fast turn 2");
var fast3 = SpinFast("fast turn 3");
Console.WriteLine($"   by the third turn it still fetches {fast3} tiles " +
                  $"({(fast1 == 0 ? 0 : 100.0 * fast3 / fast1):F0}% of the first)");


// ---- assertions a clean build cannot make ----
Console.WriteLine();
var flat = Path.Combine(outDir, "10-rainier-flat.png");
var x1 = Path.Combine(outDir, "11-rainier-x1.png");
var x2 = Path.Combine(outDir, "12-rainier-x2.png");
var x0 = Path.Combine(outDir, "13-rainier-x0.png");
var r2dOn = Path.Combine(outDir, "14-rainier-2d.png");
var r2dOff = Path.Combine(outDir, "15-rainier-2d-off.png");

failures += Check("terrain changes the picture", Diff(flat, x1) > 2.0, $"diff flat vs x1 = {Diff(flat, x1):F2}");
failures += Check("exaggeration changes the picture", Diff(x1, x2) > 2.0, $"diff x1 vs x2 = {Diff(x1, x2):F2}");
failures += Check("exaggeration 0 collapses to the flat plane", Diff(flat, x0) < 1.0, $"diff flat vs x0 = {Diff(flat, x0):F2}");
failures += Check("orthographic 2D is unaffected by terrain", Diff(r2dOn, r2dOff) < 1.0, $"diff 2D on vs off = {Diff(r2dOn, r2dOff):F2}");

var od1 = Path.Combine(outDir, "20-ondemand-x1.png");
var od2 = Path.Combine(outDir, "21-ondemand-toggled.png");
failures += Check("on-demand rendering matches a continuous loop", Diff(x1, od1) < 1.5, $"diff = {Diff(x1, od1):F2}");
failures += Check("terrain survives toggling and exaggeration changes", Diff(od1, od2) < 1.5, $"diff = {Diff(od1, od2):F2}");
// The decisive check: every drawn tile must end up with a mesh. Comparing images alone is too
// forgiving, because a tile left flat still shows its imagery at the reference height.
failures += Check("every selected tile has a terrain mesh after loading",
    tilesAfterLoad > 0 && meshesAfterLoad >= tilesAfterLoad,
    $"{meshesAfterLoad} meshes vs {tilesAfterLoad} tiles");
failures += Check("every tile still has a mesh immediately after toggling terrain on",
    meshesAfterToggle >= tilesAfterToggle,
    $"{meshesAfterToggle} meshes vs {tilesAfterToggle} tiles");
failures += Check("every tile still has a mesh after exaggeration changes",
    meshesAfterExaggeration >= tilesAfterToggle,
    $"{meshesAfterExaggeration} meshes vs {tilesAfterToggle} tiles");
failures += Check("the framebuffer has a depth buffer", engine.DepthBits > 0, $"{engine.DepthBits} bits");
// ---- the city: buildings, traffic and pedestrians ---------------------------------------
//
// An image comparison alone is too forgiving here: a scene that silently draws nothing still
// shows the basemap underneath and looks perfectly fine. So the instance count is read from the
// frame, the camera is put where the measurement says both cars and rooftops are visible, and
// the picture is compared with the same view with the city switched off.

Console.WriteLine();
Console.WriteLine("-- city --");

// The harness runs from its build output, so climb back to the repository for the baked data.
var repoRoot = AppContext.BaseDirectory;
while (repoRoot is not null && !File.Exists(Path.Combine(repoRoot, "TileRidge.sln")))
    repoRoot = Path.GetDirectoryName(repoRoot.TrimEnd(Path.DirectorySeparatorChar));
var cityPath = Path.Combine(repoRoot ?? ".", "samples", "Shared", "cities", "amsterdam.json");
int cityInstances = 0, cityNoMovers = 0, cityZoomedOut = 0;
string cityOn = "", cityOff = "", cityStatic = "";
bool idleWhenFar = false;

if (!File.Exists(cityPath))
{
    Console.WriteLine($"   (no baked district at {cityPath}; skipping)");
}
else
{
    using (var stream = File.OpenRead(cityPath))
        engine.Scene = CityScene.Load(stream);
    Console.WriteLine($"   {engine.Scene!.Name}: {engine.Scene.BuildingCount} buildings, " +
                      $"{engine.Scene.CarCount} cars, {engine.Scene.WalkerCount} on foot");

    // The street-level view the arithmetic picked: a car is about 18 px and the eye clears the
    // rooftops by a wide margin. The anchor is captured now because the last comparison renders
    // the same view with no scene at all.
    var cityAnchor = engine.Scene!.Anchor;
    void GoToCity(double resolution)
    {
        engine.Camera.CenterX = cityAnchor.X;
        engine.Camera.CenterY = cityAnchor.Y;
        engine.Camera.Resolution = resolution;
        engine.Camera.Pitch = 55;
        engine.Camera.Bearing = 20;
        engine.Camera.Projection = ProjectionMode.Perspective;
        // Camera properties are plain setters: without this the host is never asked for a frame
        // and the settle below measures the previous section's last frame instead.
        engine.InvalidateNow();
    }

    engine.TerrainOptions.Enabled = true;

    // A district view: Camera.Resolution is map units per pixel, and Mercator stretches those
    // by 1.64 at this latitude, so 0.8 is about 0.49 m per pixel - roughly 440 m across the
    // frame, with a car still some nine pixels long.
    GoToCity(0.8);
    SettleFully();
    gl.Finish();
    SavePng(gl, width, height, Path.Combine(outDir, "62-city-district.png"));

    GoToCity(0.25);
    SettleFully();
    cityInstances = engine.LastFrame.SceneInstancesDrawn;
    gl.Finish();
    cityOn = Path.Combine(outDir, "60-city-on.png");
    SavePng(gl, width, height, cityOn);

    // With the movers off only the buildings draw, which is one instance.
    engine.ShowMovers = false;
    engine.InvalidateNow();
    SettleFully();
    cityNoMovers = engine.LastFrame.SceneInstancesDrawn;
    gl.Finish();
    cityStatic = Path.Combine(outDir, "63-city-buildings-only.png");
    SavePng(gl, width, height, cityStatic);
    engine.ShowMovers = true;

    // Zoomed out, a car is a fraction of a pixel: nothing should be animating, and the page must
    // be allowed to go quiet rather than asking for frames for ever.
    GoToCity(40);
    SettleFully();
    cityZoomedOut = engine.LastFrame.SceneInstancesDrawn;
    idleWhenFar = cityZoomedOut <= 1;

    // The same view with no city at all, for comparison.
    engine.Scene = null;
    GoToCity(0.25);
    SettleFully();
    gl.Finish();
    cityOff = Path.Combine(outDir, "61-city-off.png");
    SavePng(gl, width, height, cityOff);

    Console.WriteLine($"   instances: {cityInstances} at street level, " +
                      $"{cityNoMovers} with traffic off, {cityZoomedOut} from far off");
    Console.WriteLine($"   buildings change the picture by {Diff(cityStatic, cityOff):F2}; " +
                      $"traffic marks {ChangedFraction(cityOn, cityStatic):P2} of the pixels");
}

// ---- which way a vehicle faces, and whether a distant city keeps the page awake -----------

Console.WriteLine();
Console.WriteLine("-- scene orientation and culling --");

double carAxisDegrees = double.NaN;
int farInstances = -1;
double moversWithTerrain = 0, moversWithoutTerrain = 0;

{
    // A single car on a single street running exactly north-east, looked at from straight above.
    // One car, because a row of them would line up along the street whichever way each one faced,
    // and the average would look right while every car was crosswise.
    const double H = 20037508.342789244;
    static double MercY(double lat) => Math.Log(Math.Tan((90 + lat) * Math.PI / 360.0)) * H / Math.PI;
    static double LatOf(double y) => (Math.Atan(Math.Exp(y * Math.PI / H)) * 360.0 / Math.PI) - 90;

    // A short street, so the one car on it is certainly inside the frame below rather than
    // somewhere along a kilometre of road.
    double lon0 = 4.90, lat0 = 52.36;
    double dlon = 0.0004;                                // about 27 m east at this latitude
    double dx = dlon / 180.0 * H;
    double lat1 = LatOf(MercY(lat0) + dx);               // the same distance north
    double lon1 = lon0 + dlon;

    var json = $$"""
    {"name":"Synthetic","bbox":[{{lat0.ToString(CultureInfo.InvariantCulture)}},{{lon0.ToString(CultureInfo.InvariantCulture)}},{{lat1.ToString(CultureInfo.InvariantCulture)}},{{lon1.ToString(CultureInfo.InvariantCulture)}}],
     "buildings":[],
     "streets":[{"r":[[{{lon0.ToString(CultureInfo.InvariantCulture)}},{{lat0.ToString(CultureInfo.InvariantCulture)}}],[{{lon1.ToString(CultureInfo.InvariantCulture)}},{{lat1.ToString(CultureInfo.InvariantCulture)}}]]}]}
    """;

    using var synthetic = new MemoryStream(Encoding.UTF8.GetBytes(json));
    engine.Scene = CityScene.Load(synthetic, cars: 1, walkers: 0);
    engine.ShowMovers = true;
    engine.TerrainOptions.Enabled = false;               // nothing to bury the car in
    engine.Camera.CenterX = engine.Scene.Anchor.X;
    engine.Camera.CenterY = engine.Scene.Anchor.Y;
    engine.Camera.Resolution = 0.11;                     // about 60 m across, a car some 65 px
    engine.Camera.Pitch = 0;
    engine.Camera.Bearing = 0;
    engine.Camera.Projection = ProjectionMode.Orthographic;
    engine.InvalidateNow();
    SettleFully();
    gl.Finish();
    var withCar = Path.Combine(outDir, "64-yaw-car.png");
    SavePng(gl, width, height, withCar);

    engine.ShowMovers = false;
    engine.InvalidateNow();
    SettleFully();
    gl.Finish();
    var withoutCar = Path.Combine(outDir, "65-yaw-nocar.png");
    SavePng(gl, width, height, withoutCar);
    engine.ShowMovers = true;

    carAxisDegrees = LongAxisDegrees(withCar, withoutCar);
    Console.WriteLine($"   a car on a north-east street lies along {carAxisDegrees:F1} deg " +
                      $"(45 is correct, -45 would be crosswise)");
}

{
    // The district loaded, but the camera on another continent: nothing of it can be on screen,
    // and nothing about it should keep asking for frames.
    if (File.Exists(cityPath))
    {
        using var stream = File.OpenRead(cityPath);
        engine.Scene = CityScene.Load(stream);
        engine.TerrainOptions.Enabled = true;
        engine.Camera.CenterX = -8237642; engine.Camera.CenterY = 4970241;   // New York
        engine.Camera.Resolution = 2;
        engine.Camera.Pitch = 55;
        engine.Camera.Projection = ProjectionMode.Perspective;
        engine.InvalidateNow();
        SettleFully();
        farInstances = engine.LastFrame.SceneInstancesDrawn;
        Console.WriteLine($"   over New York with Amsterdam loaded: {farInstances} instances");
    }
}

{
    // Terrain off, nothing can be underground; terrain on, the traffic has to stand on it. If the
    // second marks far fewer pixels than the first, the cars are buried in the ground.
    if (File.Exists(cityPath))
    {
        using var stream = File.OpenRead(cityPath);
        engine.Scene = CityScene.Load(stream);
        foreach (var terrainOn in new[] { false, true })
        {
            engine.TerrainOptions.Enabled = terrainOn;
            engine.Camera.CenterX = engine.Scene.Anchor.X;
            engine.Camera.CenterY = engine.Scene.Anchor.Y;
            engine.Camera.Resolution = 0.8;
            engine.Camera.Pitch = 55;
            engine.Camera.Bearing = 20;
            engine.Camera.Projection = ProjectionMode.Perspective;

            engine.ShowMovers = true; engine.InvalidateNow(); SettleFully(); gl.Finish();
            var on = Path.Combine(outDir, terrainOn ? "66-movers-terrain.png" : "67-movers-flat.png");
            SavePng(gl, width, height, on);
            engine.ShowMovers = false; engine.InvalidateNow(); SettleFully(); gl.Finish();
            var off = Path.Combine(outDir, terrainOn ? "68-static-terrain.png" : "69-static-flat.png");
            SavePng(gl, width, height, off);
            engine.ShowMovers = true;

            var fraction = ChangedFraction(on, off);
            if (terrainOn) moversWithTerrain = fraction; else moversWithoutTerrain = fraction;
        }
        Console.WriteLine($"   traffic visible: {moversWithoutTerrain:P2} on flat ground, " +
                          $"{moversWithTerrain:P2} on terrain");
    }
}

failures += Check("spinning in place does not refetch what it already has",
    spin2 <= Math.Max(5, spin1 / 10),
    $"second turn fetched {spin2} tiles against {spin1} on the first");
failures += Check("spinning fast, with everything on, settles too",
    fast3 <= Math.Max(10, fast1 / 5),
    $"third fast turn fetched {fast3} against {fast1} on the first");
if (File.Exists(cityPath))
{
    failures += Check("the city draws its buildings, cars and people",
        cityInstances > 400, $"{cityInstances} instances drawn");
    failures += Check("buildings draw on their own when the traffic is switched off",
        cityNoMovers == 1, $"{cityNoMovers} instances with movers off");
    // The instance count alone is not evidence of anything: cars that are submitted but drawn
    // underground report exactly the same number as cars on the street. Both of those happened
    // while this was being built, so each layer is checked against the frame without it.
    failures += Check("buildings put pixels on the screen",
        Diff(cityStatic, cityOff) > 2.0, $"diff against no city at all = {Diff(cityStatic, cityOff):F2}");
    failures += Check("the traffic puts pixels on the screen, not just instances in a buffer",
        // Only a fraction of a percent, because at this angle the buildings hide most of the
        // streets. It is still hundreds of pixels against none at all when the traffic is buried,
        // which is the failure this is here to catch.
        ChangedFraction(cityOn, cityStatic) > 0.0002,
        $"{ChangedFraction(cityOn, cityStatic):P2} of pixels differ from buildings alone");
    failures += Check("models stop drawing when they are smaller than a pixel",
        idleWhenFar, $"{cityZoomedOut} instances drawn at 40 m/px");
}

failures += Check("a vehicle faces along its street, not across it",
    Math.Abs(carAxisDegrees - 45) < 22,
    $"long axis at {carAxisDegrees:F1} deg, wanted about 45");

if (File.Exists(cityPath))
{
    failures += Check("a city on another continent draws nothing and keeps nothing awake",
        farInstances == 0, $"{farInstances} instances drawn from New York");
    failures += Check("the traffic stands on the terrain rather than inside it",
        moversWithTerrain > moversWithoutTerrain * 0.5,
        $"{moversWithTerrain:P2} with terrain against {moversWithoutTerrain:P2} on flat ground");
}

failures += Check("a jump to a new place still draws something, not background",
    worstJump >= 90, $"worst first-frame coverage {worstJump}%");

// Roads: an image diff alone is too forgiving, because a mostly-transparent overlay changes few
// pixels. Count the tiles that actually resolved an overlay texture instead.
failures += Check("the road overlay changes the picture", Diff(aerialNoRoads, aerialRoads) > 0.3,
    $"diff = {Diff(aerialNoRoads, aerialRoads):F2}");
failures += Check("every drawn tile gets the road overlay",
    roadsDrawn > 0 && roadsCovered >= roadsDrawn,
    $"{roadsCovered} with roads of {roadsDrawn} drawn");
failures += Check("roads survive zooming past the overlay's deepest level",
    deepDrawn > 0 && deepCovered >= deepDrawn,
    $"{deepCovered} with roads of {deepDrawn} drawn, past z19");
failures += Check("adding an overlay does not disturb the basemap",
    Math.Abs(roadsDrawn - aerialDrawn) <= Math.Max(2, aerialDrawn / 10),
    $"{aerialDrawn} tiles without roads vs {roadsDrawn} with");
failures += Check("without the filter, the grey no-data tile fills the view",
    greyUnfiltered > 0.5, $"placeholder grey covers {greyUnfiltered:P1}");
failures += Check("the filter keeps the grey no-data tile off the screen",
    greyFiltered < 0.01, $"placeholder grey covers {greyFiltered:P1}");
failures += Check("and falls back to real coarse imagery rather than going blank",
    oceanDrawn > 0, $"{oceanDrawn} tiles drawn");

failures += Check("changing opacity and re-setting the same source refetches nothing",
    ovAfterOpacity >= ovBefore && coveredAfterOpacity >= coveredBefore,
    $"textures {ovBefore} -> {ovAfterOpacity}, covered {coveredBefore} -> {coveredAfterOpacity}");
failures += Check("turning roads off and on again comes back fully covered",
    coveredWithRoadsOff == 0 && drawnAfterToggle > 0 && coveredAfterToggle >= drawnAfterToggle,
    $"{coveredWithRoadsOff} off, then {coveredAfterToggle} of {drawnAfterToggle}");

// With terrain on, the camera sees the same ground as with it off, so it must not suddenly demand
// levels that do not exist. A fixed relief allowance above the eye used to send this to level 21.
failures += Check("relief shading changes a flat-coloured basemap",
    Diff(shadeOff, shadeNw) > 2.0, $"diff = {Diff(shadeOff, shadeNw):F2}");
failures += Check("strength 0 is pixel-identical to no shading at all",
    Diff(shadeOff, shadeZero) < 0.01, $"diff = {Diff(shadeOff, shadeZero):F2}");
failures += Check("changing strength relights without rebuilding a mesh",
    shadeFrames > 0 && meshesAfterShade == meshesBeforeShade,
    $"{shadeFrames} frames, meshes {meshesBeforeShade} -> {meshesAfterShade}");
// The decisive one for the sign of the slope: a north-west light has to brighten the north-west
// face of a cone and darken the south-east. Flip either gradient and this reverses.
failures += Check("shading does not burn the basemap to white or crush it to black",
    blownOn.High - blownOff.High < 0.02 && blownOn.Low - blownOff.Low < 0.02,
    $"white {blownOff.High:P2} -> {blownOn.High:P2}, black {blownOff.Low:P2} -> {blownOn.Low:P2}");
failures += Check("a north-west light brightens the north-west slopes",
    nwLight > seLight, $"nw={nwLight:F1} vs se={seLight:F1}");
failures += Check("moving the light to the south-east swaps which side is lit",
    seDark > nwDark, $"nw={nwDark:F1} vs se={seDark:F1}");
failures += Check("relief shading adds no straight seam of its own",
    seamScore - seamControl < 3.0,
    $"straight-edge {seamControl:F2} unshaded -> {seamScore:F2} shaded");
// The targeted one: look only at the column where two elevation tiles meet, and compare the
// brightness step there with the columns just either side. A seam makes that column stand out.
failures += Check("an elevation tile boundary is no worse than an ordinary tile edge",
    boundaryColumns.Count > 0 && boundarySeam <= Math.Max(plainSeam, 1.2) + 0.15,
    $"elevation boundary {boundarySeam:F2}x vs ordinary tile edge {plainSeam:F2}x");

failures += Check("terrain does not inflate the level of detail",
    terrainOnDeepest <= 19 && terrainOnFailed == 0,
    $"deepest level {terrainOnDeepest}, {terrainOnFailed} failed requests");

// ---- the sun ------------------------------------------------------------------------
//
// The light can be driven by a simulated clock rather than by the two sliders. Checked here
// because the interesting part is not the astronomy — that has its own tests against the real
// sky — but whether it reaches the pixels: the hillshade has to fade with the sun, and the
// ground has to go dark after it sets.
Console.WriteLine();
Console.WriteLine("The sun");
engine.ClearOverlaySource();
engine.SetTerrainEnabled(true);
engine.TerrainOptions.Exaggeration = 1.5;
engine.TerrainOptions.HillshadeStrength = 0.7;
engine.Camera.CenterX = rainier.X; engine.Camera.CenterY = rainier.Y;
engine.Camera.Resolution = 30.0;
engine.Camera.Pitch = 50;
engine.Camera.Bearing = 0;
engine.Camera.Projection = ProjectionMode.Perspective;
Volatile.Write(ref dirty, true);
SettleFully();

double MeanBrightness(string path)
{
    using var bmp = SKBitmap.Decode(path);
    if (bmp is null) return 0;
    long sum = 0; long n = 0;
    for (int y = 0; y < bmp.Height; y += 2)
        for (int x = 0; x < bmp.Width; x += 2)
        {
            var p = bmp.GetPixel(x, y);
            sum += p.Red + p.Green + p.Blue; n += 3;
        }
    return n == 0 ? 0 : (double)sum / n;
}

var sunDir = Path.Combine(outDir, "sun");
Directory.CreateDirectory(sunDir);
string RenderSun(string name)
{
    for (int i = 0; i < 6; i++) engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
    var path = Path.Combine(sunDir, name + ".png");
    SavePng(gl, width, height, path);
    return path;
}

engine.Sun.Enabled = true;
// Rainier is at about 122 degrees west, so local noon is around 20:00 UTC and local midnight
// around 08:00.
engine.Sun.SetTime(new DateTimeOffset(2025, 6, 21, 20, 0, 0, TimeSpan.Zero));
var noonPath = RenderSun("noon");
var noonAltitude = engine.Sun.AngleAt(46.85, -121.76).AltitudeDegrees;
var noonDaylight = engine.Daylight;
var noonBrightness = MeanBrightness(noonPath);

engine.Sun.SetTime(new DateTimeOffset(2025, 6, 21, 8, 0, 0, TimeSpan.Zero));
var nightPath = RenderSun("night");
var nightAltitude = engine.Sun.AngleAt(46.85, -121.76).AltitudeDegrees;
var nightDaylight = engine.Daylight;
var nightBrightness = MeanBrightness(nightPath);

Console.WriteLine($"   midsummer noon at Rainier: sun {noonAltitude:F1}° up, daylight {noonDaylight:F2}, mean brightness {noonBrightness:F1}");
Console.WriteLine($"   the same place at night  : sun {nightAltitude:F1}° up, daylight {nightDaylight:F2}, mean brightness {nightBrightness:F1}");

failures += Check("the simulated sun is high at local noon and below the horizon at local midnight",
    noonAltitude > 50 && nightAltitude < 0, $"noon {noonAltitude:F1}°, night {nightAltitude:F1}°");
failures += Check("daylight follows the sun rather than the clock",
    noonDaylight > 0.99 && nightDaylight < 0.01, $"{noonDaylight:F2} by day, {nightDaylight:F2} at night");
failures += Check("night actually darkens the map",
    nightBrightness < noonBrightness * 0.5, $"{noonBrightness:F1} by day, {nightBrightness:F1} at night");
// ---- switching the sun off puts the light back ----
//
// The two light sliders are the user's setting, not the sun's. Without saving and restoring
// them, turning the sun off at night left the map lit from one degree above the horizon for
// ever — a state no slider could produce. Checked on pixels, with nothing reset by hand: the
// frame afterwards has to be the frame from before.
engine.Sun.Enabled = false;
engine.TerrainOptions.LightAzimuthDegrees = 290;
engine.TerrainOptions.LightAltitudeDegrees = 38;
var beforeSunPath = RenderSun("light-before");
engine.Sun.SetTime(new DateTimeOffset(2025, 12, 21, 10, 0, 0, TimeSpan.Zero));
engine.Sun.Enabled = true;
var duringSunPath = RenderSun("light-during");
engine.Sun.Enabled = false;
var afterSunPath = RenderSun("light-after");

var beforeSun = MeanBrightness(beforeSunPath);
var duringSun = MeanBrightness(duringSunPath);
var afterSun = MeanBrightness(afterSunPath);
Console.WriteLine($"   light set by hand {beforeSun:F1}, sun on {duringSun:F1}, sun off again {afterSun:F1}");
failures += Check("turning the sun on actually moves the light",
    Math.Abs(duringSun - beforeSun) > 5, $"{beforeSun:F1} -> {duringSun:F1}");
failures += Check("turning the sun off puts the light back where it was",
    Math.Abs(afterSun - beforeSun) < 0.5, $"{beforeSun:F1} before, {afterSun:F1} after");

engine.TerrainOptions.LightAzimuthDegrees = 315;
engine.TerrainOptions.LightAltitudeDegrees = 45;
var restoredPath = RenderSun("sun-off");
failures += Check("with the sun off the map is lit as before",
    Math.Abs(MeanBrightness(restoredPath) - noonBrightness) < noonBrightness * 0.35,
    $"{MeanBrightness(restoredPath):F1} against {noonBrightness:F1} at noon");

// ---- optional graphics-card features ------------------------------------------------
//
// Every one of these is a switch, and a switch that silently does nothing is worse than no
// switch at all. So each check here is written to fail when the feature is off: turning the
// feature off is how the check was verified, not an afterthought.
Console.WriteLine();
Console.WriteLine("Optional graphics-card features");
var caps = engine.Capabilities ?? throw new InvalidOperationException("no GL capabilities");
Console.WriteLine($"   this context offers: {caps.FeatureSummary}");

// Multisampling antialiases the edges of geometry, not the contents of a texture. A flat
// textured ground plane has no silhouette, so measuring there would show nothing however well
// the feature worked. Rainier tilted over puts a mountain ridge against open sky: a long
// diagonal silhouette, which is exactly what aliases.
engine.ClearOverlaySource();
engine.SetTerrainEnabled(true);
engine.TerrainOptions.Exaggeration = 1.6;
engine.Camera.CenterX = rainier.X; engine.Camera.CenterY = rainier.Y;
engine.Camera.Resolution = 24.0;
engine.Camera.Pitch = 68;
engine.Camera.Bearing = 20;              // off-axis, so the ridge line is diagonal and steps
engine.Camera.Projection = ProjectionMode.Perspective;
Volatile.Write(ref dirty, true);
SettleFully();

var gpuDir = Path.Combine(outDir, "gpu");
Directory.CreateDirectory(gpuDir);

string RenderTo(string name)
{
    for (int i = 0; i < 4; i++) engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
    var path = Path.Combine(gpuDir, name + ".png");
    SavePng(gl, width, height, path);
    return path;
}

// --- multisampling ---
engine.Gpu.Multisampling = 0;
var msaaOffPath = RenderTo("msaa-off");
var (offColours, offEdges, offSoft) = EdgeProfile(msaaOffPath);

engine.Gpu.Multisampling = 4;
var msaaOnPath = RenderTo("msaa-4x");
var msaaReport = engine.GpuFeatures;
var (onColours, onEdges, onSoft) = EdgeProfile(msaaOnPath);
var msaaStatus = msaaReport.Features.First(f => f.Name == "msaa");
Console.WriteLine($"   msaa off: {offEdges} hard edges, {offSoft} soft, {offColours} colours");
Console.WriteLine($"   msaa 4x : {onEdges} hard edges, {onSoft} soft, {onColours} colours   [{msaaStatus}]");

failures += Check("multisampling turns on and says so",
    msaaStatus.Active == "4x", msaaStatus.ToString());
// The decisive pair: antialiasing replaces hard steps with blends, so the number of distinct
// colours must rise and the number of hard steps must fall. Both, or it is not antialiasing.
failures += Check("multisampling softens hard edges",
    onEdges < offEdges * 0.9, $"{offEdges} -> {onEdges} hard edges");
// A second, independent statement: more samples must antialias more. One threshold can be met
// by accident, or by the picture simply changing; a monotone response to the sample count
// cannot. Anything that is not really sampling the geometry will not produce this ordering.
engine.Gpu.Multisampling = 8;
var msaa8Path = RenderTo("msaa-8x");
var (_, edges8, _) = EdgeProfile(msaa8Path);
Console.WriteLine($"   msaa 8x : {edges8} hard edges");
failures += Check("more samples antialias more, in order",
    offEdges > onEdges && onEdges > edges8, $"{offEdges} (off) > {onEdges} (4x) > {edges8} (8x)");

// Worth recording rather than asserting: the renderer already fades distant ground towards the
// background, so the horizon is soft before multisampling touches it. The edges this wins back
// are the near ones — terrain silhouettes and building walls — not the skyline.
var offBlend = SilhouetteBlend(msaaOffPath);
var onBlend = SilhouetteBlend(msaaOnPath);
Console.WriteLine($"   skyline blend pixels {offBlend} -> {onBlend} (small: the distance fade already softens the horizon)");
// Guards against a resolve that produced something, but not the scene.
failures += Check("the resolved frame is still the same picture",
    Diff(msaaOffPath, msaaOnPath) < 12.0, $"diff = {Diff(msaaOffPath, msaaOnPath):F2}");
failures += Check("the resolved frame is not blank",
    onColours > 500, $"{onColours} distinct colours");

// The highest the switch allows, against what this context allows. On a card with room the two
// agree; where they do not, the shortfall has to be stated rather than silently applied.
engine.Gpu.Multisampling = 16;
engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
var cappedStatus = engine.GpuFeatures.Features.First(f => f.Name == "msaa");
if (caps.MaxSamples >= 16)
    failures += Check("a context with room for 16x gives 16x",
        cappedStatus.Active == "16x" && cappedStatus.Reason.Length == 0, cappedStatus.ToString());
else
    failures += Check("a context without room for 16x caps it and says so",
        cappedStatus.IsOn && cappedStatus.Reason.Length > 0, cappedStatus.ToString());
engine.Gpu.Multisampling = 0;
engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
failures += Check("multisampling off returns to the host framebuffer",
    engine.GpuFeatures.Features.First(f => f.Name == "msaa").Active == "off",
    engine.GpuFeatures.Features.First(f => f.Name == "msaa").ToString());

// --- GPU timing ---
engine.Gpu.GpuTiming = true;
double? gpuMs = null;
for (int i = 0; i < 20 && gpuMs is null; i++)
    gpuMs = engine.RenderFrame(0, width, height, 1.0, 1.0 / 60).GpuMs;
var timingStatus = engine.GpuFeatures.Features.First(f => f.Name == "gpu timing");
Console.WriteLine($"   gpu timing: {timingStatus}  -> {(gpuMs is { } g ? g.ToString("F2") + " ms" : "no reading")}");
if (caps.SupportsTimerQuery)
{
    // A number, and a believable one: a frame this renderer draws is well under a tenth of a
    // second, and exactly zero would mean the query returned nothing rather than measured nothing.
    failures += Check("the GPU timer returns a plausible frame time",
        gpuMs is > 0 and < 100, gpuMs?.ToString("F3") ?? "null");
}
else
{
    failures += Check("where there is no timer query, none is claimed",
        timingStatus.Active == "off" && timingStatus.Reason.Length > 0, timingStatus.ToString());
}
engine.Gpu.GpuTiming = false;

// --- anisotropy reaching textures that already exist ---
// The trap this guards: a texture keeps the filtering it was created with, so changing the
// setting looks like it worked while every tile on screen still has the old level.
engine.Gpu.Anisotropy = 16f;
engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
var (checkedTex, atSixteen) = AnisotropyOfLiveTextures(gl, 16f);
Console.WriteLine($"   anisotropy 16x: {atSixteen} of {checkedTex} resident textures at 16x");
failures += Check("raising anisotropy reaches tiles already loaded",
    checkedTex > 10 && atSixteen == checkedTex, $"{atSixteen}/{checkedTex} textures at 16x");
engine.Gpu.Anisotropy = 8f;
engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
var (backTex, atEight) = AnisotropyOfLiveTextures(gl, 8f);
failures += Check("lowering it again reaches them too",
    backTex > 10 && atEight == backTex, $"{atEight}/{backTex} textures back at 8x");

// --- sizing the caches from video memory ---
//
// The switch raises a ceiling, so it can only matter where the ceiling actually binds. Reading
// the report back would prove only that the driver answered; what has to be shown is that the
// cache the renderer ends up with is bigger. So: set a deliberately small ceiling, ask for a
// view that wants more tiles than it allows, and look at the capacity that results.
var ceilingBefore = engine.TextureCacheSize;
engine.TextureCacheSize = 200;
engine.Gpu.SizeCachesFromVideoMemory = false;
engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
var capacityCapped = engine.BaseLayerCapacity;
engine.Gpu.SizeCachesFromVideoMemory = true;
engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
var capacityFromVram = engine.BaseLayerCapacity;
var vramStatus = engine.GpuFeatures.Features.First(f => f.Name == "vram sizing");
Console.WriteLine($"   vram sizing: {vramStatus}");
Console.WriteLine($"   tile cache with a 200-tile ceiling: {capacityCapped} -> {capacityFromVram} sized from VRAM");
if (caps.SupportsGpuMemoryInfo)
{
    failures += Check("free video memory reads back as a believable figure",
        vramStatus.IsOn, vramStatus.ToString());
    failures += Check("sizing from video memory actually enlarges the cache",
        capacityFromVram > capacityCapped, $"{capacityCapped} -> {capacityFromVram} tiles");
}
else
{
    failures += Check("where video memory cannot be read, the switch says so",
        !vramStatus.IsOn && vramStatus.Reason.Length > 0, vramStatus.ToString());
    failures += Check("and the cache is left exactly as the ceiling set it",
        capacityFromVram == capacityCapped, $"{capacityCapped} -> {capacityFromVram} tiles");
}
engine.Gpu.SizeCachesFromVideoMemory = false;
engine.TextureCacheSize = ceilingBefore;
engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
failures += Check("the cache ceiling setting itself is untouched by any of this",
    engine.TextureCacheSize == ceilingBefore, $"{ceilingBefore} -> {engine.TextureCacheSize}");

// --- choosing the settings for this device ---
//
// The invariant that matters, and the one that has already drifted once: a preset must only ask
// for things this context can give. Anything it asks for and does not get comes back in
// Unavailable with a reason, so that list being empty is the whole check — it catches both a
// policy that is too bold for the device and a capability flag that claims more than the
// backend delivers.
Console.WriteLine($"   device: {caps.DeviceClass}, {caps.Renderer}");
foreach (var preset in new[] { GpuPreset.Balanced, GpuPreset.Quality })
{
    engine.AutoConfigureGpu = GpuPreset.Off;
    engine.Gpu.Multisampling = 0;
    engine.Gpu.Anisotropy = 1f;
    engine.Gpu.GpuTiming = true;          // so the preset turning it off is visible
    engine.AutoConfigureGpu = preset;
    engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
    var chosen = engine.GpuFeatures;
    var refused = string.Join("; ", chosen.Unavailable.Select(f => f.ToString()));
    Console.WriteLine($"   {preset,-8} -> msaa {engine.Gpu.Multisampling}x aniso {engine.Gpu.Anisotropy:0.#}x"
        + $" timing {engine.Gpu.GpuTiming} shadows {engine.Gpu.RayTracedShadows:0.##}  [{chosen.Summary}]");
    failures += Check($"the {preset.ToString().ToLowerInvariant()} preset asks this context for nothing it cannot give",
        refused.Length == 0, refused.Length == 0 ? "nothing was refused" : refused);
    failures += Check($"the {preset.ToString().ToLowerInvariant()} preset leaves GPU timing off",
        !engine.Gpu.GpuTiming, $"gpu timing {engine.Gpu.GpuTiming}");
    failures += Check($"the {preset.ToString().ToLowerInvariant()} preset asks for no ray tracing on a GL context",
        engine.Gpu.RayTracedShadows == 0f, $"shadows {engine.Gpu.RayTracedShadows}");
}

// Applied once per context, so a setting made afterwards is not taken away again on the next
// frame. This is the rule the documentation states, and it is cheap to get wrong.
engine.Gpu.Multisampling = 8;
for (int i = 0; i < 3; i++) engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
failures += Check("a setting made after the preset is left alone",
    engine.Gpu.Multisampling == 8, $"multisampling {engine.Gpu.Multisampling}x");

engine.AutoConfigureGpu = GpuPreset.Off;
engine.Gpu.Multisampling = 0;
engine.Gpu.Anisotropy = 8f;
engine.Gpu.GpuTiming = false;
engine.Gpu.SizeCachesFromVideoMemory = false;
engine.Gpu.RayTracedShadows = 0f;
engine.Gpu.BuildingFacades = 0f;
engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);

// --- the capability record against what asking actually gets you ---
//
// The other direction from the preset check. "Nothing was refused" catches a record that claims
// too much; this catches one that claims too little, which is just as misleading now that the
// record is what a caller reads before deciding what to ask for. Vulkan reported no timer query
// while timing worked perfectly, for exactly this want of a check.
{
    var claims = new (string Feature, bool Claimed, Action TurnOn)[]
    {
        ("msaa",            caps.SupportsMultisampling,  () => engine.Gpu.Multisampling = 4),
        ("anisotropy",      caps.SupportsAnisotropy,     () => engine.Gpu.Anisotropy = 8f),
        ("gpu timing",      caps.SupportsTimerQuery,     () => engine.Gpu.GpuTiming = true),
        ("vram sizing",     caps.SupportsGpuMemoryInfo,  () => engine.Gpu.SizeCachesFromVideoMemory = true),
        ("ray shadows",     caps.SupportsRayQuery,       () => engine.Gpu.RayTracedShadows = 0.5f),
        ("building facades", caps.SupportsBuildingFacades, () => engine.Gpu.BuildingFacades = 1f),
    };
    foreach (var (feature, claimed, turnOn) in claims)
    {
        engine.Gpu.Multisampling = 0;
        engine.Gpu.Anisotropy = 1f;
        engine.Gpu.GpuTiming = false;
        engine.Gpu.SizeCachesFromVideoMemory = false;
        engine.Gpu.RayTracedShadows = 0f;
        engine.Gpu.BuildingFacades = 0f;
        turnOn();
        for (int i = 0; i < 3; i++) engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
        var status = engine.GpuFeatures.Features.FirstOrDefault(f => f.Name == feature);
        var worked = status.Name is not null && !status.Disappointed;
        Console.WriteLine($"   {feature,-17} capability says {(claimed ? "yes" : "no "),-3}  asking got {(worked ? "it" : "refused")}   [{status}]");
        failures += Check($"the capability record tells the truth about {feature}",
            claimed == worked,
            claimed ? $"claimed, and asking {(worked ? "worked" : "was REFUSED")}"
                    : $"not claimed, and asking {(worked ? "WORKED anyway" : "was refused")}");
    }
    engine.Gpu.Multisampling = 0;
    engine.Gpu.Anisotropy = 8f;
    engine.Gpu.GpuTiming = false;
    engine.Gpu.SizeCachesFromVideoMemory = false;
    engine.Gpu.RayTracedShadows = 0f;
    engine.Gpu.BuildingFacades = 0f;
    engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
}

// --- a preset survives a context coming back ---
//
// Avalonia drops the context on a tab switch and hands the same card back. Re-running the
// preset there would quietly take away everything set since, which is the opposite of the
// documented rule, so this goes through the real detach path rather than asserting the flag.
{
    engine.AutoConfigureGpu = GpuPreset.Balanced;
    engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
    var chosen = engine.Gpu.Multisampling;
    engine.Gpu.Multisampling = chosen == 8 ? 4 : 8;      // something the preset would not choose
    var mine = engine.Gpu.Multisampling;
    engine.ShutdownGl();
    engine.InitializeGl(gl);
    engine.SetTerrainSource(TerrainSource.AwsTerrarium(ua));
    for (int i = 0; i < 3; i++) engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
    Console.WriteLine($"   preset chose {chosen}x, set {mine}x by hand, after re-attach: {engine.Gpu.Multisampling}x");
    failures += Check("the same device coming back does not undo what was set after the preset",
        engine.Gpu.Multisampling == mine, $"{mine}x -> {engine.Gpu.Multisampling}x");
    engine.AutoConfigureGpu = GpuPreset.Off;
    engine.Gpu.Multisampling = 0;
    engine.Gpu.Anisotropy = 8f;
    engine.Gpu.RayTracedShadows = 0f;
    engine.Gpu.BuildingFacades = 0f;
    Volatile.Write(ref dirty, true);
    SettleFully();
}

// --- what buildings are for, and the shape of their tops, on OpenGL ---
//
// Both features are mesh data, so they reach every backend — but every check of them so far has
// read back from Vulkan, and this device has never drawn either. Over a Toronto suburb, where
// the classifier places nearly everything and the roof rule picks out about half.
{
    var camWas = (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution, engine.Camera.Pitch);
    var shadeWas = engine.HillshadeStrength;

    // The Manhattan section clears the building source when it is done with it, so this has to
    // put one back. Without it the whole block measured an empty city and said so five times.
    var buildingSource = BuildingSources.OpenFreeMapAsync(ua).GetAwaiter().GetResult();
    if (buildingSource is null)
    {
        Console.WriteLine("   skipped: no building source (OpenFreeMap did not resolve)");
    }
    else
    {
    engine.SetBuildingSource(buildingSource.WithDiskCache());

    var suburb = GeoJson.ToMercator(-79.2500, 43.7700);
    engine.Camera.CenterX = suburb.X;
    engine.Camera.CenterY = suburb.Y;
    engine.Camera.Resolution = 0.5;
    engine.Camera.Pitch = 58;
    engine.HillshadeStrength = 0;
    Volatile.Write(ref dirty, true);
    SettleFully();

    int SettledBuildings()
    {
        var last = -1; var same = 0;
        for (var i = 0; i < 6000; i++)
        {
            engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
            var now = engine.BuildingTiles.BuildingCount;
            var busy = engine.BuildingTiles.WorkRemaining || engine.BuildingTiles.InFlight > 0;
            if (now == last && now > 0 && !busy) { if (++same > 60) break; }
            else same = 0;
            last = now;
            Thread.Sleep(5);
        }
        return last;
    }

    engine.BuildingTiles.Clear();
    var plainCount = SettledBuildings();
    var plainPath = RenderTo("gl-buildings-plain");

    var rebuildsBeforeSettle = engine.BuildingTiles.RebuildCount;
    engine.BuildingColours.Enabled = true;
    engine.Roofs.Enabled = true;
    var richCount = SettledBuildings();
    var rebuildsWhileSettling = engine.BuildingTiles.RebuildCount - rebuildsBeforeSettle;
    var richPath = RenderTo("gl-buildings-styled");
    Console.WriteLine($"   OpenGL over a Toronto suburb: {plainCount} buildings plain, {richCount} after,"
        + $" {engine.BuildingTiles.ClassifiedCount} classified, {engine.BuildingTiles.RoofedCount} roofed");

    failures += Check("OpenGL has the same city standing before and after",
        richCount > 0 && plainCount > 0 && Math.Abs(richCount - plainCount) < Math.Max(plainCount * 0.05, 20),
        $"{plainCount} -> {richCount}");
    // This one carries the styles-survive-a-rebuild fix. Tiles arrive before their elevation
    // does and are rebuilt from stored footprints, and the classification comes from layers
    // that rebuild does not re-read. Without carrying it across, this reads 1,930 of 6,509
    // instead of 6,470 — measured by taking the fix out, which is how the bug was found.
    Console.WriteLine($"   {rebuildsWhileSettling} tiles rebuilt from stored footprints while settling");
    failures += Check("tiles really are rebuilt from stored footprints while a city settles",
        rebuildsWhileSettling > 0, $"{rebuildsWhileSettling} rebuilds");
    failures += Check("OpenGL classifies most of a suburb, rebuilt tiles included",
        engine.BuildingTiles.ClassifiedCount > richCount * 0.6,
        $"{engine.BuildingTiles.ClassifiedCount} of {richCount}");
    failures += Check("OpenGL builds roofs on a real share of them",
        engine.BuildingTiles.RoofedCount > richCount * 0.2,
        $"{engine.BuildingTiles.RoofedCount} of {richCount}");

    var changed = ChangedFraction(plainPath, richPath);
    Console.WriteLine($"   colouring and roofs change {changed:P1} of the OpenGL frame");
    failures += Check("and the OpenGL picture actually changes",
        changed > 0.05, $"{changed:P1} of the frame");

    // Facades. These were Vulkan-only until the shader moved into the shared source, and
    // nothing on this side had ever drawn one — so this is the check that the port took.
    engine.Gpu.BuildingFacades = 1f;
    var facadePath = RenderTo("gl-buildings-facades");
    engine.Gpu.BuildingFacades = 0f;
    var facadeChanged = ChangedFraction(richPath, facadePath);
    Console.WriteLine($"   facades change {facadeChanged:P1} of the OpenGL frame");
    failures += Check("OpenGL draws facades, not only Vulkan",
        facadeChanged > 0.03, $"{facadeChanged:P1} of the frame");

    // And after dark they light up. The glow is added after the day-night mix rather than
    // scaled by it, so this is a different path through the shader from the one above.
    engine.SetDaylightForTest(0f);
    var nightPlainPath = RenderTo("gl-buildings-night-plain");
    engine.Gpu.BuildingFacades = 1f;
    var nightLitPath = RenderTo("gl-buildings-night-lit");
    engine.Gpu.BuildingFacades = 0f;
    engine.SetDaylightForTest(null);
    // Warm pixels, not any change. The night floor brightens every building pixel when facades
    // come on, so "the frame changed" would pass with the glow deleted; a lit window is warm,
    // which the floor is not.
    var warmPixels = WarmerPixels(nightPlainPath, nightLitPath);
    Console.WriteLine($"   after dark {warmPixels} pixels are lit windows on the OpenGL frame");
    failures += Check("OpenGL lights windows after dark",
        warmPixels > 2000, $"{warmPixels} warm pixels");

    // Turning terrain off and on again was tried here as a way to force a rebuild. It caused
    // none — zero, measured — so it proved nothing and has been dropped rather than left
    // passing. The rebuilds that matter happen while the city settles, above.

    // --- downtown: the all-glass skin, and the shaft with nothing on it ---
    //
    // The suburb above has neither. Both of the things this section is for live in a city
    // centre: a tower tall and plain enough to be built of glass, and the CN Tower, which is
    // 440 metres of concrete with no storey in it anywhere.
    {
        // Centred on the CN Tower, so it cannot wander out of frame as the view is tuned, with
        // the financial district standing behind it along this bearing.
        var tower = GeoJson.ToMercator(-79.3871, 43.6426);
        engine.Camera.CenterX = tower.X;
        engine.Camera.CenterY = tower.Y;
        engine.Camera.Resolution = 1.1;
        engine.Camera.Pitch = 68;
        engine.Camera.Bearing = 215;
        engine.BuildingColours.Enabled = false;   // the palette would colour over the glass tint
        engine.Gpu.BuildingFacades = 1f;
        engine.Gpu.Reflections = 0.7f;
        Volatile.Write(ref dirty, true);
        SettleFully();
        SettledBuildings();
        var downtownPath = RenderTo("gl-downtown-glass");

        // Glass is cool and stone is warm, and nothing else in this frame is cool: the basemap
        // under a city centre is grey and pink, and the sky is above the skyline rather than in
        // it. Counting blue-over-red pixels is therefore a count of glass wall on screen.
        var coolPixels = CoolPixels(downtownPath);
        Console.WriteLine($"   {coolPixels} pixels of cool glass in the downtown frame");
        failures += Check("an all-glass tower reads as glass, not as another stone box",
            coolPixels > 20000, $"{coolPixels} cool pixels");

        // And the CN Tower has no windows on it. Measured as how much the picture changes from
        // one row to the next down a strip of the shaft, against the same figure over the
        // building pixels of the whole frame — which is full of window grids, so it is high.
        // Self-calibrating, so it does not depend on this frame's exposure.
        var unitsHere = MercatorElevation.UnitsPerMetre(engine.Camera.CenterY);
        var shaft = new TileRidge.Camera.GroundProjector(engine.Camera);
        var (tx, ty, towerVisible) = shaft.ToScreen(tower.X, tower.Y, 230 * unitsHere);
        Console.WriteLine($"   the CN Tower shaft projects to ({tx:F0}, {ty:F0}) visible={towerVisible}");
        failures += Check("the CN Tower is in the downtown frame",
            towerVisible && tx > 20 && tx < width - 20 && ty > 20 && ty < height - 20,
            $"({tx:F0}, {ty:F0}) in {width}x{height}");
        if (towerVisible)
        {
            var onShaft = RowRoughness(downtownPath, (int)tx - 4, (int)ty - 90, 9, 180, out var shaftPixels);
            var onCity = RowRoughness(downtownPath, 0, 0, width, height, out _);
            Console.WriteLine($"   row-to-row roughness: shaft {onShaft:F2} over {shaftPixels} pixels,"
                + $" whole frame {onCity:F2}");
            // The pixel count is asserted as well as the roughness. A strip that fell off the
            // edge of the frame measures nothing, and nothing is smoother than concrete: this
            // check passed on an empty rectangle before the count was here.
            failures += Check("the CN Tower's shaft has no floors drawn on it",
                shaftPixels > 1000 && onShaft < onCity * 0.5,
                $"shaft {onShaft:F2} over {shaftPixels} px, against {onCity:F2} for the frame");
        }

        engine.Gpu.BuildingFacades = 0f;
        engine.Gpu.Reflections = 0f;
        engine.Camera.Resolution = 0.5;
        engine.Camera.Pitch = 58;
        engine.Camera.CenterX = suburb.X;
        engine.Camera.CenterY = suburb.Y;
        Volatile.Write(ref dirty, true);
        SettleFully();
    }

    engine.BuildingColours.Enabled = false;
    engine.Roofs.Enabled = false;
    engine.SetBuildingSource(null);
    }
    engine.HillshadeStrength = shadeWas;
    (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution, engine.Camera.Pitch) = camWas;
    Volatile.Write(ref dirty, true);
    SettleFully();
}

// --- trees ---
//
// Planted over the woodland and parkland of the same vector tiles the buildings come from. Two
// places, because one of them is the control: Stanley Park is almost all `landcover` class
// `wood`, and the Emmons Glacier on Mount Rainier is inside a national park's boundary and has
// nothing growing on it at all. Planting the park layer grew a forest on the glacier, which is
// why the layer is not read and why the second half of this is here.
{
    var camWas = (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution, engine.Camera.Pitch);
    var shadeWas = engine.HillshadeStrength;

    var treeSource = BuildingSources.OpenFreeMapAsync(ua).GetAwaiter().GetResult();
    if (treeSource is null)
    {
        Console.WriteLine("   skipped: no vector source (OpenFreeMap did not resolve)");
    }
    else
    {
    engine.SetBuildingSource(treeSource.WithDiskCache());
    engine.HillshadeStrength = 0;

    int SettledTrees()
    {
        var last = -1; var same = 0;
        for (var i = 0; i < 6000; i++)
        {
            engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
            var now = engine.TreeCount;
            var busy = engine.BuildingTiles.WorkRemaining || engine.BuildingTiles.InFlight > 0;
            if (now == last && !busy) { if (++same > 60) break; }
            else same = 0;
            last = now;
            Thread.Sleep(5);
        }
        return last;
    }

    var stanley = GeoJson.ToMercator(-123.1417, 49.3017);
    engine.Camera.CenterX = stanley.X;
    engine.Camera.CenterY = stanley.Y;
    engine.Camera.Resolution = 0.7;
    engine.Camera.Pitch = 62;
    engine.Trees.Enabled = false;
    Volatile.Write(ref dirty, true);
    SettleFully();
    SettledTrees();
    var bare = RenderTo("gl-trees-off");
    var bareGreen = GreenPixels(bare);

    engine.Trees.Enabled = true;
    var planted = SettledTrees();
    var wooded = RenderTo("gl-trees-on");
    var woodedGreen = GreenPixels(wooded);
    var treeChange = ChangedFraction(bare, wooded);

    Console.WriteLine($"   Stanley Park: {planted} trees over {engine.BuildingTiles.ResidentTiles} tiles,"
        + $" changing {treeChange:P1} of the frame; green pixels {bareGreen} -> {woodedGreen}");
    failures += Check("trees are planted over woodland",
        planted > 500, $"{planted} trees");
    failures += Check("and the picture actually changes",
        treeChange > 0.04, $"{treeChange:P1} of the frame");
    // Greener, not merely different. A frame that changed because the tiles happened to arrive
    // between the two shots would pass the check above and fail this one.
    failures += Check("and the frame goes green where they stand",
        woodedGreen > bareGreen + 20_000, $"{bareGreen} -> {woodedGreen} green pixels");

    // Thinning. Dropping the budget to a fraction of what is planted has to leave trees standing
    // across the whole view rather than cutting the far tiles out of it.
    var budgetWas = engine.Trees.MaxInstances;
    engine.Trees.MaxInstances = Math.Max(planted / 4, 200);
    var thinned = RenderTo("gl-trees-thinned");
    engine.Trees.MaxInstances = budgetWas;
    var thinnedGreen = GreenPixels(thinned);
    Console.WriteLine($"   thinned to a quarter of the budget: {thinnedGreen} green pixels");
    failures += Check("thinning leaves a wood standing, thinner",
        thinnedGreen > bareGreen + 5_000 && thinnedGreen < woodedGreen,
        $"{bareGreen} bare, {thinnedGreen} thinned, {woodedGreen} full");

    // --- a wood drawn from a model set rather than the built-in shapes ---
    //
    // Nothing is bundled with this repository: the packs worth using are other people's and
    // carry a credit requirement, so there is no file here to point at. What can break is the
    // machinery, not anyone's geometry — several parts a tree, each with a colour of its own,
    // filled together and thinned together — and a set built here exercises all of it. The
    // parts are red, which nothing in a forest is, so they can be counted.
    {
        var setWas = engine.Trees.Models;
        var trianglesWas = engine.Trees.MaxTriangles;

        var crown = Models.BroadleafCanopy();
        var skirt = Models.ConiferCanopy();
        var stem = Models.TreeTrunk();
        TreeModelPart Part(MeshBuilder mesh, float r, float g, float bl) => new()
        {
            Vertices = mesh.Vertices, Indices = mesh.Indices, Colour = new ShapeColour(r, g, bl),
        };
        // Two markers, not one shade of red for the lot. A set whose parts are all red would
        // pass this check with every part after the first dropped, because the first is red by
        // itself; marking the second part a colour the first cannot produce is what makes the
        // check able to fail.
        var parts = new[]
        {
            Part(crown, 0.86f, 0.12f, 0.10f),   // red
            Part(skirt, 0.10f, 0.16f, 0.88f),   // blue, and only on the second part
            Part(stem, 0.30f, 0.20f, 0.16f),
        };
        var variants = Enum.GetValues<TreeSpecies>().Select(sp => new TreeModelVariant
        {
            Species = sp,
            PartSlots = [0, 1, 2],
            TriangleCount = parts.Sum(x => x.TriangleCount),
            Name = sp.ToString(),
        }).ToArray();
        var redSet = new TreeModelSet(parts, variants, shadeJitter: 0.15f, attribution: "harness");

        var redBefore = RedPixels(wooded);
        var blueBefore = BluePixels(wooded);
        engine.Trees.Models = redSet;
        var replanted = SettledTrees();
        var fromModels = RenderTo("gl-trees-from-models");
        var redAfter = RedPixels(fromModels);
        var blueAfter = BluePixels(fromModels);
        Console.WriteLine($"   from a model set: {replanted} trees of {redSet.Slots} parts each,"
            + $" red pixels {redBefore} -> {redAfter}, blue {blueBefore} -> {blueAfter}");
        // The first part, in a colour no built-in tree can produce: the set is in use at all.
        failures += Check("a wood drawn from a model set uses the models' own colours",
            redAfter > redBefore + 20_000, $"{redBefore} -> {redAfter} red pixels");
        // The second part, in a colour the first cannot produce: every part of a tree reaches
        // the screen, not merely the one the old seven-slot layout would have drawn.
        failures += Check("and every part of a model is drawn, not only the first",
            blueAfter > blueBefore + 10_000, $"{blueBefore} -> {blueAfter} blue pixels");

        // The triangle ceiling, which is the one that matters once a model is seven hundred
        // triangles rather than a hundred. Squeezed to a fraction of what is planted, the wood
        // has to thin rather than vanish or stay as it was.
        engine.Trees.MaxTriangles = Math.Max(replanted * parts.Sum(x => x.TriangleCount) / 4, 5_000);
        var squeezed = RenderTo("gl-trees-triangle-budget");
        var redSqueezed = RedPixels(squeezed);
        engine.Trees.MaxTriangles = trianglesWas;
        Console.WriteLine($"   squeezed to a quarter of the triangles: red pixels {redSqueezed}"
            + $" (the instance ceiling is {engine.Trees.MaxInstances}, well above {replanted})");
        failures += Check("the triangle ceiling thins a wood of heavy models",
            redSqueezed > redBefore + 2_000 && redSqueezed < redAfter,
            $"{redAfter} full, {redSqueezed} squeezed, {redBefore} with the built-in shapes");

        engine.Trees.Models = setWas;
        SettledTrees();
    }

    // And above the gate nothing is drawn at all, because a tree below a pixel is noise. The
    // same view with trees off has to come out identical, or the gate is not a gate.
    engine.Camera.Resolution = 24;
    Volatile.Write(ref dirty, true);
    SettleFully();
    var farOff = RenderTo("gl-trees-too-far");
    engine.Trees.Enabled = false;
    var farOffBare = RenderTo("gl-trees-too-far-off");
    engine.Trees.Enabled = true;
    var farChange = ChangedFraction(farOff, farOffBare);
    Console.WriteLine($"   at 24 m to the pixel, trees on and off differ by {farChange:P2}");
    failures += Check("above the size gate no tree is drawn at all",
        farChange < 0.001, $"{farChange:P2} of the frame");
    engine.Camera.Resolution = 0.7;

    // --- the control: a glacier on Mount Rainier, inside a national park ---
    //
    // Looking straight down from close in, so that what is in frame is ice, scree and bare rock
    // and not the forest on the slopes below — which is real, and which the first version of this
    // counted and called a failure. The tile-level fact, that this ground plants nothing at all,
    // is pinned by a unit test against the same tile; what is measured here is the picture.
    var glacier = GeoJson.ToMercator(-121.7100, 46.8530);
    var fetchesBefore = engine.BuildingTiles.RequestCount;
    engine.Camera.CenterX = glacier.X;
    engine.Camera.CenterY = glacier.Y;
    engine.Camera.Pitch = 0;
    engine.Camera.Resolution = 0.9;
    engine.Trees.Enabled = false;
    Volatile.Write(ref dirty, true);
    SettleFully();
    SettledTrees();
    var bareIce = RenderTo("gl-trees-glacier-off");
    engine.Trees.Enabled = true;
    SettledTrees();
    var plantedIce = RenderTo("gl-trees-glacier-on");
    var iceGreenBefore = GreenPixels(bareIce);
    var iceGreenAfter = GreenPixels(plantedIce);
    // The mountain has to be on screen for this to mean anything. Both frames read zero green
    // pixels, which is also what an empty frame reads, so the coverage is asserted beside them:
    // without it this check passes on a blank screen, which is how the roof check once did.
    var iceCoverage = Coverage(plantedIce);
    var iceFetches = engine.BuildingTiles.RequestCount - fetchesBefore;
    Console.WriteLine($"   a glacier on Rainier from above: green pixels {iceGreenBefore} ->"
        + $" {iceGreenAfter} with trees on, over {iceCoverage:P0} of the frame"
        + $" ({iceFetches} vector tiles fetched, {engine.BuildingTiles.ResidentTiles} resident)");
    // The vector tiles have to have been asked for, or "nothing grows here" is indistinguishable
    // from "nothing was ever fetched"; and the mountain has to be on screen, or this passes on a
    // blank frame the way an earlier check in this file once did.
    failures += Check("nothing grows on a glacier inside a national park",
        iceFetches > 0 && iceCoverage > 0.9 && iceGreenAfter < iceGreenBefore + 2_000,
        $"{iceGreenBefore} -> {iceGreenAfter} green pixels over {iceCoverage:P0} of the frame,"
        + $" {iceFetches} tiles fetched");


    engine.Trees.Enabled = false;
    engine.SetBuildingSource(null);
    }
    engine.HillshadeStrength = shadeWas;
    (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution, engine.Camera.Pitch) = camWas;
    Volatile.Write(ref dirty, true);
    SettleFully();
}

// --- rain and snow ---
//
// A pass of its own, drawn last. What can go wrong is not the look of a drop but the three
// things around it: that nothing at all is drawn while it is clear, that intensity reaches the
// screen, and that a falling sky keeps asking for frames instead of stopping in mid-air.
{
    var camWas = (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution, engine.Camera.Pitch);
    var vancouver = GeoJson.ToMercator(-123.1207, 49.2827);
    engine.Camera.CenterX = vancouver.X;
    engine.Camera.CenterY = vancouver.Y;
    engine.Camera.Resolution = 0.8;
    engine.Camera.Pitch = 60;
    Volatile.Write(ref dirty, true);
    SettleFully();

    var clear = RenderTo("gl-weather-clear");

    // Clear has to cost nothing: not a faint haze, not one stray quad. Rendered again rather
    // than reusing the frame above, so this compares two draws and not one file with itself.
    engine.Weather.Kind = WeatherKind.None;
    var clearAgain = RenderTo("gl-weather-clear-again");
    var clearDrift = ChangedFraction(clear, clearAgain);
    failures += Check("a clear sky draws nothing at all",
        clearDrift < 0.0005, $"{clearDrift:P3} of the frame moved with no weather set");

    engine.Weather.Kind = WeatherKind.Rain;
    engine.Weather.Intensity = 0.7;
    var rain = RenderTo("gl-weather-rain");
    var rainChange = ChangedFraction(clear, rain);

    engine.Weather.Intensity = 0.15;
    var drizzle = RenderTo("gl-weather-drizzle");
    var drizzleChange = ChangedFraction(clear, drizzle);

    engine.Weather.Kind = WeatherKind.Snow;
    engine.Weather.Intensity = 0.7;
    var snow = RenderTo("gl-weather-snow");
    var snowChange = ChangedFraction(clear, snow);

    Console.WriteLine($"   over Vancouver: rain changes {rainChange:P1} of the frame,"
        + $" drizzle {drizzleChange:P1}, snow {snowChange:P1}"
        + $" ({engine.Weather.ParticleCount:N0} particles at 0.7)");
    failures += Check("rain reaches the screen",
        rainChange > 0.05, $"{rainChange:P1} of the frame");
    failures += Check("snow reaches the screen",
        snowChange > 0.02, $"{snowChange:P1} of the frame");
    // Intensity drives the particle count, so less of it has to cover visibly less. Were the
    // count ignored, these two would be within noise of each other.
    failures += Check("turning the intensity down leaves less of it",
        drizzleChange > 0.005 && drizzleChange < rainChange * 0.65,
        $"drizzle {drizzleChange:P1} against rain {rainChange:P1}");

    // Falling weather is never a settled view. A frame has to keep being asked for, or the rain
    // hangs in the air the moment nothing else on the map is moving.
    engine.Weather.Kind = WeatherKind.None;
    SettleFully();
    Volatile.Write(ref dirty, false);
    engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
    var idleWhenClear = !Volatile.Read(ref dirty);

    engine.Weather.Kind = WeatherKind.Rain;
    Volatile.Write(ref dirty, false);
    engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
    var busyWhenFalling = Volatile.Read(ref dirty);

    Console.WriteLine($"   settled view asks for another frame: clear {!idleWhenClear}, raining {busyWhenFalling}");
    failures += Check("a clear settled view goes quiet",
        idleWhenClear, "it kept asking for frames with no weather set");
    failures += Check("a falling sky keeps asking for frames",
        busyWhenFalling, "the rain would stop in mid-air");

    engine.Weather.Kind = WeatherKind.None;
    engine.Weather.Intensity = 0.5;
    (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution, engine.Camera.Pitch) = camWas;
    Volatile.Write(ref dirty, true);
    SettleFully();
}

// --- holding the map inside one rectangle ---
//
// The camera clamp is covered by unit tests. What they cannot see is the picture: at a tilt the
// ground runs to the horizon, so the question is what the far edge of a bounded map looks like
// once the tiles beyond it are refused. This renders it and counts how much of the frame is
// background, which is the honest way to say whether the edge reads as an edge.
{
    var boundsWas = engine.Camera.Bounds;
    var camWas = (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution, engine.Camera.Pitch);

    var toronto = TileRidge.Camera.MapBounds.Around(-79.3832, 43.6532, 12);
    var (bx0, by0, bx1, by1) = toronto.ToProjected();
    engine.Camera.Bounds = toronto;
    engine.Camera.Pitch = 60;
    engine.Camera.CenterX = (bx0 + bx1) / 2;
    engine.Camera.CenterY = (by0 + by1) / 2;
    engine.Camera.Resolution = 8;
    Volatile.Write(ref dirty, true);
    SettleFully();

    // Pushed north until the clamp holds it, so the north edge of the rectangle is in view.
    for (var i = 0; i < 60; i++) engine.Drag((width / 2.0, height / 2.0), (width / 2.0, height / 2.0 - 200));
    Volatile.Write(ref dirty, true);
    SettleFully();
    var edgePath = RenderTo("bounds-edge-pitch60");

    var selected = engine.SelectedTiles;
    var outside = selected.Count(t => !toronto.Intersects(t.Extent.MinX, t.Extent.MinY, t.Extent.MaxX, t.Extent.MaxY));
    Console.WriteLine($"   bounded to 12 km around Toronto at pitch 60: {selected.Count} tiles selected,"
        + $" {outside} outside the rectangle");
    failures += Check("a bounded map selects no tile outside its rectangle, even at a tilt",
        outside == 0 && selected.Count > 0, $"{outside} of {selected.Count} outside");

    // Within the rectangle the map still draws: a bounded map that refuses everything would
    // pass the check above and show nothing at all.
    Console.WriteLine($"   and still draws: {engine.LastFrame}");
    failures += Check("and still draws the ground inside it",
        engine.LastFrame.TilesDrawn > 10, $"{engine.LastFrame.TilesDrawn} tiles drawn");

    engine.Camera.Bounds = boundsWas;
    (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution, engine.Camera.Pitch) = camWas;
    Volatile.Write(ref dirty, true);
    SettleFully();
}

// --- losing and regaining the context while multisampling is on ---
//
// The host can take the context away: Avalonia does it on a tab change, and the sample's R key
// does it on purpose. Multisampling holds a framebuffer and two renderbuffers of its own, so
// this is the path where they would be deleted against a context that has gone, or leaked.
engine.Gpu.Multisampling = 4;
engine.Gpu.GpuTiming = true;
for (int i = 0; i < 4; i++) engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
var beforeDetach = engine.LastFrame.TilesDrawn;
engine.ShutdownGl();
engine.InitializeGl(gl);
engine.SetTerrainSource(TerrainSource.AwsTerrarium(ua));
Volatile.Write(ref dirty, true);
SettleFully();
var reattachPath = RenderTo("msaa-after-reattach");
var (_, reattachEdges, _) = EdgeProfile(reattachPath);
var afterStatus = engine.GpuFeatures.Features.First(f => f.Name == "msaa");
Console.WriteLine($"   after losing and regaining the context: {engine.LastFrame}  [{afterStatus}]");
failures += Check("the map still draws after the context is taken away and given back",
    beforeDetach > 0 && engine.LastFrame.TilesDrawn > 0,
    $"{beforeDetach} tiles before, {engine.LastFrame.TilesDrawn} after");
failures += Check("multisampling comes back with the context, rather than silently staying off",
    afterStatus.Active == "4x", afterStatus.ToString());
failures += Check("and is still antialiasing, not merely reported",
    reattachEdges < offEdges * 0.9, $"{offEdges} unantialiased -> {reattachEdges} after re-attach");
engine.Gpu.Multisampling = 0;
engine.Gpu.GpuTiming = false;

// --- a switch nobody moved must not read as a refusal ---
//
// "Disappointed" is what a caller acts on when it has to decide whether the picture it is about
// to record is the picture that was asked for, and the video renderer stops the whole render on
// one. Anisotropy at 1x reported itself as "asked 1x, got off": true as a pair of strings, and a
// refusal to anything reading the flag. 1x is what off means, so it has to read off on both
// sides. Measured against the real report from a real context, which is the only place the bug
// could ever have shown.
//
// Last in this section, deliberately, and the reason is worth writing down because it is not
// understood. Placed immediately *before* the GPU-timing checks instead, these two frames cost
// the timer its reading: "gpu timing: on -> no reading", twice in a row, with nothing else
// running. The timer is switched on after them and given twenty frames to produce a result, so
// neither the ordering nor the patience explains it. Moved to here it reads 0.21 ms. Something
// about changing a GPU setting and drawing just before the timer is created leaves it unable to
// collect, and that is as far as this goes.
engine.Gpu.Anisotropy = 1f;
engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
var anisoOff = engine.GpuFeatures.Features.First(f => f.Name == "anisotropy");
failures += Check("anisotropy at 1x reads as off rather than as a refusal",
    !anisoOff.Disappointed && anisoOff.Active == "off", anisoOff.ToString());
engine.Gpu.Anisotropy = 8f;
engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
var anisoOn = engine.GpuFeatures.Features.First(f => f.Name == "anisotropy");
failures += Check("anisotropy a context can provide is not reported as a refusal",
    !anisoOn.Disappointed && anisoOn.IsOn, anisoOn.ToString());

// ---- 9g. the sky ------------------------------------------------------------------------
//
// Tilted past the horizon, with the atmosphere drawn behind the map. Everything here is read
// off the frame rather than out of the shader: the shader is the thing under test.
{
    var skyDir = Path.Combine(outDir, "sky");
    Directory.CreateDirectory(skyDir);

    var savedMaxPitch = engine.Camera.MaxPitch;
    var savedPitch = engine.Camera.Pitch;
    var savedRes = engine.Camera.Resolution;
    var savedBearing = engine.Camera.Bearing;
    var savedCentre = (engine.Camera.CenterX, engine.Camera.CenterY);
    var savedAzimuth = engine.TerrainOptions.LightAzimuthDegrees;
    var savedAltitude = engine.TerrainOptions.LightAltitudeDegrees;
    var savedMode = engine.Camera.Projection;
    var savedLevel = engine.LightLevel;

    engine.Camera.MaxPitch = MapCamera.PitchCeiling;
    engine.Camera.Projection = ProjectionMode.Perspective;
    engine.Camera.CenterX = rainier.X;
    engine.Camera.CenterY = rainier.Y;
    engine.Camera.Resolution = 24.0;
    engine.Camera.Bearing = 0;
    engine.Camera.Pitch = 85;
    engine.SetTerrainEnabled(true);
    engine.TerrainOptions.Exaggeration = 1.0;
    engine.TerrainOptions.LightAltitudeDegrees = 45;
    engine.TerrainOptions.LightAzimuthDegrees = 90;          // due east, square across the view
    engine.Sky.Enabled = false;
    SettleFully();

    string Frame(string name)
    {
        for (var i = 0; i < 4; i++) engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
        gl.Finish();
        var path = Path.Combine(skyDir, name + ".png");
        SavePng(gl, width, height, path);
        return path;
    }

    var noSky = Frame("00-off");

    // A sky that is off must leave the frame exactly as it was, bit for bit: everything here is
    // opt-in, and an existing application that never asks for one must see no change at all.
    engine.Sky.Enabled = true;
    engine.Sky.Enabled = false;
    var offAgain = Frame("01-off-again");
    failures += Check("a sky switched off and on again leaves the frame untouched",
        ChangedPixels(noSky, offAgain, 0) == 0,
        $"{ChangedPixels(noSky, offAgain, 0)} pixels differ");

    engine.Sky.Enabled = true;
    var sunEast = Frame("02-sun-east");

    // Where the rays say the horizon is. Everything above it is sky and nothing below it is.
    var (_, basisUp, basisForward) = engine.Camera.GetBasis();
    var tanHalf = Math.Tan(engine.Camera.FieldOfView * Math.PI / 360.0);
    var horizonRow = (int)Math.Round((1.0 - -basisForward.Z / (basisUp.Z * tanHalf)) * 0.5 * height);

    // The sky has to be there at all: the frame must change above the horizon and not below it,
    // where the ground is opaque and nothing the sky does can reach.
    var above = ChangedFractionInRegion(noSky, sunEast, 0.0, Math.Max(horizonRow - 20, 1) / (double)height);
    var below = ChangedFractionInRegion(noSky, sunEast, Math.Min(horizonRow + 120, height - 2) / (double)height, 1.0);
    failures += Check("the sky fills the frame above the horizon",
        above > 0.9, $"{above:P1} of the band above the horizon changed (row {horizonRow})");
    failures += Check("and leaves the opaque ground below it alone",
        below < 0.02, $"{below:P2} of the near ground changed");

    // The sun's side is brighter. Measured as one frame against the other with the sun moved
    // across, so the mountain and everything else in the frame are identical between them and
    // the only difference is where the sun is: a sky that ignored the sun entirely, or mirrored
    // it, fails both halves at once.
    engine.TerrainOptions.LightAzimuthDegrees = 270;          // due west
    var sunWest = Frame("03-sun-west");
    // Only the rows above the horizon. Measured over the whole frame this passed with the sun
    // deleted from the sky shader entirely: the terrain's own hillshading moves when the sun
    // does, and swamped the sky it was supposed to be measuring.
    var skyRows = (0, Math.Max(horizonRow - 10, 2));
    var eastGain = BrightenedInBand(sunEast, sunWest, eastHalf: true, skyRows.Item1, skyRows.Item2);
    var westGain = BrightenedInBand(sunEast, sunWest, eastHalf: false, skyRows.Item1, skyRows.Item2);
    failures += Check("moving the sun east brightens the east of the sky",
        eastGain > 3.0, $"east {eastGain:+0.00;-0.00} west {westGain:+0.00;-0.00}");
    failures += Check("and darkens the west by the same move",
        westGain < -3.0, $"east {eastGain:+0.00;-0.00} west {westGain:+0.00;-0.00}");

    // By day the sky is blue overhead and pale at the horizon; at a low sun the horizon is red.
    engine.TerrainOptions.LightAzimuthDegrees = 90;
    engine.TerrainOptions.LightAltitudeDegrees = 45;
    var day = Frame("04-day");
    var dayHigh = MeanColour(day, 0, 60);
    var dayLow = MeanColour(day, Math.Max(horizonRow - 40, 70), Math.Max(horizonRow - 6, 80));
    failures += Check("the sky overhead is blue",
        dayHigh.B > dayHigh.R + 30 && dayHigh.B > dayHigh.G + 10,
        $"overhead rgb {dayHigh.R:F0},{dayHigh.G:F0},{dayHigh.B:F0}");
    failures += Check("and pales towards the horizon",
        dayLow.R > dayHigh.R + 40 && dayLow.G > dayHigh.G + 20,
        $"near the horizon {dayLow.R:F0},{dayLow.G:F0},{dayLow.B:F0} against {dayHigh.R:F0},{dayHigh.G:F0},{dayHigh.B:F0}");

    engine.TerrainOptions.LightAltitudeDegrees = 2;
    var dusk = Frame("05-dusk");
    var duskLow = MeanColour(dusk, Math.Max(horizonRow - 40, 70), Math.Max(horizonRow - 6, 80));
    failures += Check("a low sun turns the horizon red rather than leaving it blue",
        duskLow.R > duskLow.B * 1.8 && duskLow.R > dayLow.B * 0.4,
        $"dusk horizon {duskLow.R:F0},{duskLow.G:F0},{duskLow.B:F0} against day {dayLow.R:F0},{dayLow.G:F0},{dayLow.B:F0}");

    // And does it without drawing a line where the two sides of the horizon meet. A fractional
    // power in the height curve put one there: its slope is infinite at zero, so the rows either
    // side of the horizon changed many times faster than the rest of the sky.
    var step = WorstRowStep(dusk, Math.Max(horizonRow - 12, 2), Math.Min(horizonRow + 12, height - 2));
    var typical = TypicalRowStep(dusk, Math.Max(horizonRow - 12, 2), Math.Min(horizonRow + 12, height - 2));
    failures += Check("and without a line along the horizon",
        step < Math.Max(typical * 3.0, 3.0), $"worst row step {step:F2}, typical {typical:F2}");

    // The map's own light level reaches the sky. It did not at first: the night mix took the
    // larger of the sun's own height and the daylight level, so a hand-dimmed map kept a sky at
    // noon. The glass reflects through the same function, so this covers that too.
    engine.TerrainOptions.LightAltitudeDegrees = 45;
    var full = Frame("06-light-full");
    engine.LightLevel = 0.25f;
    var dim = Frame("07-light-dim");
    var fullSky = MeanColour(full, 0, 60);
    var dimSky = MeanColour(dim, 0, 60);
    var ratio = (dimSky.R + dimSky.G + dimSky.B) / Math.Max(fullSky.R + fullSky.G + fullSky.B, 1e-6);
    failures += Check("dimming the map dims the sky with it",
        ratio is > 0.15 and < 0.4, $"the sky kept {ratio:P0} of its brightness at a light level of 25%");
    engine.LightLevel = savedLevel;

    // And after dark the sky is a night sky rather than a hole. The first version multiplied the
    // whole colour by how light the map is, which is zero once the sun is more than six degrees
    // down -- taking the night colour with it and leaving pure black, which the probe read as a
    // luminance of 0.0 and nothing then in the harness would have caught.
    var sunWas = engine.Sun.Enabled;
    engine.Sun.Enabled = true;
    engine.Sun.SetTime(new DateTimeOffset(2026, 6, 21, 10, 0, 0, TimeSpan.Zero));   // ~3am local
    var night = Frame("09-night");
    var nightSky = MeanColour(night, 0, 60);
    failures += Check("the sky after dark is a night sky, not a hole in the frame",
        nightSky.R + nightSky.G + nightSky.B > 8,
        $"night sky rgb {nightSky.R:F1},{nightSky.G:F1},{nightSky.B:F1}");
    failures += Check("and is blue rather than grey",
        nightSky.B > nightSky.R * 1.4,
        $"night sky rgb {nightSky.R:F1},{nightSky.G:F1},{nightSky.B:F1}");
    failures += Check("and far darker than the same sky by day",
        nightSky.R + nightSky.G + nightSky.B < (dayHigh.R + dayHigh.G + dayHigh.B) * 0.2,
        $"night {nightSky.R + nightSky.G + nightSky.B:F0} against day {dayHigh.R + dayHigh.G + dayHigh.B:F0}");
    engine.Sun.Enabled = sunWas;

    // Switched off in a flat 2D map, where there is no eye to cast a ray from and no horizon to
    // put a sky above: a map seen from straight down has a backdrop, not a sky.
    engine.Camera.Projection = ProjectionMode.Orthographic;
    engine.Camera.Pitch = 0;
    SettleFully();
    Frame("08-flat");
    failures += Check("no sky is drawn on a flat 2D map",
        !engine.SkyDrawn, $"SkyDrawn={engine.SkyDrawn}");

    engine.Camera.MaxPitch = savedMaxPitch;
    engine.Camera.Pitch = savedPitch;
    engine.Camera.Resolution = savedRes;
    engine.Camera.Bearing = savedBearing;
    engine.Camera.CenterX = savedCentre.CenterX;
    engine.Camera.CenterY = savedCentre.CenterY;
    engine.Camera.Projection = savedMode;
    engine.TerrainOptions.LightAzimuthDegrees = savedAzimuth;
    engine.TerrainOptions.LightAltitudeDegrees = savedAltitude;
    engine.Sky.Enabled = false;
}

// --- a placed model's height above the ground ---
//
// The height has to be a real number of metres: the same 300 m whether the terrain is switched
// off, exaggerated once or exaggerated twice. It is not drawn that way by accident. The scene
// shader multiplies an instance's height by the ground scale, which carries the exaggeration and
// is zero with the terrain off, so this pass applies the exaggeration to the ground part on the
// processor and hands the shader the plain scale instead. Get that wrong in either direction and
// an aeroplane either sits on the runway with the terrain off, or climbs when someone drags the
// exaggeration up. Both were true before.
//
// Measured as the mean row of the model's own red pixels, against a frame with no model in it at
// all. The control matters: a predicate looking for red finds plenty of it in aerial imagery, and
// a mean taken over that says nothing. Everything here is also checked for being on screen, since
// a model lifted clean out of the frame would otherwise read as a model that never moved.
{
    var camWas = (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
        engine.Camera.Pitch, engine.Camera.Bearing);
    var terrainWas = (engine.TerrainOptions.Enabled, engine.TerrainOptions.Exaggeration);

    var calgary = GeoJson.ToMercator(-114.0719, 51.0447);
    engine.Camera.CenterX = calgary.X;
    engine.Camera.CenterY = calgary.Y;
    engine.Camera.Resolution = 4;
    engine.Camera.Bearing = 0;
    engine.Camera.Pitch = 55;

    // A car is a fraction of a pixel at this zoom, so stand a deliberately large red block there.
    var body = Models.Car();
    var verts = body.Vertices;
    for (var i = 0; i + 2 < verts.Length; i += MeshBuilder.Stride)
    { verts[i] *= 60f; verts[i + 1] *= 60f; verts[i + 2] *= 60f; }
    var block = new ModelMesh
    {
        Parts = [new ModelPart
        {
            Vertices = verts,
            Indices = body.Indices,
            Colour = new ShapeColour(1f, 0f, 0f),
        }],
        Min = new System.Numerics.Vector3(-150, -150, 0),
        Max = new System.Numerics.Vector3(150, 150, 90),
        Name = "altitude block",
    };

    // Where the red is, and how much of it there is, so a reading taken off the imagery can be
    // told apart from a reading taken off the model.
    (long Count, double MeanRow, int Lo, int Hi) Red(string path)
    {
        using var bmp = SKBitmap.Decode(path);
        double sum = 0; long count = 0; int lo = int.MaxValue, hi = -1;
        for (var y = 0; y < bmp.Height; y++)
            for (var x = 0; x < bmp.Width; x++)
            {
                var c = bmp.GetPixel(x, y);
                if (c.Red > 150 && c.Green < 90 && c.Blue < 90)
                { sum += y; count++; if (y < lo) lo = y; if (y > hi) hi = y; }
            }
        return (count, count == 0 ? double.NaN : sum / count, lo, hi);
    }

    var lifts = new Dictionary<string, (double At100, double At300)>();
    foreach (var (terrain, exaggeration) in new[] { (false, 1.0), (true, 1.0), (true, 2.0) })
    {
        engine.TerrainOptions.Enabled = terrain;
        engine.TerrainOptions.Exaggeration = exaggeration;
        var tag = terrain ? $"on-x{exaggeration:F0}" : "off";
        engine.PlacedModels.Clear();
        Volatile.Write(ref dirty, true);
        SettleFully();

        var control = Red(RenderTo($"gl-altitude-{tag}-control"));
        var rows = new double[3];
        var ok = true;
        var at = 0;
        foreach (var metres in new double[] { 0, 100, 300 })
        {
            engine.PlacedModels.Clear();
            engine.PlacedModels.Upsert("block", calgary.X, calgary.Y, block,
                tint: new ShapeColour(1f, 0f, 0f), metresAboveGround: metres);
            for (var f = 0; f < 10; f++)
            { engine.RenderFrame(0, width, height, 1.0, 1.0 / 60); Thread.Sleep(8); }
            var red = Red(RenderTo($"gl-altitude-{tag}-plus{metres:F0}"));
            rows[at++] = red.MeanRow;
            // The model has to be the thing being measured, and all of it has to be on screen.
            var itsOwn = red.Count - control.Count;
            if (itsOwn < 500 || red.Lo <= 1 || red.Hi >= height - 2) ok = false;
            Console.WriteLine($"   terrain {tag}, +{metres,3:F0} m: {itsOwn} red px of its own,"
                + $" rows {red.Lo}-{red.Hi}, mean row {red.MeanRow:F1}");
        }
        failures += Check($"the model is on screen and measurable, terrain {tag}",
            ok, $"control {control.Count} red px");
        // Rows run down the saved image, so going up is a row going down: measure it that way
        // round, and a positive number means a model that rose.
        lifts[tag] = (rows[0] - rows[1], rows[0] - rows[2]);
    }

    var off = lifts["off"]; var one = lifts["on-x1"]; var two = lifts["on-x2"];
    Console.WriteLine($"   rows risen: terrain off {off.At100:F1}/{off.At300:F1},"
        + $" x1 {one.At100:F1}/{one.At300:F1}, x2 {two.At100:F1}/{two.At300:F1}  (+100 m/+300 m)");

    // With the terrain off the ground scale is zero, which used to take anything flying with it:
    // 0 m, 100 m and 300 m all drew at the identical row.
    failures += Check("a height above the ground lifts a model with the terrain switched off",
        off.At100 > 10 && off.At300 > off.At100 * 2,
        $"+100 m moved it {off.At100:F1} rows, +300 m moved it {off.At300:F1}");
    // And it is the same lift however the ground is stretched. The old channel doubled: 2.06x.
    failures += Check("and the same lift whatever the terrain exaggeration",
        Math.Abs(two.At100 - one.At100) < 4 && Math.Abs(two.At300 - one.At300) < 8,
        $"x1 {one.At100:F1}/{one.At300:F1} against x2 {two.At100:F1}/{two.At300:F1}");
    // The three configurations have to agree with each other, not merely be self-consistent.
    failures += Check("and the same lift with the terrain off as with it on",
        Math.Abs(off.At300 - one.At300) < 8,
        $"off {off.At300:F1} against on {one.At300:F1}");

    // The symbol floor: a model too small to see is scaled up to a size that can be seen, and
    // only when asked. Read at a zoom where the real thing is a fraction of a pixel.
    engine.TerrainOptions.Enabled = false;
    engine.Camera.Resolution = 60;
    engine.PlacedModels.Clear();
    var car = Models.Car();
    var tiny = new ModelMesh
    {
        Parts = [new ModelPart
        {
            Vertices = car.Vertices,
            Indices = car.Indices,
            Colour = new ShapeColour(1f, 0f, 0f),
        }],
        Min = new System.Numerics.Vector3(-0.9f, -2.2f, 0),
        Max = new System.Numerics.Vector3(0.9f, 2.2f, 1.7f),
        Name = "car",
    };
    engine.PlacedModels.Upsert("car", calgary.X, calgary.Y, tiny, tint: new ShapeColour(1f, 0f, 0f));
    Volatile.Write(ref dirty, true);
    SettleFully();
    var floorControl = Red(RenderTo("gl-symbol-floor-off"));
    (long Count, double MeanRow, int Lo, int Hi) RedAtFloor(double pixels, string name)
    {
        engine.PlacedModels.MinimumPixels = pixels;
        for (var f = 0; f < 10; f++)
        { engine.RenderFrame(0, width, height, 1.0, 1.0 / 60); Thread.Sleep(8); }
        return Red(RenderTo(name));
    }
    var floorSmall = RedAtFloor(12, "gl-symbol-floor-12px").Count;
    var floorLarge = RedAtFloor(40, "gl-symbol-floor-40px").Count;
    engine.PlacedModels.MinimumPixels = 0;
    Console.WriteLine($"   a 4.4 m car at 60 m/px: {floorControl.Count} red px at its own size,"
        + $" {floorSmall} at a 12 px floor, {floorLarge} at 40 px");
    failures += Check("a model smaller than a pixel is invisible without the floor",
        floorControl.Count < 40, $"{floorControl.Count} red px");
    failures += Check("and visible with one",
        floorSmall > floorControl.Count + 10, $"{floorControl.Count} -> {floorSmall} red px");
    // Not merely visible: the size asked for is the size drawn. A floor that clamped to some
    // fixed size of its own would pass the check above and fail this one.
    failures += Check("and the size asked for is the size drawn",
        floorLarge > floorSmall * 4, $"{floorSmall} px at 12 against {floorLarge} at 40");

    // The floor has to hold across the whole frame, not only in the middle of it. A tilted view
    // puts the top of the frame several times further away than the centre, so a size worked out
    // from the camera's own resolution - one number, for the centre - leaves anything up there
    // well under the floor. Asked of the projection at each model's own spot instead, a car near
    // the horizon covers about the same pixels as one at the centre. Same car, same floor, moved
    // away from the camera: that is the whole difference between the two ways of doing it.
    var near = RedAtFloor(40, "gl-symbol-floor-near");
    engine.PlacedModels.Clear();
    // Bearing 0 faces north, so further north is further away and higher up the frame.
    engine.PlacedModels.Upsert("car", calgary.X, calgary.Y + 14000, tiny,
        tint: new ShapeColour(1f, 0f, 0f));
    var far = RedAtFloor(40, "gl-symbol-floor-far");
    engine.PlacedModels.MinimumPixels = 0;
    Console.WriteLine($"   at a 40 px floor: {near.Count} red px at the centre (row {near.MeanRow:F0}),"
        + $" {far.Count} at 14 km further off (row {far.MeanRow:F0})");
    failures += Check("the far car is genuinely further up the frame",
        far.Count > 20 && far.MeanRow < near.MeanRow - 50,
        $"row {far.MeanRow:F0} against {near.MeanRow:F0}, {far.Count} red px");
    // Measured: 238 px of 334 with the floor sized at the model's own spot, 150 with it sized
    // from the view centre. The bar sits between the two rather than beside one of them. It is
    // not the full 334 because the floor holds the width a model covers, and a tilted view still
    // foreshortens its length: a car further off is as wide and reads as flatter.
    failures += Check("and the floor holds out there, not just at the view centre",
        far.Count > near.Count * 0.58,
        $"{near.Count} px at the centre against {far.Count} out there");

    engine.PlacedModels.Clear();
    (engine.TerrainOptions.Enabled, engine.TerrainOptions.Exaggeration) = terrainWas;
    (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
        engine.Camera.Pitch, engine.Camera.Bearing) = camWas;
    Volatile.Write(ref dirty, true);
    SettleFully();
}

// --- meshes handed over in bulk ---
//
// The bulk layer keeps its copies relative to their own middle rather than to the camera, which
// is what lets a set that holds still be uploaded once and then cost nothing while the map is
// panned. That anchoring is also the thing most likely to be quietly wrong: get the stretch or
// the offset out by a factor and every copy lands somewhere plausible but not where it was put.
//
// So the check is a comparison, not a count. The same car at the same coordinates goes through
// both layers in turn, and the two frames have to agree. A bulk set drawn at its own anchor with
// the wrong stretch would still draw cars, still change the frame, and still pass anything that
// merely asked whether something appeared.
{
    var camWas = (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
        engine.Camera.Pitch, engine.Camera.Bearing);
    var terrainWas = engine.TerrainOptions.Enabled;
    engine.TerrainOptions.Enabled = false;

    var miami = GeoJson.ToMercator(-80.1300, 25.7900);
    engine.Camera.CenterX = miami.X;
    engine.Camera.CenterY = miami.Y;
    engine.Camera.Resolution = 0.6;
    engine.Camera.Pitch = 50;
    engine.Camera.Bearing = 0;

    var car = Models.Car();
    var marker = new ModelMesh
    {
        Parts = [new ModelPart
        {
            Vertices = car.Vertices,
            Indices = car.Indices,
            Colour = new ShapeColour(1f, 0f, 0f),
        }],
        Min = new System.Numerics.Vector3(-0.9f, -2.2f, 0),
        Max = new System.Numerics.Vector3(0.9f, 2.2f, 1.6f),
        Name = "car",
    };

    // Spread over a kilometre, so an anchor at their middle is a long way from most of them and
    // a wrong stretch shows up as a spreading error rather than a shift.
    var spots = new List<(double X, double Y, double Yaw)>();
    for (var i = 0; i < 40; i++)
    {
        var a = i * 0.37;
        spots.Add((miami.X + Math.Cos(a) * (20 + i * 4.5), miami.Y + Math.Sin(a) * (20 + i * 4.5), i * 9));
    }

    long RedOf(string path)
    {
        using var bmp = SKBitmap.Decode(path);
        long count = 0;
        for (var y = 0; y < bmp.Height; y++)
            for (var x = 0; x < bmp.Width; x++)
            {
                var c = bmp.GetPixel(x, y);
                if (c.Red > 150 && c.Green < 90 && c.Blue < 90) count++;
            }
        return count;
    }

    engine.Instances.Clear();
    engine.PlacedModels.Clear();
    Volatile.Write(ref dirty, true);
    SettleFully();
    var emptyPath = RenderTo("gl-bulk-none");
    var emptyRed = RedOf(emptyPath);

    // Through the placement layer.
    foreach (var (x, y, yaw) in spots)
        engine.PlacedModels.Add(new MapModelPlacement($"p{x:F0}{y:F0}", x, y, marker, yaw));
    for (var f = 0; f < 12; f++)
    { engine.RenderFrame(0, width, height, 1.0, 1.0 / 60); Thread.Sleep(6); }
    var placedPath = RenderTo("gl-bulk-placements");
    var placedRed = RedOf(placedPath);
    engine.PlacedModels.Clear();

    // The same cars, through the bulk layer.
    var set = engine.Instances.Add("cars", marker);
    var copies = new MapInstance[spots.Count];
    for (var i = 0; i < spots.Count; i++)
        copies[i] = new MapInstance
        {
            X = spots[i].X, Y = spots[i].Y,
            YawDegrees = (float)spots[i].Yaw,
            Colour = new ShapeColour(1f, 0f, 0f),
        };
    set.Set(copies);
    for (var f = 0; f < 12; f++)
    { engine.RenderFrame(0, width, height, 1.0, 1.0 / 60); Thread.Sleep(6); }
    var bulkPath = RenderTo("gl-bulk-instances");
    var bulkRed = RedOf(bulkPath);

    var differ = ChangedFraction(placedPath, bulkPath);
    Console.WriteLine($"   40 cars: {emptyRed} red px with none, {placedRed} as placements,"
        + $" {bulkRed} in bulk; the two frames differ by {differ:P3}");

    failures += Check("a bulk set draws its copies",
        bulkRed > emptyRed + 400, $"{emptyRed} -> {bulkRed} red px");
    failures += Check("and lands them exactly where placements put them",
        differ < 0.0005, $"{differ:P3} of pixels differ");
    // Not a tautology: both have to have drawn something, or two blank frames would agree.
    failures += Check("and both ways actually drew the cars",
        placedRed > emptyRed + 400 && Math.Abs(placedRed - bulkRed) < placedRed * 0.02,
        $"placements {placedRed}, bulk {bulkRed}");

    // Hiding a set takes it off the map without giving its buffers back.
    set.Visible = false;
    for (var f = 0; f < 6; f++) engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
    var hiddenRed = RedOf(RenderTo("gl-bulk-hidden"));
    set.Visible = true;
    for (var f = 0; f < 6; f++) engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
    var backRed = RedOf(RenderTo("gl-bulk-shown"));
    Console.WriteLine($"   hidden {hiddenRed} red px, shown again {backRed}");
    failures += Check("hiding a set takes it off the map",
        hiddenRed <= emptyRed + 50, $"{hiddenRed} red px against {emptyRed} with no set at all");
    failures += Check("and showing it again brings it back unchanged",
        Math.Abs(backRed - bulkRed) < 50, $"{bulkRed} -> {backRed} red px");

    // A height above the ground works the same here as for a placement. Measured as the mean
    // row the cars occupy rather than as "the frame changed", which a set flying clean out of
    // the top of the frame also does: at 220 m and this zoom that is exactly what happened, and
    // the check read a convincing 0.21% while there was nothing left on screen to measure.
    double MeanRedRow(string path)
    {
        using var bmp = SKBitmap.Decode(path);
        double sum = 0; long count = 0;
        for (var y = 0; y < bmp.Height; y++)
            for (var x = 0; x < bmp.Width; x++)
            {
                var c = bmp.GetPixel(x, y);
                if (c.Red > 150 && c.Green < 90 && c.Blue < 90) { sum += y; count++; }
            }
        return count == 0 ? double.NaN : sum / count;
    }

    var groundRow = MeanRedRow(bulkPath);
    for (var i = 0; i < copies.Length; i++) copies[i].MetresAboveGround = 25;
    set.Set(copies);
    for (var f = 0; f < 8; f++) engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
    var liftedPath = RenderTo("gl-bulk-lifted");
    var liftedRed = RedOf(liftedPath);
    var liftedRow = MeanRedRow(liftedPath);
    // Rows run down the saved image, so rising is the row falling.
    var risen = groundRow - liftedRow;
    Console.WriteLine($"   lifting every copy 25 m: mean row {groundRow:F0} -> {liftedRow:F0}"
        + $" ({risen:F0} rows up), {liftedRed} red px still on screen");
    failures += Check("a height above the ground lifts a bulk copy too",
        risen > 15, $"{risen:F0} rows up");
    failures += Check("and leaves it on screen rather than lifting it out of the frame",
        liftedRed > emptyRed + 400, $"{liftedRed} red px against {emptyRed} with no set");

    engine.Instances.Clear();
    engine.PlacedModels.Clear();
    engine.TerrainOptions.Enabled = terrainWas;
    (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
        engine.Camera.Pitch, engine.Camera.Bearing) = camWas;
    Volatile.Write(ref dirty, true);
    SettleFully();
}

// --- a skeleton, posed ---
//
// Skinning is baked at import into a ring of ordinary meshes, so what reaches the card is what
// always reaches it. What can go wrong is the posing, and the way it goes wrong is a wrong
// matrix, which does not make a slightly odd figure: it makes a starburst with vertices thrown
// out across the map. So the checks here are bounded from above as well as below. "The frame
// changed" is satisfied by an explosion.
//
// The rig is built here rather than downloaded: two joints, one above the other, with the lower
// half of a tall box weighted to the bottom joint and the upper half to the top one, and a clip
// that swings the top joint over. The arm has to move, the foot has to stay, and the whole thing
// has to stay about the size of itself.
{
    var camWas = (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
        engine.Camera.Pitch, engine.Camera.Bearing);
    var terrainWas = engine.TerrainOptions.Enabled;
    engine.TerrainOptions.Enabled = false;

    var where = GeoJson.ToMercator(-80.1300, 25.7880);
    engine.Camera.CenterX = where.X;
    engine.Camera.CenterY = where.Y;
    engine.Camera.Resolution = 0.09;
    engine.Camera.Pitch = 70;
    engine.Camera.Bearing = 0;

    var rigged = BenderGlb();
    var model = ModelAnimation.Load(new MemoryStream(rigged),
        new ModelFit { HeightMetres = 12, TextureColours = 0 }, poses: 8);
    Console.WriteLine($"   {model}");

    // Red by dominance rather than by brightness. A tinted surface is drawn at its colour times
    // the light on it, so a face turned away from the sun is a dark red that an "R over 150"
    // test does not count: the first version of this reported four of the eight poses missing,
    // and the four were the ones whose faces happened to be dimly lit. What identifies the
    // figure is that red beats green and blue, at any brightness above the background.
    (long Count, double MeanRow, int Lo, int Hi, int Left, int Right) Red(string path)
    {
        using var bmp = SKBitmap.Decode(path);
        long count = 0; double sum = 0;
        int lo = int.MaxValue, hi = -1, left = int.MaxValue, right = -1;
        for (var y = 0; y < bmp.Height; y++)
            for (var x = 0; x < bmp.Width; x++)
            {
                var c = bmp.GetPixel(x, y);
                if (c.Red > 40 && c.Red > c.Green * 2 && c.Red > c.Blue * 2)
                {
                    count++; sum += y;
                    if (y < lo) lo = y;
                    if (y > hi) hi = y;
                    if (x < left) left = x;
                    if (x > right) right = x;
                }
            }
        return (count, count == 0 ? double.NaN : sum / count, lo, hi, left, right);
    }

    engine.Instances.Clear();
    engine.PlacedModels.Clear();
    Volatile.Write(ref dirty, true);
    SettleFully();
    var bare = Red(RenderTo("gl-skin-none"));

    // Every pose of the ring, stood in a row through the bulk layer, which is how a crowd is
    // drawn: one set per pose, each copy sorted into the pose its own phase has reached.
    var walkers = engine.Instances.AddAnimated("posed", model);
    var copies = new MapInstance[model.Poses.Count];
    var phases = new float[model.Poses.Count];
    for (var i = 0; i < copies.Length; i++)
    {
        copies[i] = new MapInstance
        {
            X = where.X + (i - (copies.Length - 1) / 2.0) * 9,
            Y = where.Y,
            Colour = new ShapeColour(1f, 0f, 0f),
        };
        phases[i] = (float)(model.DurationSeconds * i / copies.Length);
    }
    walkers.Set(copies, phases);
    for (var f = 0; f < 10; f++)
    { engine.RenderFrame(0, width, height, 1.0, 1.0 / 60); Thread.Sleep(8); }
    var posedShot = RenderTo("gl-skin-posed");
    var posed = Red(posedShot);

    // One copy per pose, so no two share a bucket and the set really is drawing all of them.
    var perPose = walkers.CountsByPose;
    Console.WriteLine($"   {copies.Length} copies over {perPose.Count} poses: {string.Join(",", perPose)}");
    failures += Check("every copy lands in its own pose",
        perPose.Count == copies.Length && perPose.All(n => n == 1),
        string.Join(",", perPose));
    failures += Check("a posed figure is drawn at all",
        posed.Count > bare.Count + 3000, $"{bare.Count} -> {posed.Count} red px");

    // The bound from above. A figure twelve metres tall at 0.05 m/px is a few hundred pixels;
    // a skin with its matrices the wrong way round throws vertices across the whole frame.
    // Only meaningful once there is something to measure. Read off an empty frame these spans
    // are int.MinValue, which is under every upper bound there is: the first version of this
    // check reported "-2147483648 x -2147483648 px" and passed.
    var drew = posed.Count > 0;
    var spanX = drew ? posed.Right - posed.Left : int.MaxValue;
    var spanY = drew ? posed.Hi - posed.Lo : int.MaxValue;
    Console.WriteLine($"   the row of figures covers {spanX} x {spanY} px of a {width} x {height} frame");
    // Bounded on height alone. The row is deliberately as wide as the frame - that is what a row
    // of eight is - so width says nothing, while a skin whose matrices are wrong throws vertices
    // up and out and would fill the frame top to bottom.
    failures += Check("and is a row of figures rather than an explosion",
        drew && spanY < height * 0.45,
        drew ? $"{spanY} px tall of {height}" : "nothing was drawn at all");

    // Every pose on its own, to be sure the ring holds different poses rather than one repeated.
    var rows = new List<double>();
    var counts = new List<long>();
    for (var i = 0; i < model.Poses.Count; i++)
    {
        engine.Instances.Clear();
        var one = engine.Instances.Add($"pose{i}", model.Poses[i]);
        one.Set([new MapInstance { X = where.X, Y = where.Y, Colour = new ShapeColour(1f, 0f, 0f) }]);
        for (var f = 0; f < 6; f++) engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
        var shot = Red(RenderTo($"gl-skin-pose{i}"));
        // A pose that drew nothing is a failure, not a size of zero.
        rows.Add(shot.Count > 200 ? shot.Hi - shot.Lo : -1);
        counts.Add(shot.Count > 200 ? shot.Count : -1);
    }
    var shortest = rows.Min();
    var tallest = rows.Max();
    Console.WriteLine($"   one figure, pose by pose: height {shortest} to {tallest} px,"
        + $" area {counts.Min()} to {counts.Max()} px");
    failures += Check("every pose in the ring draws something",
        rows.All(w => w > 0), string.Join(",", rows));
    // The joint swings the top half over, about an axis that runs east to west, so what changes
    // as it bends is how tall the thing stands and how much of it faces the camera - not how
    // wide it is. Measuring the width was measuring the one dimension the bend leaves alone.
    failures += Check("the poses in the ring are different from one another",
        shortest > 0 && (tallest > shortest * 1.2 || counts.Max() > counts.Min() * 1.2),
        $"height {shortest} to {tallest} px, area {counts.Min()} to {counts.Max()} px");
    failures += Check("and none of them is a wreck",
        shortest > 0 && tallest < height * 0.5, $"tallest {tallest} px");

    engine.Instances.Clear();
    engine.PlacedModels.Clear();
    engine.TerrainOptions.Enabled = terrainWas;
    (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
        engine.Camera.Pitch, engine.Camera.Bearing) = camWas;
    Volatile.Write(ref dirty, true);
    SettleFully();
}

// --- roads drawn as geometry ---
//
// A basemap draws roads already, so "the frame changed" proves nothing here: the imagery under
// these shots is full of roads. What is measured instead is the asphalt this renderer lays down,
// which is a flat grey nothing in aerial imagery looks like, and then the paint on top of it —
// by turning the markings off and on with the roads left on, so the only thing that can have
// moved is the paint. The last of these is the one worth having: every pixel the markings change
// has to have been asphalt before they were switched on. Paint anywhere else is paint on a
// building.
{
    var camWas = (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
                  engine.Camera.Pitch, engine.Camera.Bearing);
    var terrainWas = engine.TerrainOptions.Enabled;

    var roadSource = BuildingSources.OpenFreeMapAsync(ua).GetAwaiter().GetResult();
    if (roadSource is null)
    {
        Console.WriteLine("   skipped: no vector source (OpenFreeMap did not resolve)");
    }
    else
    {
    engine.SetBuildingSource(roadSource.WithDiskCache());
    engine.SetTileSource(Basemaps.EsriWorldImagery(ua));
    engine.SetTerrainEnabled(false);

    // Midtown from straight above: a dense grid of one-way avenues, which is what carries the
    // lane dividers. Plan view so nothing is hidden behind a tower.
    var midtown = GeoJson.ToMercator(-73.981934, 40.7580);
    engine.Camera.CenterX = midtown.X;
    engine.Camera.CenterY = midtown.Y;
    engine.Camera.Resolution = 0.26;
    engine.Camera.Pitch = 0;
    engine.Camera.Bearing = 0;
    engine.Camera.Projection = ProjectionMode.Orthographic;
    engine.Roads.MaxResolution = 4.0;

    // Waits for the tiles to stop arriving AND for the rebuilds to stop, because a tile first
    // meshed before its elevation landed is rebuilt afterwards and the road moves when it is.
    // Without the second half the same code measured 92,779 asphalt pixels on one run of this
    // and 53,875 on the next: the shot was being taken while the hill was still settling.
    void SettleRoads()
    {
        Volatile.Write(ref dirty, true);
        SettleFully();
        long built = -1, rebuilt = -1;
        var quiet = 0;
        for (var i = 0; i < 8000 && quiet < 120; i++)
        {
            engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
            var busy = engine.BuildingTiles.WorkRemaining || engine.BuildingTiles.InFlight > 0
                       || engine.LastFrame.TilesInFlight > 0;
            if (!busy && engine.BuildingTiles.BuiltCount == built
                      && engine.BuildingTiles.RebuildCount == rebuilt) quiet++;
            else quiet = 0;
            built = engine.BuildingTiles.BuiltCount;
            rebuilt = engine.BuildingTiles.RebuildCount;
            Thread.Sleep(5);
        }
        gl.Finish();
    }

    engine.Roads.Enabled = false;
    SettleRoads();
    var noRoads = RenderTo("gl-roads-off");

    engine.Roads.Enabled = true;
    engine.Roads.Markings = false;
    engine.BuildingTiles.Clear();
    SettleRoads();
    var bare = RenderTo("gl-roads-nopaint");

    engine.Roads.Markings = true;
    engine.BuildingTiles.Clear();
    SettleRoads();
    var painted = RenderTo("gl-roads-on");

    var asphaltBefore = AsphaltPixels(noRoads);
    var asphaltAfter = AsphaltPixels(bare);
    var surfaceChange = ChangedFraction(noRoads, bare);
    var paintChange = ChangedFraction(bare, painted);
    var paintOnAsphalt = ChangedOverAsphalt(bare, painted);

    Console.WriteLine($"   Midtown from above: asphalt pixels {asphaltBefore} -> {asphaltAfter},"
        + $" surfaces change {surfaceChange:P1} of the frame, paint {paintChange:P2}"
        + $" of which {paintOnAsphalt:P0} lands on asphalt");

    failures += Check("roads lay a surface over the imagery",
        surfaceChange > 0.10, $"{surfaceChange:P1} of the frame");
    // Grey, not merely different. A frame that changed because a tile arrived between the two
    // shots would pass the check above and fail this one.
    failures += Check("and the surface is asphalt rather than whatever moved",
        asphaltAfter > asphaltBefore + 40_000, $"{asphaltBefore} -> {asphaltAfter} asphalt pixels");
    // Markings are thin lines on a wide road, so this is a small number by nature: Midtown from
    // above reads 0.17% of the frame, and read 0.09% before residential streets were painted.
    // What makes it a check rather than noise is the one below, which says where those pixels
    // are. With the paint off this is 0.000% exactly.
    failures += Check("markings are painted",
        paintChange > 0.0004, $"{paintChange:P3} of the frame");
    failures += Check("and not so much of the frame that they are not markings",
        paintChange < 0.06, $"{paintChange:P2} of the frame");
    failures += Check("and every stroke of paint lands on a road",
        paintOnAsphalt > 0.90, $"{paintOnAsphalt:P0} of the changed pixels were asphalt");

    // --- draped over a hill ---
    //
    // The ground travels in its own channel so the terrain exaggeration scales it while leaving
    // the road's own thickness alone. Fold the ground into the height instead and the road keeps
    // its true elevation while the hill grows past it: at two and a half times, San Francisco
    // swallows Lombard Street whole. The count is the test — a buried road draws no asphalt.
    engine.SetTerrainEnabled(true);
    var lombard = GeoJson.ToMercator(-122.4190, 37.8020);
    engine.Camera.CenterX = lombard.X;
    engine.Camera.CenterY = lombard.Y;
    engine.Camera.Resolution = 0.34;
    engine.Camera.Pitch = 66;
    engine.Camera.Bearing = 90;
    engine.Camera.Projection = ProjectionMode.Perspective;

    engine.TerrainOptions.Exaggeration = 1.0;
    engine.BuildingTiles.Clear();
    SettleRoads();
    var flatter = AsphaltPixels(RenderTo("gl-roads-hill-x1"));

    engine.TerrainOptions.Exaggeration = 2.5;
    SettleRoads();
    var steeper = AsphaltPixels(RenderTo("gl-roads-hill-x25"));

    // Both ends measured, not one. The first version of these read "more than 20,000 pixels"
    // and "at least half as many when exaggerated", and the ground channel was then zeroed on
    // purpose: the whole suite still passed. A road that ignores the terrain is not absent, it
    // is wrong — it keeps its own flat shape while the hill moves out from under it, so it half
    // disappears into the hillside and the half still showing grows when the hill is stretched.
    // Healthy reads 92,779 px and a ratio of 0.97; broken reads 30,624 and 1.46.
    var ratio = flatter > 0 ? (double)steeper / flatter : 0;
    Console.WriteLine($"   Lombard Street: asphalt {flatter} px at x1, {steeper} px at x2.5,"
        + $" ratio {ratio:F2}");
    // There was a check here that this count stayed above sixty thousand, and it has been
    // retired rather than retuned. It is still worth printing, and it is no longer worth
    // asserting: three settled runs of the same build read 68,696, 58,922 and 41,667.
    //
    // That spread is not noise and it is not the cache warming. It is when the road happened to
    // be baked. A tile is re-baked only if one of its ground samples came back null and more of
    // them have since landed; ProbeGround counts how many points have elevation, never at what
    // level - so a road built on a coarse elevation tile is never built again when a finer one
    // arrives, while the terrain mesh under it does upgrade, because _heights.HasAtLeast
    // compares levels. Measured on this hill: arriving with terrain and roads switched on
    // together draws 132,593 road pixels, and the identical view with the building tiles
    // dropped and rebuilt draws 66,004 - half as much. The coarse bake is the one that looks
    // better, because a road that has not got the hill in it floats clear of the hill. At
    // Oshawa, where the elevation lands before the roads are built, the two arms are identical
    // to the pixel.
    //
    // So this count measures the race, and the ground-channel-zeroed reading of 30,624 sits
    // inside its range besides. What does not race is in the next block: a plan orthographic
    // view, where the road's footprint is fixed and the gap against the drawn terrain is a
    // number of metres. Those read the same to six figures across every run.
    //
    // The two shots above are still written, and are still the quickest way to see a road on a
    // steep hill with your own eyes.
    //
    // --- and it no longer races, which is what the block further down measures ---
    //
    // There was a check here comparing the asphalt in two arms of this view - one where the
    // terrain and the roads arrive together, one where the terrain is already final and only the
    // roads are rebuilt - and it has been replaced rather than retuned, because counting pixels
    // cannot answer the question.
    //
    // What it measured: rebuilt reads 62,768 px twice running, to the pixel, so the settling
    // itself is not noisy. The arriving arm read 70,694 on one run and 41,825 on the next. That
    // spread is not the road failing to catch up - it is which elevation tiles the loader
    // happened to finish before the camera stopped asking, and a road correctly draped over a
    // coarser hill covers a different number of pixels from the same road over a finer one. Both
    // arms are right about their own hill; the count cannot tell that from a road that is wrong
    // about the hill it is on.
    //
    // The question is answered instead where the roads are measured against the terrain they are
    // actually drawn on, further down - the depth buffer with the roads off is the ground, with
    // them on is the road, and the difference is a number of metres whatever elevation arrived.
    // Lombard Street joins that block with its roads built while the elevation was still coming
    // in, which is the case this fix exists for.

    // There was a second check here on the ratio of those two counts, and it has been replaced
    // by the direct measurement below rather than retuned. It read "under 1.30" against a
    // healthy 0.97 and a ground-channel-zeroed 1.46 - but every one of those numbers was taken
    // while the road floated above this hill by its elevation times the Mercator stretch less
    // one, about 24 m at x1 and 60 m at x2.5. A road that high is never buried, which is what
    // made the ratio look stable. On the hill where it belongs the same pair reads 68,696 px
    // and 105,934, a ratio of 1.54: a road draped on a slope that steepens turns its face
    // towards a camera at this pitch and covers more of the frame, not less. Against a zeroed
    // ground channel at 1.46 the ratio no longer tells the two apart, while the count above
    // still does - 68,696 against 30,624 - so the count stays and the ratio goes.

    // --- on the ground, not over it, away from the sea ---
    //
    // Every check above counts pixels, and a road floating uniformly above its own hillside
    // draws the same pixels from above as one lying on it. So this one compares the two heights
    // that were really rasterised: the depth buffer with the roads off is the terrain, the same
    // buffer with them on is the road, and unprojecting both gives the gap in metres.
    //
    // It is asked away from the coast because the fault it exists to catch scales with both
    // latitude and elevation. The road's ground was once converted to map units and then scaled
    // by the shader's uGroundUnitsPerMetre as well, which draws it at the elevation times the
    // Mercator stretch squared: two centimetres over Miami, 41 m over Oshawa, 620 m over Calgary.
    // Nothing else in the suite is both high and far north.
    float[] DepthBuffer()
    {
        engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
        gl.Finish();
        var buf = new float[width * height];
        unsafe
        {
            fixed (float* q = buf)
                gl.ReadPixels(0, 0, (uint)width, (uint)height, PixelFormat.DepthComponent,
                              PixelType.Float, q);
        }
        return buf;
    }

    // Plan view and orthographic, so depth is a straight function of height and the road sits
    // over the ground it was built from rather than over something further down the hill.
    double HeightUnits(System.Numerics.Matrix4x4 vp, int px, int py, float depth)
    {
        if (!System.Numerics.Matrix4x4.Invert(vp, out var inv)) return double.NaN;
        var ndc = new System.Numerics.Vector4(
            (float)(2.0 * (px + 0.5) / width - 1.0),
            (float)(2.0 * (py + 0.5) / height - 1.0),
            depth * 2f - 1f, 1f);
        var w = System.Numerics.Vector4.Transform(ndc, inv);
        return w.Z / w.W;
    }

    // Which pixels the roads changed the colour of: the visible road, whether or not it also
    // moved the depth. Taken by colour because a surface lying flush with the ground can change
    // the picture without changing the depth to float precision.
    bool[] RoadMask(byte[] off, byte[] on)
    {
        var m = new bool[width * height];
        for (var i = 0; i < m.Length; i++)
        {
            var q = i * 4;
            m[i] = Math.Abs(on[q] - off[q]) + Math.Abs(on[q + 1] - off[q + 1])
                 + Math.Abs(on[q + 2] - off[q + 2]) > 12;
        }
        return m;
    }

    byte[] Colours()
    {
        engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
        gl.Finish();
        var c = new byte[width * height * 4];
        unsafe
        {
            gl.PixelStore(PixelStoreParameter.PackAlignment, 1);
            fixed (byte* q = c)
                gl.ReadPixels(0, 0, (uint)width, (uint)height, PixelFormat.Rgba, PixelType.UnsignedByte, q);
        }
        return c;
    }

    foreach (var (place, lon, lat, exaggerations, footprintToo, whileArriving) in new[]
             {
                 // Oshawa gets the full treatment: 107 m up at 43.9 degrees north, which is
                 // where the user who found this lives.
                 ("Oshawa", -78.86580, 43.89710, new[] { 1.0, 2.5 }, true, false),
                 ("Calgary", -114.06310, 51.04470, new[] { 1.0 }, false, false),
                 // Lombard Street, on the steepest ground in the suite, and the only arm here
                 // whose road is baked while the elevation is still arriving rather than against
                 // a terrain that has already settled. A tile used to be baked once against
                 // whatever elevation was resident and never again, so this arm is where that
                 // showed: the road kept a coarse hill's shape under a finer one. The gap is
                 // measured against the terrain in the same frame, so it does not care which
                 // elevation tiles the loader happened to finish - which is what made a pixel
                 // count useless here and a depth reading decisive.
                 //
                 // Lombard Street was here too, with its roads built while the elevation was
                 // still arriving, and it has been taken out rather than retuned. The gap it
                 // measured was healthy every time it measured anything - 0.18 m on one run and
                 // 0.10 m on the next - but how much road there was to measure was not: 133,683
                 // pixels on the first run and 4,118 on the second, from the same code, and the
                 // x2.5 arm drew no road geometry at all while the identical pair run on their
                 // own came back with four road draws four times out of four.
                 //
                 // How much of a road on a hill that steep survives the depth test depends on
                 // which elevation tiles the loader happened to finish, and on this hill that is
                 // the difference between a road and nothing. A check that cannot tell "the
                 // roads are wrong" from "the roads are not here yet" is not a check.
                 //
                 // What covers the re-bake instead: GroundLevelTests, which pin that the level
                 // an elevation answer came from is reported and that a finer one changes both
                 // the height and the level, and which were seen to fail with the level stubbed
                 // to a constant; and the two blocks here, which measure a road against the
                 // terrain it is drawn on wherever the elevation has settled.
             })
    {
        var at = GeoJson.ToMercator(lon, lat);
        engine.Camera.CenterX = at.X;
        engine.Camera.CenterY = at.Y;
        engine.Camera.Resolution = 0.30;
        engine.Camera.Pitch = 0;
        engine.Camera.Bearing = 0;
        engine.Camera.Projection = ProjectionMode.Orthographic;

        // The road's own footprint, taken with the terrain switched off. The ground term then
        // vanishes from the road and the terrain alike, both are flat, and the whole road is
        // visible - and because this is a plan orthographic view a vertex's screen position
        // depends on x and y alone, so the footprint is the same shape with the terrain on.
        // Anything missing then lost the depth test; it did not move.
        bool[]? footprint = null;
        if (footprintToo)
        {
            engine.SetTerrainEnabled(false);
            engine.Roads.Enabled = false;
            engine.BuildingTiles.Clear();
            SettleRoads();
            var flatOff = Colours();
            engine.Roads.Enabled = true;
            engine.BuildingTiles.Clear();
            SettleRoads();
            footprint = RoadMask(flatOff, Colours());
            engine.SetTerrainEnabled(true);
        }

        foreach (var exaggeration in exaggerations)
        {
            engine.TerrainOptions.Exaggeration = exaggeration;
            float[] groundOnly, withRoads;
            byte[] cOff, cOn;
            System.Numerics.Matrix4x4 vp;

            if (whileArriving)
            {
                // Everything out, then roads on from the first frame, so the first bake sees
                // whatever coarse elevation has landed by then. The two depth readings are taken
                // from the settled view by toggling the draw alone - no Clear, so the road
                // measured is the one baked during arrival rather than a fresh one.
                engine.Roads.Enabled = true;
                engine.ClearCache();
                engine.BuildingTiles.Clear();
                SettleRoads();

                vp = engine.Camera.GetViewProjection((engine.Camera.CenterX, engine.Camera.CenterY));
                withRoads = DepthBuffer();
                cOn = Colours();

                engine.Roads.Enabled = false;
                groundOnly = DepthBuffer();
                cOff = Colours();
                engine.Roads.Enabled = true;
            }
            else
            {
                engine.Roads.Enabled = false;
                engine.BuildingTiles.Clear();
                SettleRoads();
                vp = engine.Camera.GetViewProjection((engine.Camera.CenterX, engine.Camera.CenterY));
                groundOnly = DepthBuffer();
                cOff = Colours();

                engine.Roads.Enabled = true;
                engine.BuildingTiles.Clear();
                SettleRoads();
                withRoads = DepthBuffer();
                cOn = Colours();
            }
            RenderTo($"gl-roads-on-the-ground-{place.ToLowerInvariant()}-x{exaggeration:0.#}");

            var stretch = MercatorElevation.UnitsPerMetre(engine.Camera.CenterY);
            var elevation = engine.GroundMetresAt(at.X, at.Y);
            var gaps = new List<double>();
            for (var i = 0; i < withRoads.Length; i++)
            {
                // Only where the roads changed the depth, and only where both arms hit
                // something: the sky is at 1 in both and would read as no gap at all.
                if (groundOnly[i] >= 0.9999f || withRoads[i] >= 0.9999f) continue;
                if (Math.Abs(withRoads[i] - groundOnly[i]) < 1e-7f) continue;
                var hOn = HeightUnits(vp, i % width, i / width, withRoads[i]);
                var hOff = HeightUnits(vp, i % width, i / width, groundOnly[i]);
                if (double.IsNaN(hOn) || double.IsNaN(hOff)) continue;
                gaps.Add((hOn - hOff) / stretch);
            }
            gaps.Sort();
            var median = gaps.Count > 0 ? gaps[gaps.Count / 2] : double.NaN;
            var label = $"{place} at x{exaggeration:0.#}";

            Console.WriteLine($"   {label}: {elevation?.ToString("F0") ?? "no"} m up,"
                + $" stretch {stretch:F4}, {gaps.Count} road pixels,"
                + $" road sits {median:F2} m over the drawn ground");

            // A check that passes on an empty frame is worthless, and both of these would: with
            // no roads drawn there are no changed pixels and no gap to measure.
            failures += Check($"there is a road to measure at {label}",
                gaps.Count > 20_000, $"{gaps.Count} pixels changed depth");
            failures += Check($"and it is on the hillside rather than over it at {label}",
                // The road is lifted about 6.5 cm clear of the ground on purpose, and the bound
                // is wide enough for that and for the depth buffer's own slop. The fault this
                // replaces read 41.38 m at Oshawa and 619.68 m at Calgary, and twice that at
                // x2.5, so the bound has three orders of magnitude to play with.
                median is > -0.05 and < 0.35, $"{median:F2} m above the drawn ground");

            if (footprint is not null)
            {
                var drawn = RoadMask(cOff, cOn);
                int foot = 0, shown = 0;
                for (var i = 0; i < footprint.Length; i++)
                {
                    if (footprint[i]) foot++;
                    if (footprint[i] && drawn[i]) shown++;
                }
                var survives = foot > 0 ? (double)shown / foot : 0;
                Console.WriteLine($"   {label}: {shown} of {foot} footprint pixels survive"
                    + $" the depth test ({survives:P1})");
                // Nearly all of it should. A road is draped on ground sampled at its own
                // stations and edges and is flat between them, so ground that bulges inside one
                // of its pieces used to come through the asphalt: this read 81.7% at x1 and
                // 65.6% at x2.5 before each piece was probed inside and lifted until it
                // cleared, in patches well inside the carriageway rather than a fringe along
                // its edge. With the lift it reads 97.4% and 94.9%, and the ninety per cent
                // below is a floor under both rather than a target. Zeroing the ground channel
                // reads 0.0%.
                //
                // It does not reach a hundred: the lift probes three offsets across the width
                // and the middle of each piece along the road, so a bulge that misses all four
                // is still missed. What is left is small enough to be invisible at any view the
                // samples use.
                failures += Check($"and most of the road survives the depth test at {label}",
                    survives > 0.90, $"{survives:P1} of {foot} footprint pixels");
            }
        }
        engine.TerrainOptions.Exaggeration = 1.0;
    }

    engine.Roads.Enabled = false;
    engine.TerrainOptions.Exaggeration = 1.0;
    engine.SetTileSource(MapsuiInterop.OpenStreetMapSource(ua));
    }
    engine.SetTerrainEnabled(terrainWas);
    (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
        engine.Camera.Pitch, engine.Camera.Bearing) = camWas;
    engine.Camera.Projection = ProjectionMode.Perspective;
    Volatile.Write(ref dirty, true);
    SettleFully();
}

// --- water drawn as a surface ---
//
// A basemap paints water already, so "the frame changed over the sea" proves very little on its
// own. What is measured here is the thing a painted tile cannot do: how much the surface changes
// depends on where the camera is. Looked straight down into, water reflects about 2% of what is
// in front of it and all but disappears, leaving the imagery's own painting showing through;
// seen across, Fresnel approaches one and the surface becomes the sky. So the check that matters
// is the *comparison* between a plan view and a grazing one of the same stretch of sea - a flat
// opaque sheet laid over the imagery would change plan view more than a grazing one, not less,
// because a plan view is where it covers most of the frame.
{
    var camWas = (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
                  engine.Camera.Pitch, engine.Camera.Bearing);
    var terrainWas = engine.TerrainOptions.Enabled;

    var waterSource = BuildingSources.OpenFreeMapAsync(ua).GetAwaiter().GetResult();
    if (waterSource is null)
    {
        Console.WriteLine("   skipped: no vector source (OpenFreeMap did not resolve)");
    }
    else
    {
    engine.SetBuildingSource(waterSource.WithDiskCache());
    engine.SetTileSource(Basemaps.EsriWorldImagery(ua));
    engine.SetTerrainEnabled(false);
    engine.Trees.Enabled = false;
    engine.Roads.Enabled = false;

    void SettleWater()
    {
        Volatile.Write(ref dirty, true);
        SettleFully();
        long built = -1, rebuilt = -1;
        var quiet = 0;
        for (var i = 0; i < 8000 && quiet < 120; i++)
        {
            engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
            var busy = engine.BuildingTiles.WorkRemaining || engine.BuildingTiles.InFlight > 0
                       || engine.LastFrame.TilesInFlight > 0;
            if (!busy && engine.BuildingTiles.BuiltCount == built
                      && engine.BuildingTiles.RebuildCount == rebuilt) quiet++;
            else quiet = 0;
            built = engine.BuildingTiles.BuiltCount;
            rebuilt = engine.BuildingTiles.RebuildCount;
            Thread.Sleep(5);
        }
        gl.Finish();
    }

    // How much the water changed, pixel by pixel, over the pixels it changed at all.
    //
    // The distribution rather than the mean, because the mean cannot answer the question. At a
    // grazing angle most of the water on screen is a long way off and faded, so its median
    // change is *lower* than a plan view's even though the near water is far more mirror-like -
    // measured at a median of 32 against 40 while the ninetieth percentile runs 63 against 48.
    // The upper tail is where the near, most grazing water is, and that is what Fresnel moves.
    (double Covers, int P50, int P90, int P99) WaterChange(byte[] a, byte[] b)
    {
        var deltas = new List<int>();
        for (var i = 0; i < a.Length; i += 4)
        {
            var d = Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
            if (d > 10) deltas.Add(d);
        }
        deltas.Sort();
        int At(double q) => deltas.Count == 0
            ? 0 : deltas[(int)Math.Clamp(q * (deltas.Count - 1), 0, deltas.Count - 1)];
        return ((double)deltas.Count / (width * height), At(0.50), At(0.90), At(0.99));
    }

    byte[] WaterShot()
    {
        engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
        gl.Finish();
        var c = new byte[width * height * 4];
        unsafe
        {
            gl.PixelStore(PixelStoreParameter.PackAlignment, 1);
            fixed (byte* q = c)
                gl.ReadPixels(0, 0, (uint)width, (uint)height, PixelFormat.Rgba, PixelType.UnsignedByte, q);
        }
        return c;
    }

    // Off Miami Beach, looking east out over the Atlantic. This is the tile the unit tests read:
    // the sea is one polygon over 68.7% of it, so there is a great deal of water on screen and
    // no doubt about where it is.
    var beach = GeoJson.ToMercator(-80.1300, 25.7907);
    engine.Camera.CenterX = beach.X;
    engine.Camera.CenterY = beach.Y;
    engine.Camera.Resolution = 2.2;
    engine.Camera.Bearing = 270;                 // bearing turns the map, so the view faces east
    engine.Camera.Projection = ProjectionMode.Perspective;

    // Grazing first.
    engine.Camera.Pitch = 72;
    engine.Water.Enabled = false;
    engine.BuildingTiles.Clear();
    SettleWater();
    var grazingDry = WaterShot();

    engine.Water.Enabled = true;
    engine.BuildingTiles.Clear();
    SettleWater();
    var grazingWet = WaterShot();
    RenderTo("gl-water-grazing");
    var grazing = WaterChange(grazingDry, grazingWet);

    // Then straight down at the same stretch of sea.
    engine.Camera.Pitch = 0;
    engine.Water.Enabled = false;
    engine.BuildingTiles.Clear();
    SettleWater();
    var planDry = WaterShot();

    engine.Water.Enabled = true;
    engine.BuildingTiles.Clear();
    SettleWater();
    var planWet = WaterShot();
    RenderTo("gl-water-plan");
    var plan = WaterChange(planDry, planWet);

    Console.WriteLine($"   Miami Beach grazing: covers {grazing.Covers:P1},"
        + $" p50 {grazing.P50} p90 {grazing.P90} p99 {grazing.P99}");
    Console.WriteLine($"   Miami Beach plan:    covers {plan.Covers:P1},"
        + $" p50 {plan.P50} p90 {plan.P90} p99 {plan.P99}");

    // The sea is on screen at all. Without this the readings below could all be zero and the
    // comparison between them would still hold, which is the shape of check this repository has
    // been caught by before.
    failures += Check("the sea reaches the picture at a grazing angle",
        grazing.Covers > 0.04, $"{grazing.Covers:P2} of the frame");
    // The distinctive one: water is as opaque as it is reflective, so the same sea seen across
    // has to be far more of a mirror than the same sea looked straight down into. Measured 63
    // against 48 at the ninetieth percentile.
    failures += Check("and the near water is more of a mirror seen across than straight down",
        grazing.P90 > plan.P90 * 1.15, $"p90 {grazing.P90} grazing against {plan.P90} in plan");
    // And the other half of it: looked straight down into, the basemap's own painting of the
    // water still shows through. The bound is set from measurement rather than taste - the same
    // view with the body colour's alpha at 0.60 instead of 0.12 reads 215 here, and that version
    // is the dark slab laid over a turquoise sea that this must never be.
    failures += Check("and plan view is a tint on the imagery rather than a slab over it",
        plan.P90 < 100, $"p90 {plan.P90} of 765 in plan view");

    // Nowhere dry. A tile inland with no water in it must be left exactly as it was - this is
    // what says the surface is following the water layer rather than covering the ground.
    var inland = GeoJson.ToMercator(-98.5000, 39.0000);     // the middle of Kansas
    engine.Camera.CenterX = inland.X;
    engine.Camera.CenterY = inland.Y;
    engine.Camera.Pitch = 60;
    engine.Water.Enabled = false;
    engine.BuildingTiles.Clear();
    SettleWater();
    var dryOff = WaterShot();
    engine.Water.Enabled = true;
    engine.BuildingTiles.Clear();
    SettleWater();
    var dryOn = WaterChange(dryOff, WaterShot());
    Console.WriteLine($"   dry land: water changes {dryOn.Covers:P3} of the frame");
    failures += Check("and nothing at all where there is no water",
        dryOn.Covers < 0.002, $"{dryOn.Covers:P3} of the frame changed over dry land");

    engine.Water.Enabled = false;
    engine.SetTileSource(MapsuiInterop.OpenStreetMapSource(ua));
    }
    engine.SetTerrainEnabled(terrainWas);
    (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
        engine.Camera.Pitch, engine.Camera.Bearing) = camWas;
    engine.Camera.Projection = ProjectionMode.Perspective;
    Volatile.Write(ref dirty, true);
    SettleFully();
}

// ---- picking a building ----
//
// The question is not whether BuildingAt returns something - the unit tests settle the geometry
// against prisms made by hand. It is whether the prisms stand where the renderer actually drew
// the walls, over real tiles, with real elevation, at a tilt.
//
// So the oracle is the depth buffer. Every pixel the rasteriser wrote carries the height of
// whatever it drew; unprojecting it gives that height in render units, which is the same quantity
// MapBuildingHit.HeightUnits reports. A pick that disagrees with the depth at its own pixel is
// picking a building that is not there.
//
// Counting "did it return something" would not do: over Manhattan nearly every pixel has a
// building behind it somewhere, so a picker that ignored the ray entirely and answered with the
// nearest footprint would score almost as well.
{
    var camWas = (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
                  engine.Camera.Pitch, engine.Camera.Bearing);
    var terrainWas = engine.TerrainOptions.Enabled;
    var treesWas = engine.Trees.Enabled;
    var roadsWas = engine.Roads.Enabled;

    engine.SetTileSource(MapsuiInterop.OpenStreetMapSource(ua));
    var pickSource = BuildingSources.OpenFreeMapAsync(ua).GetAwaiter().GetResult();
    if (pickSource is null)
    {
        Console.WriteLine("   skipped: no building source (OpenFreeMap did not resolve)");
        failures += Check("a building source for the pick checks", false, "OpenFreeMap did not resolve");
        goto donePicking;
    }
    engine.SetBuildingSource(pickSource.WithDiskCache());
    engine.SetTerrainEnabled(true);
    engine.TerrainOptions.Exaggeration = 1.0;
    // Trees and roads off: both draw above the ground too, and this has to be able to say that a
    // pixel standing well clear of the terrain is a building and nothing else.
    engine.Trees.Enabled = false;
    engine.Roads.Enabled = false;

    engine.Camera.CenterX = manhattan.X;
    engine.Camera.CenterY = manhattan.Y;
    engine.Camera.Resolution = 1.2;
    engine.Camera.Pitch = 60;
    engine.Camera.Bearing = 0;
    engine.Camera.Projection = ProjectionMode.Perspective;
    engine.BuildingTiles.Clear();
    Volatile.Write(ref dirty, true);
    SettleFully();

    float[] PickDepth()
    {
        engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
        gl.Finish();
        var buf = new float[width * height];
        unsafe
        {
            fixed (float* q = buf)
                gl.ReadPixels(0, 0, (uint)width, (uint)height, PixelFormat.DepthComponent,
                              PixelType.Float, q);
        }
        return buf;
    }

    // Render units at a pixel, from the depth the rasteriser wrote. The engine's own view
    // projection is anchored at the camera centre, and only z is wanted, which the anchor does
    // not touch.
    var vp = engine.Camera.GetViewProjection((engine.Camera.CenterX, engine.Camera.CenterY));
    double HeightAtPixel(int px, int py, float depth)
    {
        if (!System.Numerics.Matrix4x4.Invert(vp, out var inv)) return double.NaN;
        var ndc = new System.Numerics.Vector4(
            (float)(2.0 * (px + 0.5) / width - 1.0),
            (float)(2.0 * (py + 0.5) / height - 1.0),
            depth * 2f - 1f, 1f);
        var w = System.Numerics.Vector4.Transform(ndc, inv);
        return w.Z / w.W;
    }

    var withBuildings = PickDepth();
    var pickTiles = engine.BuildingTiles.PickTiles.Count;
    SavePng(gl, width, height, Path.Combine(outDir, "90-pick-manhattan.png"));

    // The terrain's own depth at the same pixels. The source is taken away rather than a flag
    // flipped, because there is no flag: a tile's buildings are its mesh.
    engine.SetBuildingSource(null);
    Volatile.Write(ref dirty, true);
    SettleFully();
    var pickTilesGone = engine.BuildingTiles.PickTiles.Count;
    var groundOnly = PickDepth();

    engine.SetBuildingSource(pickSource.WithDiskCache());
    Volatile.Write(ref dirty, true);
    SettleFully();
    Console.WriteLine($"90-pick-manhattan  pick tiles={pickTiles}, now {engine.BuildingTiles.PickTiles.Count}");

    var unitsPerMetre = MercatorElevation.UnitsPerMetre(engine.Camera.CenterY);

    // How steep the drawn depth is across one pixel. This is the whole of the instrument's own
    // error: at a building's silhouette the ray's point sample and the pixel's rasterised sample
    // sit on opposite sides of a boundary, and the two can differ by the height of the step
    // without either being wrong. Measured over Manhattan, cutting the same 6,706 picks by it:
    // where the step is under 1 m the disagreement is p90 0.38 m and nothing at all exceeds 10 m;
    // where it exceeds 20 m, 23% of picks do. Distance explains almost none of it - the top of
    // the frame reads 2.3% over 10 m against 0.8% at the bottom - so the tail is edges, and the
    // check measures the two populations separately rather than reporting one quantile over both.
    double DepthStep(float[] depth, int px, int row)
    {
        var here = HeightAtPixel(px, row, depth[row * width + px]);
        double most = 0;
        for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
            {
                int x = px + dx, y = row + dy;
                if (x < 0 || y < 0 || x >= width || y >= height) continue;
                var j = y * width + x;
                if (depth[j] >= 1f) continue;
                most = Math.Max(most, Math.Abs(HeightAtPixel(x, y, depth[j]) - here));
            }
        return most / unitsPerMetre;
    }

    var agree = new List<double>();
    int wall = 0, roof = 0, onBuildingNoPick = 0;
    int edgePicks = 0, edgeBeyondStep = 0;
    int groundPixels = 0, groundSmooth = 0, groundPickedClear = 0;

    // A grid rather than every pixel: each sample costs a ray against every prism the ray's box
    // meets, and a hundred thousand of them would make the suite minutes longer for no more
    // certainty.
    //
    // Seven and not eleven. At eleven this 900 by 600 frame yields 193 ground pixels away from a
    // silhouette, which is under the two hundred the arm below insists on before it will believe
    // its own answer - so the check failed on its sample size while reading 0 of 193. Seven gives
    // 482 of them and about 7,300 interior picks, measured, for about two and a half times the
    // rays.
    for (var py = 40; py < height - 40; py += 7)
        for (var px = 40; px < width - 40; px += 7)
        {
            // The depth buffer's rows run bottom-up; the engine's screen coordinates run top-down.
            var row = height - 1 - py;
            var i = row * width + px;
            if (withBuildings[i] >= 1f) continue;            // sky
            var drawn = HeightAtPixel(px, row, withBuildings[i]);
            var ground = groundOnly[i] >= 1f ? double.NaN : HeightAtPixel(px, row, groundOnly[i]);
            if (double.IsNaN(drawn)) continue;

            var hit = engine.BuildingAt(px, py);
            // "A building is drawn here" means the depth stands well clear of the terrain's own
            // depth at the same pixel - two metres, which no road or kerb reaches.
            var aboveGround = !double.IsNaN(ground) && drawn - ground > 2.0 * unitsPerMetre;

            var step = DepthStep(withBuildings, px, row);

            if (aboveGround)
            {
                if (hit is null) { onBuildingNoPick++; continue; }
                var err = Math.Abs(hit.Value.HeightUnits - drawn) / unitsPerMetre;
                if (hit.Value.OnRoof) roof++; else wall++;
                if (step < 2.0) agree.Add(err);
                else
                {
                    edgePicks++;
                    // Two metres of slack for the step's own measurement, which is itself taken
                    // from neighbouring pixels.
                    if (err > step + 2.0) edgeBeyondStep++;
                }
            }
            else if (!double.IsNaN(ground) && Math.Abs(drawn - ground) < 0.5 * unitsPerMetre)
            {
                groundPixels++;
                if (step >= 2.0) continue;
                groundSmooth++;
                // Not "picked anything": a building a few metres tall is drawn flush enough with
                // the ground that this instrument cannot tell it from the ground, and the foot of
                // a tall wall is the same pixel as the pavement it stands on. The contradiction
                // worth counting is a pick whose own hit point stands clear of what was drawn.
                if (hit is { } h && h.HeightUnits - drawn > 2.0 * unitsPerMetre) groundPickedClear++;
            }
        }

    agree.Sort();
    double Quantile(double q) => agree.Count == 0 ? double.NaN : agree[(int)((agree.Count - 1) * q)];
    Console.WriteLine($"   manhattan: {wall} wall and {roof} roof picks on drawn buildings; " +
                      $"away from a silhouette {agree.Count} of them agree with the depth buffer to " +
                      $"p50 {Quantile(0.5):0.00} m p90 {Quantile(0.9):0.00} m worst {(agree.Count > 0 ? agree[^1] : double.NaN):0.00} m; " +
                      $"at a silhouette {edgePicks} picks, {edgeBeyondStep} beyond the step there; " +
                      $"{onBuildingNoPick} building pixels with no pick; " +
                      $"{groundPickedClear} of {groundSmooth} clear ground pixels picked a building standing clear " +
                      $"(of {groundPixels} ground pixels in all)");

    failures += Check("the pick index holds the resident tiles",
        pickTiles > 0 && engine.BuildingTiles.PickTiles.Count > 0,
        $"{pickTiles} while drawn, {engine.BuildingTiles.PickTiles.Count} now");
    // And lets them go. A stale index would answer for buildings that are no longer drawn, and
    // this is the only thing here that drives the eviction path at all.
    failures += Check("and lets them go when the buildings do",
        pickTilesGone == 0, $"{pickTilesGone} left with the source taken away");
    // Enough wall hits that this is not measuring roofs alone - a roof hit is the easy case, and
    // a footprint test on the ground point gets it right too.
    failures += Check("a tilted city gives both wall and roof picks to measure",
        wall > 50 && roof > 50, $"{wall} wall and {roof} roof picks");
    // The pick stands where the renderer drew that wall. Away from a silhouette the instrument is
    // exact to a fraction of a metre, so this is a strong claim: a prism built from the wrong
    // ground, the wrong Mercator stretch or the wrong tile's latitude is out by tens of metres.
    failures += Check("and each pick stands where the renderer drew that building",
        agree.Count > 1000 && Quantile(0.9) < 1.0 && agree.Count(e => e > 2.0) < agree.Count * 0.01,
        $"{agree.Count} picks, p90 {Quantile(0.9):0.00} m, {agree.Count(e => e > 2.0)} over 2 m");
    // At a silhouette the ray and the pixel are on opposite sides of a boundary, so they may
    // differ by the height of the step - but no more. A pick that had found an unrelated building
    // somewhere else would exceed it, which is what makes this worth asserting rather than
    // excluding the edges and saying nothing about them.
    failures += Check("and at a silhouette it is out by no more than the edge itself",
        edgePicks > 100 && edgeBeyondStep == 0,
        $"{edgeBeyondStep} of {edgePicks} edge picks beyond the step");
    // The converse. A picker that answered with the nearest footprint rather than the ray would
    // claim a building standing over most of the street as well.
    failures += Check("and the street is not a building",
        groundSmooth > 200 && groundPickedClear == 0,
        $"{groundPickedClear} of {groundSmooth} clear ground pixels");

    donePicking:
    engine.Trees.Enabled = treesWas;
    engine.Roads.Enabled = roadsWas;
    engine.SetTerrainEnabled(terrainWas);
    (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
        engine.Camera.Pitch, engine.Camera.Bearing) = camWas;
    Volatile.Write(ref dirty, true);
    SettleFully();
}

// --- the globe ---
// Pixel counts cannot check this. A warp that curved the ground by the wrong amount, or put the
// sphere at the wrong radius, still draws a round planet and still fills a plausible share of
// the frame. What pins it is that the limb's radius is predictable from the camera alone: the
// eye sits dc = distance + radius from the centre, the limb subtends asin(radius / dc), and at
// a known field of view that lands at a known number of pixels. Measure the drawn disc and
// compare. Nothing but a sphere of the right size in the right place passes.
{
    var camWas = (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
                  engine.Camera.Pitch, engine.Camera.Bearing, engine.Camera.Projection);
    var levelWas = engine.TileOptions.MaxLevel;
    var globeTerrainWas = engine.TerrainOptions.Enabled;

    Console.WriteLine();
    Console.WriteLine("--- the globe ---");

    var londonGlobe = ToMercator(-0.1276, 51.5072);
    engine.Camera.CenterX = londonGlobe.X;
    engine.Camera.CenterY = londonGlobe.Y;
    engine.Camera.Pitch = 0;
    engine.Camera.Bearing = 0;
    engine.Camera.Projection = ProjectionMode.Perspective;
    engine.TileOptions.MaxLevel = 4;
    engine.TerrainOptions.Enabled = false;
    var globeRadius = 6378137.0 * MercatorElevation.UnitsPerMetre(engine.Camera.CenterY);
    engine.Camera.Resolution = 2 * globeRadius / (height * 0.8);

    engine.Globe.Enabled = false;
    Volatile.Write(ref dirty, true);
    SettleFully();
    var globeFlatPath = Path.Combine(outDir, "globe-off.png");
    SavePng(gl, width, height, globeFlatPath);

    engine.Globe.Enabled = true;
    Volatile.Write(ref dirty, true);
    SettleFully();
    var globeOnPath = Path.Combine(outDir, "globe-on.png");
    SavePng(gl, width, height, globeOnPath);

    // What the camera says the limb should be, in pixels.
    var dc = engine.Camera.Distance + globeRadius;
    var predicted = height * 0.5 * Math.Tan(Math.Asin(Math.Clamp(globeRadius / dc, -1, 1)))
                    / Math.Tan(engine.Camera.FieldOfView * Math.PI / 360.0);

    // The background colour has to come from a frame that has background in it. Read from the
    // flat frame, where the map fills every pixel, "sky" was whatever tile happened to be in the
    // corner - so the corners matched it trivially and the first check below could never pass.
    static SKColor SpaceColour(string path)
    {
        using var bmp = SKBitmap.Decode(path);
        return bmp is null ? SKColors.Black : bmp.GetPixel(2, 2);
    }

    static (double Radius, double Aspect, double Corners) Disc(string path, SKColor sky)
    {
        using var bmp = SKBitmap.Decode(path);
        if (bmp is null) return (0, 0, 1);
        bool Background(SKColor c) => Math.Abs(c.Red - sky.Red) < 12
                                   && Math.Abs(c.Green - sky.Green) < 12
                                   && Math.Abs(c.Blue - sky.Blue) < 12;
        int minX = bmp.Width, maxX = -1, minY = bmp.Height, maxY = -1;
        for (var y = 0; y < bmp.Height; y++)
            for (var x = 0; x < bmp.Width; x++)
            {
                if (Background(bmp.GetPixel(x, y))) continue;
                if (x < minX) minX = x; if (x > maxX) maxX = x;
                if (y < minY) minY = y; if (y > maxY) maxY = y;
            }
        if (maxX < 0) return (0, 0, 1);
        var w = maxX - minX + 1.0;
        var h = maxY - minY + 1.0;
        // The four corners, which must be empty space: a disc that filled the frame would give
        // the same bounding box as a flat map that filled it, and this is what tells them apart.
        var corner = 0;
        foreach (var (cx, cy) in new[] { (4, 4), (bmp.Width - 5, 4), (4, bmp.Height - 5), (bmp.Width - 5, bmp.Height - 5) })
            if (Background(bmp.GetPixel(cx, cy))) corner++;
        return (w / 2, h / w, corner / 4.0);
    }

    var space = SpaceColour(globeOnPath);
    var (_, _, flatCorners) = Disc(globeFlatPath, space);
    var (onRadius, onAspect, onCorners) = Disc(globeOnPath, space);

    Console.WriteLine($"  predicted limb {predicted:F1}px   drawn {onRadius:F1}px   " +
                      $"aspect {onAspect:F3}   corners empty {onCorners:P0}");

    failures += Check("the flat map fills the frame when the globe is off",
        flatCorners == 0, $"{flatCorners:P0} of the corners are empty space, and none should be");

    failures += Check("the globe leaves the corners of the frame as empty space",
        onCorners == 1.0, $"{onCorners:P0} of the four corners are background");

    failures += Check("the drawn limb is the radius the camera predicts",
        Math.Abs(onRadius - predicted) < predicted * 0.04,
        $"drawn {onRadius:F1}px against a predicted {predicted:F1}px");

    failures += Check("the planet is round rather than an ellipse",
        Math.Abs(onAspect - 1.0) < 0.04, $"height over width {onAspect:F3}");

    // --- another world is the same globe with different ground on it ---
    //
    // Map space is 2 pi R_earth across for every body, so a smaller world is not a smaller
    // sphere: it is the same sphere with more of its own metres wrapped onto it. The radius the
    // shader is handed therefore has to be the BODY's, because the stretch multiplied into it is
    // in the body's units and the two have to cancel. Using the earth's radius with another
    // body's stretch builds a globe too wide for the ground on it - 1.88 times on Mars - and
    // nothing in the unit tests can see that, because the number lives in a frame uniform.
    //
    // The same camera, the same imagery, a body half the size: the disc must not move at all.
    var bodyWas = engine.Body;
    engine.Body = new TileRidge.Geo.MapBody("Half", TileRidge.Geo.MapBody.Earth.RadiusMetres / 2);
    SettleOnDemand(20);
    var halfBodyPath = Path.Combine(outDir, "globe-half-body.png");
    SavePng(gl, width, height, halfBodyPath);
    engine.Body = bodyWas;
    SettleOnDemand(20);

    var (halfRadius, _, _) = Disc(halfBodyPath, space);
    Console.WriteLine($"  a body half the size draws a disc of {halfRadius:F1}px against {onRadius:F1}px");
    failures += Check("a body of another size draws a globe of the same size",
        onRadius > 0 && Math.Abs(halfRadius - onRadius) < onRadius * 0.05,
        $"drawn {halfRadius:F1}px against the earth's {onRadius:F1}px; they must match, or the globe's radius is not following the body");

    // --- the camera levels itself, and keeps the tilt ---
    //
    // A tilted camera over a sphere is not a view of a planet: the globe slides to one side of
    // the frame with its near limb off the bottom edge. So the camera gives the tilt up as the
    // ground rolls up - and keeps it, for the way back in.
    //
    // The claim is that a tilted camera on the globe draws the SAME FRAME as a level one, which
    // is stronger than any measure of where the disc sits, and the control is in the same run:
    // with Globe.LevelTheView off the identical camera must draw something quite different. A
    // check that only looked at the levelled arm would pass just as well if the tilt were being
    // ignored everywhere rather than levelled here.
    {
        static (double X, double Y, double R) DiscCentre(string path, SKColor sky)
        {
            using var bmp = SKBitmap.Decode(path);
            if (bmp is null) return (0, 0, 0);
            bool Background(SKColor c) => Math.Abs(c.Red - sky.Red) < 12
                                       && Math.Abs(c.Green - sky.Green) < 12
                                       && Math.Abs(c.Blue - sky.Blue) < 12;
            int minX = bmp.Width, maxX = -1, minY = bmp.Height, maxY = -1;
            for (var y = 0; y < bmp.Height; y++)
                for (var x = 0; x < bmp.Width; x++)
                {
                    if (Background(bmp.GetPixel(x, y))) continue;
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                }
            if (maxX < 0) return (0, 0, 0);
            return ((minX + maxX) / 2.0, (minY + maxY) / 2.0, (maxX - minX + 1.0) / 2);
        }

        var globeMaxPitchWas = engine.Camera.MaxPitch;
        engine.Camera.MaxPitch = MapCamera.PitchCeiling;
        engine.Camera.Pitch = 60;
        Volatile.Write(ref dirty, true);
        SettleFully();
        var levelled = Path.Combine(outDir, "globe-tilt-levelled.png");
        SavePng(gl, width, height, levelled);
        var keptAfterLevelling = engine.Camera.Pitch;
        var drawnWhenLevelled = engine.Camera.EffectivePitch;

        engine.Globe.LevelTheView = false;
        Volatile.Write(ref dirty, true);
        SettleFully();
        var oblique = Path.Combine(outDir, "globe-tilt-oblique.png");
        SavePng(gl, width, height, oblique);
        var drawnWhenOblique = engine.Camera.EffectivePitch;
        engine.Globe.LevelTheView = true;

        var levelledMoved = ChangedFraction(levelled, globeOnPath);
        var obliqueMoved = ChangedFraction(oblique, globeOnPath);
        var (lx, ly, lr) = DiscCentre(levelled, space);
        var (ox, oy, _) = DiscCentre(oblique, space);
        var levelledOff = Math.Sqrt((lx - width / 2.0) * (lx - width / 2.0) + (ly - height / 2.0) * (ly - height / 2.0));
        var obliqueOff = Math.Sqrt((ox - width / 2.0) * (ox - width / 2.0) + (oy - height / 2.0) * (oy - height / 2.0));

        Console.WriteLine($"  tilt 60: levelled draws {drawnWhenLevelled:F1}deg and moves {levelledMoved:P2} of the frame, "
                          + $"disc {levelledOff:F1}px off centre; oblique draws {drawnWhenOblique:F1}deg, "
                          + $"moves {obliqueMoved:P2}, disc {obliqueOff:F1}px off centre");

        failures += Check("a tilted camera on the globe draws the frame a level one would",
            levelledMoved < 0.01, $"{levelledMoved:P2} of the frame differs from the same view at pitch 0");

        failures += Check("the planet stays in the middle of the frame when the camera is tilted",
            levelledOff < 8, $"the disc sits {levelledOff:F1}px from the centre of the frame");

        failures += Check("and the tilt is still there to come back to",
            Math.Abs(keptAfterLevelling - 60) < 1e-9, $"Camera.Pitch reads {keptAfterLevelling:F1} and should read 60");

        // The control. Without it the two checks above would pass on a renderer that had never
        // heard of pitch at all.
        failures += Check("the same tilt without the levelling moves the planet off centre",
            obliqueOff > 30 && obliqueMoved > 0.10,
            $"the oblique disc is only {obliqueOff:F1}px off centre and moved {obliqueMoved:P2} of the frame");

        // --- turning the view spins the planet on its axis ---
        //
        // Direction measured on screen rather than argued from the sign: a row across the middle
        // of the disc is matched against the same row before the turn, and the shift that fits
        // best says which way the surface travelled. Six degrees is 14 pixels at this framing,
        // measured - far enough to find, and near enough that the same features are still in
        // the row to be found. The band is kept well inside the limb, where the surface moves
        // across the screen rather than round the edge of the disc.
        static int RowShift(string before, string after, int row, int from, int to, int window)
        {
            using var ba = SKBitmap.Decode(before);
            using var bb = SKBitmap.Decode(after);
            if (ba is null || bb is null) return 0;
            var best = 0;
            var bestCost = double.MaxValue;
            for (var shift = -window; shift <= window; shift++)
            {
                double cost = 0;
                var n = 0;
                for (var x = from; x < to; x++)
                {
                    var sx = x + shift;
                    if (sx < 0 || sx >= bb.Width) continue;
                    var a = ba.GetPixel(x, row);
                    var b = bb.GetPixel(sx, row);
                    cost += Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue);
                    n++;
                }
                if (n == 0) continue;
                cost /= n;
                if (cost < bestCost) { bestCost = cost; best = shift; }
            }
            return best;
        }

        engine.Camera.Pitch = 0;
        var spinFromX = engine.Camera.CenterX;
        var spinBearing = engine.Camera.Bearing;
        var spinRes = engine.Camera.Resolution;
        Volatile.Write(ref dirty, true);
        SettleFully();
        var spinBefore = Path.Combine(outDir, "globe-spin-before.png");
        SavePng(gl, width, height, spinBefore);

        engine.Rotate(6);
        Volatile.Write(ref dirty, true);
        SettleFully();
        var spinAfter = Path.Combine(outDir, "globe-spin-after.png");
        SavePng(gl, width, height, spinAfter);

        var (sx2, sy2, sr2) = DiscCentre(spinAfter, space);
        var spunOff = Math.Sqrt((sx2 - width / 2.0) * (sx2 - width / 2.0) + (sy2 - height / 2.0) * (sy2 - height / 2.0));
        // A band either side of the centre, inside the disc, where the surface moves most nearly
        // across the screen rather than round the limb.
        var half = (int)(lr * 0.45);
        var shift = RowShift(spinBefore, spinAfter, height / 2, width / 2 - half, width / 2 + half, 40);
        var spunChanged = ChangedFraction(spinAfter, spinBefore);

        Console.WriteLine($"  spin 6deg: surface moved {shift}px, {spunChanged:P2} of the frame changed, "
                          + $"bearing {engine.Camera.Bearing:F2} was {spinBearing:F2}, disc {spunOff:F1}px off centre, "
                          + $"radius {sr2:F1}px was {lr:F1}px");

        failures += Check("turning the view on the globe moves the surface across the screen",
            shift >= 8 && shift <= 28, $"the best match is a shift of {shift}px, where six degrees is 14 at this framing");

        failures += Check("turning the globe does not roll it about the line of sight",
            Math.Abs(engine.Camera.Bearing - spinBearing) < 1e-9,
            $"the bearing went from {spinBearing:F3} to {engine.Camera.Bearing:F3}");

        failures += Check("turning the globe leaves it the same size and in the same place",
            spunOff < 8 && Math.Abs(sr2 - lr) < 6 && Math.Abs(engine.Camera.Resolution - spinRes) < 1e-6,
            $"disc {spunOff:F1}px off centre, radius {sr2:F1} against {lr:F1}, resolution {engine.Camera.Resolution:F3} against {spinRes:F3}");

        engine.Camera.CenterX = spinFromX;
        engine.Camera.Pitch = 0;
        engine.Camera.MaxPitch = globeMaxPitchWas;
        Volatile.Write(ref dirty, true);
        SettleFully();
    }

    // --- the hole at the pole ---
    //
    // Web Mercator stops at 85.051 degrees, so a sphere built from its tiles is open at both
    // ends. Colour cannot find that hole: there is no back-face culling, so what shows through
    // it is the INSIDE of the far hemisphere, in ordinary map colours. An instrument that
    // looked for background reported exactly the same count with the fix deleted as with it in,
    // because it was reading dark ocean elsewhere on the planet and never saw the pole at all.
    //
    // Depth does see it. Through a closed cap the nearest surface is the cap, a touch nearer
    // than the ground a little way off it; through a hole it is the far side of the globe, most
    // of a diameter further away. Measured: a gap of +0.001773 with the fix removed against
    // -0.000024 with it in, and the sign matters -- the apex of a cap IS nearer than a ring
    // drawn around it.
    unsafe float[] GlobeDepth()
    {
        engine.RenderFrame(0, width, height, 1.0, 1.0 / 60);
        gl.Finish();
        var buf = new float[width * height];
        fixed (float* q = buf)
            gl.ReadPixels(0, 0, (uint)width, (uint)height, PixelFormat.DepthComponent, PixelType.Float, q);
        return buf;
    }

    foreach (var (poleName, poleLat) in new[] { ("north", 70.0), ("south", -70.0) })
    {
        var at = ToMercator(0, poleLat);
        engine.Camera.CenterX = at.X;
        engine.Camera.CenterY = at.Y;
        var r = 6378137.0 * MercatorElevation.UnitsPerMetre(engine.Camera.CenterY);
        engine.Camera.Resolution = 2 * r / (height * 0.8);
        engine.TileOptions.MaxLevel = null;
        Volatile.Write(ref dirty, true);
        SettleFully();

        // Where the pole lands on screen: the warp builds in the view centre's tangent frame,
        // and the pole's own normal there is (0, cos, sin) of that latitude, signed by hemisphere.
        var yr = engine.Camera.CenterY / 6378137.0;
        var sign = poleLat > 0 ? 1.0 : -1.0;
        var nrm = new System.Numerics.Vector3(0f, (float)(1.0 / Math.Cosh(yr) * sign), (float)(Math.Tanh(yr) * sign));
        var world = new System.Numerics.Vector3((float)(r * nrm.X), (float)(r * nrm.Y), (float)(r * (nrm.Z - 1)));
        var clip = System.Numerics.Vector4.Transform(new System.Numerics.Vector4(world, 1f),
                                     engine.Camera.GetViewProjection((engine.Camera.CenterX, engine.Camera.CenterY)));
        var poleX = (int)((clip.X / clip.W * 0.5 + 0.5) * width);
        var poleY = (int)((clip.Y / clip.W * 0.5 + 0.5) * height);

        var depth = GlobeDepth();
        float DepthAt(int x, int y) => (uint)x < width && (uint)y < height ? depth[y * width + x] : 1f;

        float deepest = 0;
        for (var dy = -6; dy <= 6; dy++)
            for (var dx = -6; dx <= 6; dx++)
                deepest = Math.Max(deepest, DepthAt(poleX + dx, poleY + dy));
        var ring = new List<float>();
        for (var a = 0; a < 360; a += 10)
            ring.Add(DepthAt(poleX + (int)(70 * Math.Cos(a * Math.PI / 180)),
                             poleY + (int)(70 * Math.Sin(a * Math.PI / 180))));
        ring.Sort();
        var ringDepth = ring[ring.Count / 2];
        var gap = deepest - ringDepth;

        Console.WriteLine($"  {poleName} pole at ({poleX},{poleY}): depth {deepest:F6}, "
                        + $"ring {ringDepth:F6}, gap {gap:+0.000000;-0.000000}");

        // The pole must be on screen at all, or the check above is reading empty frame.
        failures += Check($"the {poleName} pole is in the frame it is being measured in",
            poleX > 60 && poleX < width - 60 && poleY > 60 && poleY < height - 60 && ringDepth < 0.9999,
            $"pole at ({poleX},{poleY}) with the ground around it at depth {ringDepth:F6}");

        failures += Check($"the {poleName} pole is closed rather than open to the far side",
            gap < 0.0005, $"the surface at the pole is {gap:F6} deeper than the ground 70px away");
    }

    // --- the terminator ---
    //
    // A whole-frame mean cannot check this, and it is worth being clear why, because three
    // earlier versions of this check were means.
    //
    // The view centre's own normal is (0,0,1), so a mean over the disc is dominated by the UP
    // component of the sun and barely sees the other two. The one daylight value the flat map
    // uses -- which is exactly what this feature replaced -- passes a mean test perfectly, and
    // so does a terminator with its east or its north sign reversed. What distinguishes them is
    // WHERE on the disc the light is, so both checks below compare one part of the frame
    // against another in the same frame.
    //
    // Masked by depth, not by colour: at night the dark side of the planet and the space around
    // it are the same near-black, so a background test throws away the very pixels being
    // checked. That fault read 212 against 174 and looked like a terminator barely working.
    {
        var sunWas = engine.Sun.Enabled;
        var scaleWas = engine.Sun.TimeScale;

        unsafe (double Left, double Right, double Top, double Bottom, int Pixels) Quarters(string name)
        {
            Volatile.Write(ref dirty, true);
            SettleFully();

            var z = new float[width * height];
            fixed (float* q = z)
                gl.ReadPixels(0, 0, (uint)width, (uint)height, PixelFormat.DepthComponent,
                              PixelType.Float, q);

            var path = Path.Combine(outDir, name + ".png");
            SavePng(gl, width, height, path);
            using var bmp = SKBitmap.Decode(path);
            if (bmp is null) return (-1, -1, -1, -1, 0);

            // Where the planet is, before anything is banded. The bands are measured against
            // the DISC, not the frame: at this framing the limb lands at about 0.31 of the frame
            // height rather than the 0.4 the arithmetic suggests, and bands taken as a fraction
            // of the frame fell outside the planet entirely and read zero pixels at both ends.
            var discLow = bmp.Height; var discHigh = -1;
            for (var y = 0; y < bmp.Height; y++)
                for (var x = 0; x < bmp.Width; x++)
                    if (z[(height - 1 - y) * width + x] < 0.99999f)
                    {
                        if (y < discLow) discLow = y;
                        if (y > discHigh) discHigh = y;
                        break;
                    }
            var span = Math.Max(discHigh - discLow, 1);
            // The outer tenth at each end. What tells north from south at local midnight is the
            // midnight sun, which lives above the arctic circle -- from the equator that is the
            // outermost few percent of the disc, and a wider band drowns it in the dark middle
            // latitudes beside it.
            var topTo = discLow + span / 10;
            var bottomFrom = discHigh - span / 10;

            double[] sum = new double[4];
            int[] n = new int[4];
            for (var y = 0; y < bmp.Height; y++)
                for (var x = 0; x < bmp.Width; x++)
                {
                    // SavePng flips to a top-left origin; the depth buffer is bottom-left.
                    if (z[(height - 1 - y) * width + x] >= 0.99999f) continue;
                    var c = bmp.GetPixel(x, y);
                    var lum = (c.Red * 299 + c.Green * 587 + c.Blue * 114) / 1000.0;
                    var half = x < bmp.Width / 2 ? 0 : 1;
                    sum[half] += lum; n[half]++;
                    var band = y <= topTo ? 2 : y >= bottomFrom ? 3 : -1;
                    if (band >= 0) { sum[band] += lum; n[band]++; }
                }
            // Printed because a band with nothing in it is how this check last went wrong, and
            // a mean of -1 reads like a number until someone looks.
            Console.WriteLine($"   {name}: {n[0] + n[1]} px of planet in rows {discLow}..{discHigh}, "
                            + $"top band {n[2]} px, bottom band {n[3]} px");
            return (n[0] > 0 ? sum[0] / n[0] : -1, n[1] > 0 ? sum[1] / n[1] : -1,
                    n[2] > 0 ? sum[2] / n[2] : -1, n[3] > 0 ? sum[3] / n[3] : -1,
                    n[0] + n[1]);
        }

        // Where the sun is overhead, from the library's own solar model: the shader has to agree
        // with the model the hillshade already uses, so that is what to compare it against.
        static (double Lon, double Lat) Subsolar(DateTimeOffset utc)
        {
            double bestLon = 0, bestLat = 0, best = -999;
            for (double lat = -89; lat <= 89; lat += 1)
                for (double lon = -180; lon < 180; lon += 1)
                {
                    var a = TileRidge.Sun.SolarPosition.At(utc, lat, lon).AltitudeDegrees;
                    if (a > best) { best = a; bestLat = lat; bestLon = lon; }
                }
            return (bestLon, bestLat);
        }

        void Frame(double lon, double lat)
        {
            var at = ToMercator(lon, Math.Clamp(lat, -84, 84));
            engine.Camera.CenterX = at.X;
            engine.Camera.CenterY = at.Y;
            engine.Camera.Bearing = 0;
            engine.Camera.Pitch = 0;
            engine.Camera.Resolution =
                2 * (6378137.0 * MercatorElevation.UnitsPerMetre(engine.Camera.CenterY))
                / (height * 0.8);
        }

        // 1. East against west, as each half against ITSELF twelve hours later.
        //
        // Comparing the two halves of a single frame is not enough, and it took a second look to
        // see why: at a quarter turn east of the equinox sun the west half of the disc is African
        // desert and the east half is Pacific ocean, so the bright half is the bright half
        // whatever the light is doing. Comparing the same pixels at two times cancels albedo
        // exactly -- same place, same imagery, only the sun has moved. The two halves must move
        // in OPPOSITE directions, which one light level for the whole frame cannot do and a
        // reversed east-west sign gets backwards.
        var equinox = new DateTimeOffset(2026, 3, 20, 12, 0, 0, TimeSpan.Zero);
        engine.Sun.SetTime(equinox);          // before Enabled: a clock told to run before
        engine.Sun.TimeScale = 0;             // anyone says what time it is starts from now
        engine.Sun.Enabled = true;
        var (sunLon, _) = Subsolar(equinox);
        var eastOfSun = sunLon + 90 > 180 ? sunLon - 270 : sunLon + 90;
        Frame(eastOfSun, 0);
        var duskA = Quarters("globe-terminator-ew-a");
        engine.Sun.SetTime(equinox.AddHours(12));
        var duskB = Quarters("globe-terminator-ew-b");

        var westRatio = duskB.Left > 0 ? duskA.Left / duskB.Left : 0;
        var eastRatio = duskB.Right > 0 ? duskA.Right / duskB.Right : 0;
        Console.WriteLine($"  from {eastOfSun:F0} lon on the equator, sun overhead at {sunLon:F0}: "
                        + $"west half {duskA.Left:F1} -> {duskB.Left:F1} (x{westRatio:F2}), "
                        + $"east half {duskA.Right:F1} -> {duskB.Right:F1} (x{eastRatio:F2})");

        failures += Check("the globe is drawing enough of a planet to check the terminator on",
            duskA.Pixels > width * height / 20,
            $"only {duskA.Pixels} pixels of planet, which is an empty frame");

        failures += Check("the half of the globe the sun leaves goes dark",
            westRatio > 2.0,
            $"the west half changed by x{westRatio:F2} over twelve hours; one light level for "
            + "the whole frame moves both halves together and a reversed sign moves this one up");

        failures += Check("and the other half comes into the light at the same time",
            eastRatio < 0.5,
            $"the east half changed by x{eastRatio:F2} over twelve hours, against x{westRatio:F2} "
            + "for the west half; they have to move in opposite directions");

        // 2. North against south, which the east-west pair cannot see. June against December at
        //    one place: the arctic end of the frame is in midnight sun in June and never rises in
        //    December, and the far end of the same frame does the opposite.
        var june = new DateTimeOffset(2026, 6, 21, 12, 0, 0, TimeSpan.Zero);
        engine.Sun.SetTime(june);
        var (junLon, _) = Subsolar(june);
        var midnightLon = junLon > 0 ? junLon - 180 : junLon + 180;
        // From the equator, not from 45 north. The whole midnight meridian is at local
        // midnight, so the only part of it a season can change is where the sun does not set at
        // all -- and from 45 north the frame does not reach the antarctic, so its southern end
        // is simply dark in both. Measured that way the bottom third moved by x1.00: a check
        // that could not fail in one direction. From the equator both polar caps are in frame.
        Frame(midnightLon, 0);
        var summer = Quarters("globe-terminator-june");
        engine.Sun.SetTime(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
        var winter = Quarters("globe-terminator-december");

        var topRatio = winter.Top > 0 ? summer.Top / winter.Top : 0;
        var bottomRatio = winter.Bottom > 0 ? summer.Bottom / winter.Bottom : 0;
        Console.WriteLine($"  midnight meridian {midnightLon:F0} lon, from the equator: "
                        + $"top tenth {summer.Top:F1} -> {winter.Top:F1} (x{topRatio:F2}), "
                        + $"bottom tenth {summer.Bottom:F1} -> {winter.Bottom:F1} (x{bottomRatio:F2})");

        // 1.3, not 1.5. Healthy reads 1.69 and the two broken arms read 1.00 and 0.52, so the
        // gap below is wide and the one above is not; a threshold a sixth under the healthy
        // value would fail on a bad day without anything being wrong.
        failures += Check("the arctic end of the frame is lit in June and dark in December",
            topRatio > 1.3,
            $"the top tenth changed by x{topRatio:F2} between the solstices");

        failures += Check("and the other end of the same frame does the opposite",
            bottomRatio < 0.9,
            $"the bottom tenth changed by x{bottomRatio:F2}, against x{topRatio:F2} for the top; "
            + "a reversed north-south sign swaps these two");

        engine.Sun.Enabled = sunWas;
        engine.Sun.TimeScale = scaleWas;
    }

    engine.Globe.Enabled = false;
    engine.TileOptions.MaxLevel = levelWas;
    engine.TerrainOptions.Enabled = globeTerrainWas;
    (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
        engine.Camera.Pitch, engine.Camera.Bearing, engine.Camera.Projection) = camWas;
    Volatile.Write(ref dirty, true);
    SettleFully();
}

// --- a field of data drawn over the ground ---
//
// The framework the weather is built on, checked without the weather: a grid of numbers this
// file makes up, so the check needs no network and cannot drift with the forecast.
//
// The field is deliberately one-sided - opaque over the west of its ground, nothing at all over
// the east - because the two halves check different things in one frame. The west says the
// numbers reached the screen; the east says a value of nothing really is nothing, which is what
// lets a map be read through a cloud field. A field that painted everything would pass a
// "something changed" check just as well.
{
    var camWas = (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
                  engine.Camera.Pitch, engine.Camera.Bearing, engine.Camera.Projection);
    var dataTerrainWas = engine.TerrainOptions.Enabled;

    Console.WriteLine();
    Console.WriteLine("--- a field of data over the ground ---");

    var centre = ToMercator(-79.0, 44.0);
    engine.Camera.CenterX = centre.X;
    engine.Camera.CenterY = centre.Y;
    engine.Camera.Resolution = 3000;        // a regional view, where a model field belongs
    engine.Camera.Pitch = 0;
    engine.Camera.Bearing = 0;
    engine.Camera.Projection = ProjectionMode.Perspective;
    engine.TerrainOptions.Enabled = false;
    Volatile.Write(ref dirty, true);
    SettleFully();

    var withoutField = Path.Combine(outDir, "data-field-off.png");
    SavePng(gl, width, height, withoutField);

    // A step, and it has to be a step in VALUE, not in the posts. The ramp was first written
    // to fade from opaque at 0 to clear at 1, which is a gradient fourteen degrees wide across
    // a frame twenty-four degrees across - so the "clear" half was a third opaque at its inner
    // edge and the check would have failed on its own fixture. Turning over between 0.49 and
    // 0.51 puts the whole transition inside one pair of posts.
    var ramp = new ColourRamp(
        (0.49, 1f, 0f, 1f, 1f),
        (0.51, 1f, 0f, 1f, 0f));
    // Four posts across, two down. Column 0 and 1 are the painted half, 2 and 3 the clear one.
    var grid = new ValueGrid(-100, 30, 14.0, 20.0, 4, 2,
        new double[] { 0, 0, 1, 1,
                       0, 0, 1, 1 });
    var field = MapDataLayer.FromGrid("check", ramp, grid);
    field.Attribution = "a grid this check invented";
    engine.DataLayers.Add(field);

    // Registered but not shown: nothing may change yet, or the layer would be drawing itself
    // into the frame the comparison treats as "before".
    Volatile.Write(ref dirty, true);
    SettleFully();
    var registered = Path.Combine(outDir, "data-field-registered.png");
    SavePng(gl, width, height, registered);

    engine.DataLayers.Show("check");
    Volatile.Write(ref dirty, true);
    SettleFully();
    var shown = Path.Combine(outDir, "data-field-on.png");
    SavePng(gl, width, height, shown);

    // Columns, not ChangedFractionInRegion: that one applies its bounds to x AND y, so it
    // measures a box in the corner rather than a band down the side. The halves here are left
    // and right, the full height of the frame.
    static double ChangedInColumns(string a, string b, double xLo, double xHi)
    {
        using var ba = SKBitmap.Decode(a);
        using var bb = SKBitmap.Decode(b);
        if (ba is null || bb is null || ba.Width != bb.Width || ba.Height != bb.Height) return 0;
        var x0 = (int)(ba.Width * xLo);
        var x1 = (int)(ba.Width * xHi);
        long changed = 0, n = 0;
        for (var y = 0; y < ba.Height; y++)
            for (var x = x0; x < x1; x++)
            {
                var p = ba.GetPixel(x, y);
                var q = bb.GetPixel(x, y);
                if (Math.Abs(p.Red - q.Red) + Math.Abs(p.Green - q.Green) + Math.Abs(p.Blue - q.Blue) > 18) changed++;
                n++;
            }
        return n == 0 ? 0 : (double)changed / n;
    }

    var idleChange = ChangedFraction(registered, withoutField);
    var westChange = ChangedInColumns(shown, withoutField, 0.02, 0.40);
    var eastChange = ChangedInColumns(shown, withoutField, 0.60, 0.98);

    // What colour the painted half actually went, which says the ramp arrived rather than some
    // other colour: a magenta field has to read magenta.
    static (double R, double G, double B) MeanIn(string path, double lo, double hi)
    {
        using var bmp = SKBitmap.Decode(path);
        if (bmp is null) return (0, 0, 0);
        double r = 0, g = 0, b = 0;
        long n = 0;
        var from = (int)(bmp.Width * lo);
        var to = (int)(bmp.Width * hi);
        for (var y = 0; y < bmp.Height; y++)
            for (var x = from; x < to; x++)
            {
                var c = bmp.GetPixel(x, y);
                r += c.Red; g += c.Green; b += c.Blue; n++;
            }
        return n == 0 ? (0, 0, 0) : (r / n, g / n, b / n);
    }
    var (wr, wg, wb) = MeanIn(shown, 0.02, 0.40);

    Console.WriteLine($"  registered but hidden: {idleChange:P2} of the frame moved");
    Console.WriteLine($"  shown: west {westChange:P2}, east {eastChange:P2}, "
                      + $"west mean rgb {wr:F0},{wg:F0},{wb:F0}");

    failures += Check("a registered field that is not shown draws nothing",
        idleChange < 0.01, $"{idleChange:P2} of the frame changed when nothing was shown");

    failures += Check("the half of the field with numbers in it is drawn",
        westChange > 0.98, $"only {westChange:P2} of the painted half changed");

    failures += Check("and it is drawn in the colour its ramp gives",
        wr > 150 && wb > 150 && wg < wr * 0.6,
        $"the painted half reads {wr:F0},{wg:F0},{wb:F0}, and a magenta field should be high red and blue");

    failures += Check("the half the ramp makes transparent leaves the map alone",
        eastChange < 0.02, $"{eastChange:P2} of the clear half changed, and it should be untouched");

    // And it goes away again, which is what a switch in a panel does.
    engine.DataLayers.Show(null);
    Volatile.Write(ref dirty, true);
    SettleFully();
    var hidden = Path.Combine(outDir, "data-field-hidden.png");
    SavePng(gl, width, height, hidden);
    var afterHiding = ChangedFraction(hidden, withoutField);
    Console.WriteLine($"  hidden again: {afterHiding:P2} of the frame differs from before it existed");
    failures += Check("hiding the field puts the map back",
        afterHiding < 0.01, $"{afterHiding:P2} of the frame is still changed");

    // --- shown before its numbers arrive, and refreshed after they do ---
    //
    // The order an application actually uses: register a field, show it, and the first fetch
    // lands a second later. Then a second fetch replaces the numbers in the same source object,
    // which is the case a raster layer cannot see for itself - its tiles are still there and
    // still valid as far as it knows, so yesterday's weather would stay on screen everywhere
    // the camera did not happen to move.
    field.GridSource!.Grid = null;
    engine.DataLayers.Show("check");
    Volatile.Write(ref dirty, true);
    SettleFully();
    var waiting = Path.Combine(outDir, "data-field-waiting.png");
    SavePng(gl, width, height, waiting);
    var whileWaiting = ChangedFraction(waiting, withoutField);

    field.GridSource.Grid = grid;
    engine.DataLayers.Invalidate();
    Volatile.Write(ref dirty, true);
    SettleFully();
    var arrived = Path.Combine(outDir, "data-field-arrived.png");
    SavePng(gl, width, height, arrived);
    var afterArriving = ChangedInColumns(arrived, withoutField, 0.02, 0.40);

    // And a different set of numbers really does redraw, rather than leaving what was there.
    var flipped = new ValueGrid(-100, 30, 14.0, 20.0, 4, 2,
        new double[] { 1, 1, 0, 0,
                       1, 1, 0, 0 });
    field.GridSource.Grid = flipped;
    engine.DataLayers.Invalidate();
    Volatile.Write(ref dirty, true);
    SettleFully();
    var swapped = Path.Combine(outDir, "data-field-swapped.png");
    SavePng(gl, width, height, swapped);
    var westAfterSwap = ChangedInColumns(swapped, withoutField, 0.02, 0.40);
    var eastAfterSwap = ChangedInColumns(swapped, withoutField, 0.60, 0.98);

    Console.WriteLine($"  shown with no numbers: {whileWaiting:P2} moved; once they arrive: {afterArriving:P2}");
    Console.WriteLine($"  numbers replaced the other way round: west {westAfterSwap:P2}, east {eastAfterSwap:P2}");

    failures += Check("a field shown before its numbers arrive draws nothing and does not break",
        whileWaiting < 0.01, $"{whileWaiting:P2} of the frame changed with no numbers to draw");

    failures += Check("and it appears once the numbers do",
        afterArriving > 0.98, $"only {afterArriving:P2} of the painted half came back");

    failures += Check("replacing the numbers redraws the field rather than leaving the old one",
        eastAfterSwap > 0.98 && westAfterSwap < 0.02,
        $"after swapping the halves, west {westAfterSwap:P2} and east {eastAfterSwap:P2} - "
        + "the painted half should have moved to the other side");

    engine.DataLayers.Show(null);
    engine.DataLayers.Remove("check");
    engine.TerrainOptions.Enabled = dataTerrainWas;
    (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution,
        engine.Camera.Pitch, engine.Camera.Bearing, engine.Camera.Projection) = camWas;
    Volatile.Write(ref dirty, true);
    SettleFully();
}

Console.WriteLine(failures == 0 ? "ALL SHOTS OK" : $"{failures} CHECK(S) FAILED");
return failures == 0 ? 0 : 2;

/// <summary>
/// How steep the image's edges are, in one pass: distinct colours, adjacent pixel pairs that
/// jump hard (over 90 in a channel), and pairs that change moderately (25 to 90).
///
/// This is how antialiasing is detected from the outside. A staircased edge is a hard step; the
/// same edge antialiased is two or three moderate ones. So the hard count falls and the soft
/// count rises together — either alone could be explained by the picture simply changing.
/// </summary>
/// <summary>
/// Pixels on the sky/ground boundary that hold a blend of the two, rather than one or the other.
///
/// The most direct evidence of antialiasing there is. Without it a silhouette pixel is either
/// sky or mountain; with it, the edge samples are averaged and the boundary pixel sits between
/// the two. Confined to pixels that actually touch the sky, so ordinary texture detail elsewhere
/// in the frame cannot contribute.
/// </summary>
static long SilhouetteBlend(string path)
{
    using var bmp = SKBitmap.Decode(path);
    if (bmp is null) return 0;
    var sky = bmp.GetPixel(bmp.Width / 2, 2);   // the top of this view is open sky

    bool IsSky(SKColor c) => c.Red == sky.Red && c.Green == sky.Green && c.Blue == sky.Blue;
    int FromSky(SKColor c) => Math.Max(Math.Abs(c.Red - sky.Red),
        Math.Max(Math.Abs(c.Green - sky.Green), Math.Abs(c.Blue - sky.Blue)));

    long blended = 0;
    for (int y = 1; y < bmp.Height - 1; y++)
        for (int x = 1; x < bmp.Width - 1; x++)
        {
            var p = bmp.GetPixel(x, y);
            if (IsSky(p)) continue;
            // Only pixels on the boundary itself.
            if (!IsSky(bmp.GetPixel(x - 1, y)) && !IsSky(bmp.GetPixel(x + 1, y)) &&
                !IsSky(bmp.GetPixel(x, y - 1)) && !IsSky(bmp.GetPixel(x, y + 1))) continue;
            // Part way between sky and ground: neither the sky itself nor full ground cover.
            var d = FromSky(p);
            if (d >= 4 && d <= 60) blended++;
        }
    return blended;
}

static (int Colours, long Hard, long Soft) EdgeProfile(string path)
{
    using var bmp = SKBitmap.Decode(path);
    if (bmp is null) return (0, 0, 0);
    var seen = new HashSet<int>();
    long hard = 0, soft = 0;
    for (int y = 0; y < bmp.Height - 1; y++)
        for (int x = 0; x < bmp.Width - 1; x++)
        {
            var p = bmp.GetPixel(x, y);
            seen.Add((p.Red << 16) | (p.Green << 8) | p.Blue);
            foreach (var n in new[] { bmp.GetPixel(x + 1, y), bmp.GetPixel(x, y + 1) })
            {
                var d = Math.Max(Math.Abs(p.Red - n.Red), Math.Max(Math.Abs(p.Green - n.Green), Math.Abs(p.Blue - n.Blue)));
                if (d > 90) hard++;
                else if (d >= 25) soft++;
            }
        }
    return (seen.Count, hard, soft);
}

/// <summary>
/// Asks GL itself what anisotropy every live texture is set to, rather than trusting the
/// renderer's own account of it. Walks texture names from outside the renderer on purpose:
/// the question is whether the setting reached the textures, not whether we think it did.
/// </summary>
static (int Checked, int AtLevel) AnisotropyOfLiveTextures(GL gl, float expected)
{
    const TextureParameterName maxAnisotropy = (TextureParameterName)0x84FE;
    int seen = 0, matching = 0;
    for (uint name = 1; name <= 4096; name++)
    {
        if (!gl.IsTexture(name)) continue;
        gl.BindTexture(TextureTarget.Texture2D, name);
        if (gl.GetError() != GLEnum.NoError) continue;
        gl.GetTexParameter(TextureTarget.Texture2D, (GetTextureParameter)maxAnisotropy, out float level);
        if (gl.GetError() != GLEnum.NoError) continue;
        // 1x textures are the renderer's own one-pixel placeholders, not tiles.
        if (level <= 1.01f) continue;
        seen++;
        if (Math.Abs(level - expected) < 0.01f) matching++;
    }
    gl.BindTexture(TextureTarget.Texture2D, 0);
    return (seen, matching);
}

static int Check(string what, bool ok, string detail)
{
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}  ({detail})");
    return ok ? 0 : 1;
}

static unsafe void SavePng(GL gl, int w, int h, string path)
{
    var pixels = new byte[w * h * 4];
    gl.PixelStore(PixelStoreParameter.PackAlignment, 1);
    fixed (byte* p = pixels) gl.ReadPixels(0, 0, (uint)w, (uint)h, PixelFormat.Rgba, PixelType.UnsignedByte, p);

    var flipped = new byte[pixels.Length];
    int stride = w * 4;
    for (int y = 0; y < h; y++) Array.Copy(pixels, (h - 1 - y) * stride, flipped, y * stride, stride);

    var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
    using var bmp = new SKBitmap();
    var handle = System.Runtime.InteropServices.GCHandle.Alloc(flipped, System.Runtime.InteropServices.GCHandleType.Pinned);
    try
    {
        bmp.InstallPixels(info, handle.AddrOfPinnedObject(), stride);
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }
    finally { handle.Free(); }
}

/// <summary>
/// Fraction of the frame showing Esri's "Map data not yet available" tile, which is a flat
/// RGB(204,204,204) grey with darker lettering.
/// </summary>
static double PlaceholderGrey(string path)
{
    using var bmp = SKBitmap.Decode(path);
    if (bmp is null) return 0;
    int hits = 0, total = 0;
    for (int y = 0; y < bmp.Height; y += 3)
        for (int x = 0; x < bmp.Width; x += 3)
        {
            var c = bmp.GetPixel(x, y);
            total++;
            if (Math.Abs(c.Red - 204) <= 6 && Math.Abs(c.Green - 204) <= 6 && Math.Abs(c.Blue - 204) <= 6)
                hits++;
        }
    return total == 0 ? 0 : (double)hits / total;
}

/// <summary>
/// Mean brightness of the north-west and south-east quadrants. With the camera looking straight
/// down at a cone, these are the two faces a directional light has to separate.
/// </summary>
static (double Nw, double Se) Quadrants(string path)
{
    using var bmp = SKBitmap.Decode(path);
    if (bmp is null) return (0, 0);
    double nw = 0, se = 0; int nwN = 0, seN = 0;
    int cx = bmp.Width / 2, cy = bmp.Height / 2;
    // A band around the summit: far enough out to be on the slopes, not the flat surroundings.
    for (int y = 0; y < bmp.Height; y += 2)
        for (int x = 0; x < bmp.Width; x += 2)
        {
            double dx = x - cx, dy = y - cy;
            var r = Math.Sqrt(dx * dx + dy * dy);
            if (r < bmp.Height * 0.08 || r > bmp.Height * 0.32) continue;
            var c = bmp.GetPixel(x, y);
            var luma = 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;
            if (dx < 0 && dy < 0) { nw += luma; nwN++; }        // screen y grows south
            else if (dx > 0 && dy > 0) { se += luma; seN++; }
        }
    return (nwN > 0 ? nw / nwN : 0, seN > 0 ? se / seN : 0);
}

/// <summary>
/// Looks for the artefact relief shading is most likely to introduce: a straight horizontal or
/// vertical line where two elevation tiles meet.
///
/// Measuring the brightness step down a whole column is not enough, because relief shading
/// legitimately produces strong directional gradients — with a north-west light every
/// east-facing slope darkens — and on ground with a dominant grain whole columns then share a
/// sign. A seam is instead a *spike*: one column whose step stands far above the columns either
/// side of it. This scores the largest such spike, in grey levels.
/// </summary>
static double SeamScore(string path)
{
    using var bmp = SKBitmap.Decode(path);
    if (bmp is null) return 0;
    double Luma(int x, int y)
    {
        var c = bmp.GetPixel(x, y);
        return 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;
    }

    int mx = bmp.Width / 10, my = bmp.Height / 10;

    double Spike(Func<int, double> profile, int from, int to, string axis, ref string where)
    {
        const int window = 6;      // columns either side that a real seam does not disturb
        double worst = 0;
        for (int i = from + window; i < to - window; i++)
        {
            double around = 0; int n = 0;
            for (int k = -window; k <= window; k++)
                if (Math.Abs(k) > 1) { around += profile(i + k); n++; }
            var spike = Math.Abs(profile(i) - (n > 0 ? around / n : 0));
            if (spike > worst) { worst = spike; where = $"{axis}={i}"; }
        }
        return worst;
    }

    double Column(int x)
    {
        double sum = 0; int n = 0;
        for (int y = my; y < bmp.Height - my; y += 2) { sum += Luma(x + 1, y) - Luma(x - 1, y); n++; }
        return n > 0 ? sum / n : 0;
    }
    double Row(int y)
    {
        double sum = 0; int n = 0;
        for (int x = mx; x < bmp.Width - mx; x += 2) { sum += Luma(x, y + 1) - Luma(x, y - 1); n++; }
        return n > 0 ? sum / n : 0;
    }

    string where = "none";
    var worstCol = Spike(Column, mx, bmp.Width - mx, "column x", ref where);
    var worstRow = Spike(Row, my, bmp.Height - my, "row y", ref where);
    var worst = Math.Max(worstCol, worstRow);
    Console.WriteLine($"   worst straight-edge spike: {worst:F2} at {where}");
    return worst;
}

/// <summary>
/// How much the brightness step at the given columns stands above the columns just either side,
/// as a ratio. Uses the *magnitude* of the step: the mismatch at an elevation tile boundary is a
/// curvature term whose sign flips along the edge, so a signed average cancels it out.
/// </summary>
static double BoundarySeam(string path, IReadOnlyList<int> columns)
{
    using var bmp = SKBitmap.Decode(path);
    if (bmp is null || columns.Count == 0) return 0;
    double Luma(int x, int y)
    {
        var c = bmp.GetPixel(x, y);
        return 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;
    }
    double Step(int x)
    {
        double sum = 0; int n = 0;
        for (int y = bmp.Height / 10; y < bmp.Height - bmp.Height / 10; y++) { sum += Math.Abs(Luma(x + 1, y) - Luma(x - 1, y)); n++; }
        return n > 0 ? sum / n : 0;
    }

    double worst = 0;
    foreach (var x in columns)
    {
        double around = 0; int n = 0;
        for (int k = -8; k <= 8; k++)
            if (Math.Abs(k) >= 3) { around += Step(x + k); n++; }
        var baseline = n > 0 ? around / n : 0;
        if (baseline > 1e-6) worst = Math.Max(worst, Step(x) / baseline);
    }
    return worst;
}

/// <summary>Fraction of the frame at the very top and very bottom of the tone range.</summary>
static (double High, double Low) Clipping(string path)
{
    using var bmp = SKBitmap.Decode(path);
    if (bmp is null) return (0, 0);
    int n = 0, high = 0, low = 0;
    for (int y = 0; y < bmp.Height; y += 2)
        for (int x = 0; x < bmp.Width; x += 2)
        {
            var c = bmp.GetPixel(x, y);
            var l = 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;
            n++;
            if (l >= 250) high++;
            if (l <= 5) low++;
        }
    return n == 0 ? (0, 0) : (high / (double)n, low / (double)n);
}

/// <summary>
/// Clusters of pixels that differ between two shots, with each cluster's centre and width.
///
/// This is how a marker's drawn position is checked against the position the hit test uses. The
/// two were computed by separate code paths that disagreed — the hit test left the Mercator
/// stretch out of a pin's height — and no check that asked the hit test where to click could ever
/// have noticed, because it agreed with itself. Reading the pixels is the only way out of that.
/// </summary>
static List<(double X, double Y, double Width, int Pixels)> ChangedBlobs(string before, string after, int minPixels = 25)
{
    using var a = SKBitmap.Decode(before);
    using var b = SKBitmap.Decode(after);
    if (a is null || b is null || a.Width != b.Width || a.Height != b.Height) return [];

    int w = a.Width, h = a.Height;
    var mask = new bool[w * h];
    for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            var pa = a.GetPixel(x, y);
            var pb = b.GetPixel(x, y);
            var d = Math.Abs(pa.Red - pb.Red) + Math.Abs(pa.Green - pb.Green) + Math.Abs(pa.Blue - pb.Blue);
            mask[y * w + x] = d > 24;
        }

    var blobs = new List<(double, double, double, int)>();
    var seen = new bool[w * h];
    var stack = new Stack<int>();
    for (int start = 0; start < mask.Length; start++)
    {
        if (!mask[start] || seen[start]) continue;
        stack.Clear(); stack.Push(start); seen[start] = true;
        long sx = 0, sy = 0; int n = 0, minX = w, maxX = 0;

        while (stack.Count > 0)
        {
            var i = stack.Pop();
            int x = i % w, y = i / w;
            sx += x; sy += y; n++;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            foreach (var (nx, ny) in new[] { (x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1) })
            {
                if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                var j = ny * w + nx;
                if (mask[j] && !seen[j]) { seen[j] = true; stack.Push(j); }
            }
        }
        if (n >= minPixels) blobs.Add(((double)sx / n, (double)sy / n, maxX - minX + 1, n));
    }
    return blobs;
}

static double Coverage(string path)
{
    using var bmp = SKBitmap.Decode(path);
    if (bmp is null) return 0;
    int hits = 0, total = 0;
    for (int y = 0; y < bmp.Height; y += 3)
        for (int x = 0; x < bmp.Width; x += 3)
        {
            var c = bmp.GetPixel(x, y);
            total++;
            if (Math.Abs(c.Red - 23) + Math.Abs(c.Green - 28) + Math.Abs(c.Blue - 36) > 24) hits++;
        }
    return total == 0 ? 0 : (double)hits / total;
}

/// The direction the pixels added by `a` over `b` are longest in, in degrees anticlockwise from
/// screen right. For a single vehicle this is which way it is pointing.
static double LongAxisDegrees(string a, string b)
{
    using var ba = SKBitmap.Decode(a);
    using var bb = SKBitmap.Decode(b);
    if (ba is null || bb is null || ba.Width != bb.Width || ba.Height != bb.Height) return double.NaN;

    double sx = 0, sy = 0; long n = 0;
    var xs = new List<double>(); var ys = new List<double>();
    for (int y = 0; y < ba.Height; y++)
        for (int x = 0; x < ba.Width; x++)
        {
            var p = ba.GetPixel(x, y); var q = bb.GetPixel(x, y);
            if (Math.Abs(p.Red - q.Red) + Math.Abs(p.Green - q.Green) + Math.Abs(p.Blue - q.Blue) <= 18) continue;
            xs.Add(x); ys.Add(y); sx += x; sy += y; n++;
        }
    if (n < 20) return double.NaN;

    double mx = sx / n, my = sy / n, cxx = 0, cyy = 0, cxy = 0;
    for (int i = 0; i < xs.Count; i++)
    {
        var ex = xs[i] - mx; var ey = ys[i] - my;
        cxx += ex * ex; cyy += ey * ey; cxy += ex * ey;
    }
    // The principal axis of the covariance. Screen y grows downward, so it is negated to give an
    // ordinary anticlockwise angle with north up.
    var angle = 0.5 * Math.Atan2(2 * cxy, cxx - cyy);
    var deg = -angle * 180.0 / Math.PI;
    while (deg <= -90) deg += 180;
    while (deg > 90) deg -= 180;
    return deg;
}

/// The fraction of pixels that changed at all. For small objects this is far steadier than a
/// mean difference: a few hundred cars move a lot of pixels a little, which averages away to
/// almost nothing across a frame but is unmistakable when counted.
/// <summary>
/// Pixels that are warmer in <paramref name="b"/> than in <paramref name="a"/>: a lit window,
/// rather than anything that merely got brighter.
/// </summary>
/// <summary>
/// Pixels whose green beats both their red and their blue by a clear margin: foliage, in a frame
/// of imagery that is already half green. The margin is what separates a canopy from grass.
/// </summary>
static long GreenPixels(string path)
{
    using var b = SKBitmap.Decode(path);
    if (b is null) return 0;
    long green = 0;
    for (int y = 0; y < b.Height; y++)
        for (int x = 0; x < b.Width; x++)
        {
            var p = b.GetPixel(x, y);
            if (p.Green > p.Red + 18 && p.Green > p.Blue + 18) green++;
        }
    return green;
}

/// <summary>
/// Pixels whose red beats both their green and their blue by a clear margin. Nothing in a
/// forest is red, which is what makes it a usable marker for geometry put there on purpose.
/// </summary>
/// <summary>
/// Where the red a frame gained is, as a fraction of width and height, with 0.5,0.5 the centre
/// and y growing downwards.
///
/// Differenced against a reference frame on purpose. Map imagery has plenty of red of its own --
/// OpenStreetMap drew 12,496 red pixels of roofs and trunk roads in this very view -- so the red
/// of a whole frame says nothing about a red mark newly drawn on it, and a mark that covers more
/// red basemap than it adds reads as red going down. Only pixels that changed and are now red
/// count, which is the mark and nothing else.
/// </summary>
static (double X, double Y, long Count) RedGainedCentre(string path, string reference)
{
    using var b = SKBitmap.Decode(path);
    using var r = SKBitmap.Decode(reference);
    if (b is null || r is null || b.Width != r.Width || b.Height != r.Height) return (0.5, 0.5, 0);
    long count = 0; double sx = 0, sy = 0;
    for (int y = 0; y < b.Height; y++)
        for (int x = 0; x < b.Width; x++)
        {
            var p = b.GetPixel(x, y);
            if (p.Red <= p.Green + 60 || p.Red <= p.Blue + 60) continue;
            var q = r.GetPixel(x, y);
            if (Math.Abs(p.Red - q.Red) + Math.Abs(p.Green - q.Green) + Math.Abs(p.Blue - q.Blue) < 24) continue;
            count++; sx += x; sy += y;
        }
    if (count == 0) return (0.5, 0.5, 0);
    return (sx / count / b.Width, sy / count / b.Height, count);
}

static long RedPixels(string path)
{
    using var b = SKBitmap.Decode(path);
    if (b is null) return 0;
    long red = 0;
    for (int y = 0; y < b.Height; y++)
        for (int x = 0; x < b.Width; x++)
        {
            var p = b.GetPixel(x, y);
            if (p.Red > p.Green + 40 && p.Red > p.Blue + 40) red++;
        }
    return red;
}

/// <summary>
/// Pixels whose blue beats both their red and their green by a clear margin. Nothing in a
/// forest is blue either, so a second part of a model can be marked and counted apart from the
/// first — which is the only way to tell "every part was drawn" from "the first one was".
/// </summary>
static long BluePixels(string path)
{
    using var b = SKBitmap.Decode(path);
    if (b is null) return 0;
    long blue = 0;
    for (int y = 0; y < b.Height; y++)
        for (int x = 0; x < b.Width; x++)
        {
            var p = b.GetPixel(x, y);
            if (p.Blue > p.Red + 40 && p.Blue > p.Green + 40) blue++;
        }
    return blue;
}

/// <summary>
/// Pixels whose blue beats their red by a clear margin: glass, in a frame of stone and tarmac.
/// </summary>
static long CoolPixels(string path)
{
    using var b = SKBitmap.Decode(path);
    if (b is null) return 0;
    long cool = 0;
    for (int y = 0; y < b.Height; y++)
        for (int x = 0; x < b.Width; x++)
        {
            var p = b.GetPixel(x, y);
            // Bright enough to be a lit wall rather than a shadow, and clearly blue of grey.
            if (p.Blue > p.Red + 14 && p.Blue > 70) cool++;
        }
    return cool;
}

/// <summary>
/// Mean absolute difference between one row of a rectangle and the next, in grey levels. A wall
/// of windows alternates dark glass with light slab every few rows and scores high; a shaft of
/// concrete scores near nothing.
/// </summary>
static double RowRoughness(string path, int x0, int y0, int w, int h, out long samples)
{
    samples = 0;
    using var b = SKBitmap.Decode(path);
    if (b is null) return 0;
    x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
    int x1 = Math.Min(b.Width, x0 + w), y1 = Math.Min(b.Height, y0 + h);
    long total = 0, n = 0;
    for (int y = y0; y + 1 < y1; y++)
        for (int x = x0; x < x1; x++)
        {
            var p = b.GetPixel(x, y);
            var q = b.GetPixel(x, y + 1);
            int a = (p.Red + p.Green + p.Blue) / 3, c = (q.Red + q.Green + q.Blue) / 3;
            total += Math.Abs(a - c); n++;
        }
    samples = n;
    return n == 0 ? 0 : (double)total / n;
}

static long WarmerPixels(string a, string b)
{
    using var ba = SKBitmap.Decode(a);
    using var bb = SKBitmap.Decode(b);
    if (ba is null || bb is null || ba.Width != bb.Width || ba.Height != bb.Height) return 0;
    long warm = 0;
    for (int y = 0; y < ba.Height; y++)
        for (int x = 0; x < ba.Width; x++)
        {
            var p = ba.GetPixel(x, y); var q = bb.GetPixel(x, y);
            if (q.Red > p.Red + 25 && q.Red > q.Blue + 10) warm++;
        }
    return warm;
}

/// <summary>
/// How much brighter one frame is than another inside a half of it, as a mean per-pixel sum over
/// the three channels. Positive means the first frame is brighter there.
///
/// Halves rather than a whole frame, because that is the question a light has to answer: a lamp
/// aimed east must brighten the east half and leave the west one alone, and a frame that got
/// brighter everywhere is a light that is not aimed at all.
/// </summary>
static double BrightenedInHalf(string lit, string unlit, bool eastHalf)
{
    using var a = SKBitmap.Decode(lit);
    using var b = SKBitmap.Decode(unlit);
    if (a is null || b is null || a.Width != b.Width || a.Height != b.Height) return 0;
    int x0 = eastHalf ? a.Width / 2 : 0, x1 = eastHalf ? a.Width : a.Width / 2;
    double sum = 0; long n = 0;
    for (int y = 0; y < a.Height; y++)
        for (int x = x0; x < x1; x++)
        {
            var p = a.GetPixel(x, y); var q = b.GetPixel(x, y);
            sum += (p.Red - q.Red) + (p.Green - q.Green) + (p.Blue - q.Blue);
            n++;
        }
    return n == 0 ? 0 : sum / n;
}

/// <summary>
/// Of the pixels the lamp brightened, what fraction lie where the wedge was drawn.
///
/// Two masks against two baselines, because the lamp is measured at dusk and the wedge in
/// daylight: a pixel counts as lit if it got brighter than the dark frame, and as inside the
/// wedge if it differs from the daylight frame. The answer is the one thing the camera light
/// is for -- that the pool of light is where the outline says the camera can see.
/// </summary>
static (double Inside, long Lit, long Wedge) LampAgreesWithWedge(
    string lampFrame, string darkBase, string wedgeFrame, string wedgeBase)
{
    using var lamp = SKBitmap.Decode(lampFrame);
    using var dark = SKBitmap.Decode(darkBase);
    using var wedge = SKBitmap.Decode(wedgeFrame);
    using var plain = SKBitmap.Decode(wedgeBase);
    if (lamp is null || dark is null || wedge is null || plain is null) return (0, 0, 0);

    long lit = 0, inWedge = 0, both = 0;
    for (int y = 0; y < lamp.Height; y++)
        for (int x = 0; x < lamp.Width; x++)
        {
            var a = lamp.GetPixel(x, y); var b = dark.GetPixel(x, y);
            var isLit = (a.Red - b.Red) + (a.Green - b.Green) + (a.Blue - b.Blue) > 24;
            var c = wedge.GetPixel(x, y); var d = plain.GetPixel(x, y);
            var isWedge = Math.Abs(c.Red - d.Red) + Math.Abs(c.Green - d.Green)
                        + Math.Abs(c.Blue - d.Blue) > 12;
            if (isLit) lit++;
            if (isWedge) inWedge++;
            if (isLit && isWedge) both++;
        }
    return (lit == 0 ? 0 : (double)both / lit, lit, inWedge);
}

/// <summary>
/// How far from the centre of the frame, in pixels, the furthest brightened pixel is.
///
/// For a lamp standing on the view centre: how far its light actually reaches, which is the
/// thing a range is a promise about.
/// </summary>
static double FurthestLitFromCentre(string lit, string unlit)
{
    using var a = SKBitmap.Decode(lit);
    using var b = SKBitmap.Decode(unlit);
    if (a is null || b is null || a.Width != b.Width || a.Height != b.Height) return 0;
    double cx = a.Width / 2.0, cy = a.Height / 2.0, far = 0;
    for (int y = 0; y < a.Height; y++)
        for (int x = 0; x < a.Width; x++)
        {
            var p = a.GetPixel(x, y); var q = b.GetPixel(x, y);
            if ((p.Red - q.Red) + (p.Green - q.Green) + (p.Blue - q.Blue) <= 18) continue;
            far = Math.Max(far, Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)));
        }
    return far;
}

/// <summary>
/// How many clearly different colours the changed pixels take, counted in coarse buckets.
///
/// For a row of buildings coloured by what each is for: one bucket means they all came out the
/// same, which is what colouring that reads the wrong field would do.
/// </summary>
static int DistinctShades(string after, string before)
{
    using var a = SKBitmap.Decode(after);
    using var b = SKBitmap.Decode(before);
    if (a is null || b is null || a.Width != b.Width || a.Height != b.Height) return 0;
    var seen = new HashSet<int>();
    var counts = new Dictionary<int, int>();
    for (int y = 0; y < a.Height; y++)
        for (int x = 0; x < a.Width; x++)
        {
            var p = a.GetPixel(x, y); var q = b.GetPixel(x, y);
            if (Math.Abs(p.Red - q.Red) + Math.Abs(p.Green - q.Green) + Math.Abs(p.Blue - q.Blue) <= 18) continue;
            // 32-level buckets: far coarser than shading varies within one wall, fine enough to
            // tell green from blue from yellow.
            var key = (p.Red / 32) << 10 | (p.Green / 32) << 5 | (p.Blue / 32);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
    // Only buckets with a real area, so an antialiased edge is not counted as its own colour.
    foreach (var (key, n) in counts) if (n > 200) seen.Add(key);
    return seen.Count;
}

/// <summary>
/// A glTF binary with two joints and a clip that swings the top one over.
///
/// Built here rather than downloaded so the check needs nothing from the network and the answer
/// is known: the lower half of a tall box hangs from a joint that never moves, the upper half
/// from one that swings a quarter turn and back.
///
/// Marked double-sided on purpose. It carries no normals, so the importer works them out from
/// the winding, and a box wound by hand is easy to get inconsistent: half its faces then point
/// inwards and disappear into back-face culling, which looks exactly like a skin that failed to
/// pose. Drawn from both sides, the winding cannot muddle the thing being checked.
/// </summary>
static byte[] BenderGlb()
{
    // Six faces, each with its own four corners and an outward normal, wound so the normal the
    // winding implies is the normal written down. Built rather than typed: a box wound by hand
    // is easy to get inconsistent, and the first version of this was - half its faces pointed
    // inwards, so half of it vanished into back-face culling and the poses that leaned read as
    // a skin that had failed. With normals supplied and the winding checked here, the only
    // thing left for the check to measure is the posing.
    var corners = new List<System.Numerics.Vector3>();
    var normals = new List<System.Numerics.Vector3>();
    var faces = new List<ushort>();

    void Face(System.Numerics.Vector3 n,
              System.Numerics.Vector3 a, System.Numerics.Vector3 b,
              System.Numerics.Vector3 c, System.Numerics.Vector3 d)
    {
        // Flip the quad if the winding disagrees with the face it is meant to be.
        if (System.Numerics.Vector3.Dot(System.Numerics.Vector3.Cross(b - a, c - a), n) < 0)
            (b, d) = (d, b);
        var at = (ushort)corners.Count;
        foreach (var v in new[] { a, b, c, d }) { corners.Add(v); normals.Add(n); }
        faces.AddRange([at, (ushort)(at + 1), (ushort)(at + 2), at, (ushort)(at + 2), (ushort)(at + 3)]);
    }

    var x = System.Numerics.Vector3.UnitX;
    var y = System.Numerics.Vector3.UnitY;
    var z = System.Numerics.Vector3.UnitZ;
    System.Numerics.Vector3 P(float px, float py, float pz) => new(px, py, pz);
    Face(-z, P(-1,0,-1), P(1,0,-1), P(1,4,-1), P(-1,4,-1));
    Face( z, P(-1,0, 1), P(1,0, 1), P(1,4, 1), P(-1,4, 1));
    Face(-x, P(-1,0,-1), P(-1,0,1), P(-1,4,1), P(-1,4,-1));
    Face( x, P( 1,0,-1), P( 1,0,1), P( 1,4,1), P( 1,4,-1));
    Face(-y, P(-1,0,-1), P(1,0,-1), P(1,0,1), P(-1,0,1));
    Face( y, P(-1,4,-1), P(1,4,-1), P(1,4,1), P(-1,4,1));

    var positions = new float[corners.Count * 3];
    var normalData = new float[corners.Count * 3];
    for (var i = 0; i < corners.Count; i++)
    {
        positions[i * 3] = corners[i].X; positions[i * 3 + 1] = corners[i].Y; positions[i * 3 + 2] = corners[i].Z;
        normalData[i * 3] = normals[i].X; normalData[i * 3 + 1] = normals[i].Y; normalData[i * 3 + 2] = normals[i].Z;
    }

    // Anything at or below the middle hangs from the joint that never moves; anything above it
    // from the joint that swings.
    var joints = new ushort[corners.Count * 4];
    var weights = new float[corners.Count * 4];
    for (var i = 0; i < corners.Count; i++)
    {
        joints[i * 4] = (ushort)(corners[i].Y <= 2.01f ? 0 : 1);
        weights[i * 4] = 1f;
    }

    float[] ibm =
    [
        1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1,
        1,0,0,0, 0,1,0,0, 0,0,1,0, 0,-2,0,1,
    ];
    float[] times = [0f, 0.5f, 1.0f];
    // About the file's Z, which the importer relabels to the map's east-west. The camera looks
    // north, so the top half swings broadside and the silhouette really changes. About the
    // file's X it swings toward and away from the camera instead, and seventy-five degrees of
    // bend showed up as an eighteen per cent change in area - real, but a thin thing to hang a
    // check on.
    var q = System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitZ, MathF.PI / 2.4f);
    float[] rotations = [0,0,0,1,  q.X,q.Y,q.Z,q.W,  0,0,0,1];

    var faceArray = faces.ToArray();
    var blobs = new[]
    {
        AsBytes(positions), AsBytes(normalData), JointBytes(joints), AsBytes(weights),
        JointBytes(faceArray), AsBytes(ibm), AsBytes(times), AsBytes(rotations),
    };
    var offsets = new int[blobs.Length];
    var at2 = 0;
    for (var i = 0; i < blobs.Length; i++) { offsets[i] = at2; at2 = (at2 + blobs[i].Length + 3) & ~3; }
    var binary = new byte[at2];
    for (var i = 0; i < blobs.Length; i++) blobs[i].CopyTo(binary, offsets[i]);

    string V(int i) => $"{{\"buffer\":0,\"byteOffset\":{offsets[i]},\"byteLength\":{blobs[i].Length} }}";
    var json =
        "{\"asset\":{\"version\":\"2.0\"},"
      + $"\"buffers\":[{{\"byteLength\":{binary.Length} }}],"
      + $"\"bufferViews\":[{V(0)},{V(1)},{V(2)},{V(3)},{V(4)},{V(5)},{V(6)},{V(7)}],"
      + "\"accessors\":["
      + $"{{\"bufferView\":0,\"componentType\":5126,\"count\":{corners.Count},\"type\":\"VEC3\",\"min\":[-1,0,-1],\"max\":[1,4,1]}},"
      + $"{{\"bufferView\":1,\"componentType\":5126,\"count\":{corners.Count},\"type\":\"VEC3\"}},"
      + $"{{\"bufferView\":2,\"componentType\":5123,\"count\":{corners.Count},\"type\":\"VEC4\"}},"
      + $"{{\"bufferView\":3,\"componentType\":5126,\"count\":{corners.Count},\"type\":\"VEC4\"}},"
      + $"{{\"bufferView\":4,\"componentType\":5123,\"count\":{faceArray.Length},\"type\":\"SCALAR\"}},"
      + "{\"bufferView\":5,\"componentType\":5126,\"count\":2,\"type\":\"MAT4\"},"
      + "{\"bufferView\":6,\"componentType\":5126,\"count\":3,\"type\":\"SCALAR\",\"min\":[0],\"max\":[1]},"
      + "{\"bufferView\":7,\"componentType\":5126,\"count\":3,\"type\":\"VEC4\"}],"
      + "\"materials\":[{\"pbrMetallicRoughness\":{\"baseColorFactor\":[1,1,1,1]} }],"
      + "\"meshes\":[{\"primitives\":[{\"attributes\":"
      + "{\"POSITION\":0,\"NORMAL\":1,\"JOINTS_0\":2,\"WEIGHTS_0\":3},\"indices\":4,\"material\":0}]}],"
      + "\"nodes\":[{\"mesh\":0,\"skin\":0},{\"children\":[2]},{\"translation\":[0,2,0]}],"
      + "\"scenes\":[{\"nodes\":[0,1]}],\"scene\":0,"
      + "\"skins\":[{\"joints\":[1,2],\"inverseBindMatrices\":5,\"skeleton\":1}],"
      + "\"animations\":[{\"name\":\"Bend\",\"samplers\":[{\"input\":6,\"output\":7,\"interpolation\":\"LINEAR\"}],"
      + "\"channels\":[{\"sampler\":0,\"target\":{\"node\":2,\"path\":\"rotation\"} }]}]}";

    var jsonBytes = Encoding.UTF8.GetBytes(json);
    var jsonPadded = new byte[(jsonBytes.Length + 3) & ~3];
    Array.Fill(jsonPadded, (byte)' ');
    jsonBytes.CopyTo(jsonPadded, 0);

    var size = 12 + 8 + jsonPadded.Length + 8 + binary.Length;
    var glb = new byte[size];
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0), 0x46546C67);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4), 2);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8), (uint)size);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12), (uint)jsonPadded.Length);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16), 0x4E4F534A);
    jsonPadded.CopyTo(glb, 20);
    var tail = 20 + jsonPadded.Length;
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(tail), (uint)binary.Length);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(tail + 4), 0x004E4942);
    binary.CopyTo(glb, tail + 8);
    return glb;

    static byte[] AsBytes(float[] v)
    {
        var b = new byte[v.Length * 4];
        System.Buffer.BlockCopy(v, 0, b, 0, b.Length);
        return b;
    }
    static byte[] JointBytes(ushort[] v)
    {
        var b = new byte[v.Length * 2];
        for (var i = 0; i < v.Length; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(i * 2), v[i]);
        return b;
    }
}

/// <summary>
/// Pixels that look like laid asphalt: a flat grey, neither black nor light, with almost no
/// colour in it. Aerial imagery of a city has very little of this — a road in a photograph
/// carries markings, shadows, vehicles and tar repairs, and none of it is one even grey.
/// </summary>
static long AsphaltPixels(string path)
{
    using var bmp = SKBitmap.Decode(path);
    if (bmp is null) return 0;
    long n = 0;
    for (int y = 0; y < bmp.Height; y++)
        for (int x = 0; x < bmp.Width; x++)
            if (IsAsphalt(bmp.GetPixel(x, y))) n++;
    return n;
}

static bool IsAsphalt(SKColor c)
{
    int lo = Math.Min(c.Red, Math.Min(c.Green, c.Blue));
    int hi = Math.Max(c.Red, Math.Max(c.Green, c.Blue));
    if (hi - lo > 10) return false;                     // grey, with no colour in it
    return hi >= 55 && hi <= 125;                       // dark, but not a shadow
}

/// <summary>
/// Of the pixels that differ between two shots, the share that were asphalt in the first.
///
/// This is what separates "markings were drawn" from "markings were drawn on the roads". Paint
/// that lands on a building, a roof or the sea changes the frame exactly as convincingly.
/// </summary>
static double ChangedOverAsphalt(string before, string after)
{
    using var ba = SKBitmap.Decode(before);
    using var bb = SKBitmap.Decode(after);
    if (ba is null || bb is null || ba.Width != bb.Width || ba.Height != bb.Height) return 0;
    long changed = 0, onRoad = 0;
    for (int y = 0; y < ba.Height; y++)
        for (int x = 0; x < ba.Width; x++)
        {
            var p = ba.GetPixel(x, y); var q = bb.GetPixel(x, y);
            if (Math.Abs(p.Red - q.Red) + Math.Abs(p.Green - q.Green) + Math.Abs(p.Blue - q.Blue) <= 18) continue;
            changed++;
            if (IsAsphalt(p)) onRoad++;
        }
    return changed == 0 ? 0 : (double)onRoad / changed;
}

static double ChangedFraction(string a, string b)
{
    using var ba = SKBitmap.Decode(a);
    using var bb = SKBitmap.Decode(b);
    if (ba is null || bb is null || ba.Width != bb.Width || ba.Height != bb.Height) return 0;
    long changed = 0, n = 0;
    for (int y = 0; y < ba.Height; y++)
        for (int x = 0; x < ba.Width; x++)
        {
            var p = ba.GetPixel(x, y); var q = bb.GetPixel(x, y);
            if (Math.Abs(p.Red - q.Red) + Math.Abs(p.Green - q.Green) + Math.Abs(p.Blue - q.Blue) > 18) changed++;
            n++;
        }
    return n == 0 ? 0 : (double)changed / n;
}

/// <summary>
/// The same, over a band of the frame given as fractions of its width and height. A change that
/// is everywhere says as little as no change at all: what shows a tile landing where its geometry
/// is, rather than somewhere else, is the difference between the middle and the edges.
/// </summary>
static double ChangedFractionInRegion(string a, string b, double lo, double hi)
{
    using var ba = SKBitmap.Decode(a);
    using var bb = SKBitmap.Decode(b);
    if (ba is null || bb is null || ba.Width != bb.Width || ba.Height != bb.Height) return 0;
    int x0 = (int)(ba.Width * lo), x1 = (int)(ba.Width * hi);
    int y0 = (int)(ba.Height * lo), y1 = (int)(ba.Height * hi);
    long changed = 0, n = 0;
    for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++)
        {
            var p = ba.GetPixel(x, y); var q = bb.GetPixel(x, y);
            if (Math.Abs(p.Red - q.Red) + Math.Abs(p.Green - q.Green) + Math.Abs(p.Blue - q.Blue) > 18) changed++;
            n++;
        }
    return n == 0 ? 0 : (double)changed / n;
}

/// Mean absolute per-channel difference, 0-255.
/// <summary>How many pixels differ between two frames by more than a hair.</summary>
static int ChangedPixels(string a, string b, int threshold = 12)
{
    using var ba = SKBitmap.Decode(a);
    using var bb = SKBitmap.Decode(b);
    if (ba is null || bb is null || ba.Width != bb.Width || ba.Height != bb.Height) return 0;
    var n = 0;
    for (var y = 0; y < ba.Height; y++)
        for (var x = 0; x < ba.Width; x++)
        {
            var p = ba.GetPixel(x, y); var q = bb.GetPixel(x, y);
            if (Math.Abs(p.Red - q.Red) > threshold ||
                Math.Abs(p.Green - q.Green) > threshold ||
                Math.Abs(p.Blue - q.Blue) > threshold) n++;
        }
    return n;
}

/// <summary>
/// True if the middle of the frame still shows what it showed before the ring was drawn.
///
/// The ring is centred on the view, so a hole that was cut leaves the centre untouched and a hole
/// that was filled in paints over it.
/// </summary>
static bool HoleIsOpen(string before, string after, int w, int h)
{
    using var ba = SKBitmap.Decode(before);
    using var bb = SKBitmap.Decode(after);
    if (ba is null || bb is null) return false;
    var changed = 0; var looked = 0;
    for (var y = h / 2 - 12; y <= h / 2 + 12; y++)
        for (var x = w / 2 - 12; x <= w / 2 + 12; x++)
        {
            if (x < 0 || y < 0 || x >= ba.Width || y >= ba.Height) continue;
            looked++;
            var p = ba.GetPixel(x, y); var q = bb.GetPixel(x, y);
            if (Math.Abs(p.Red - q.Red) > 12 || Math.Abs(p.Green - q.Green) > 12 ||
                Math.Abs(p.Blue - q.Blue) > 12) changed++;
        }
    return looked > 0 && changed < looked * 0.2;
}

static double Diff(string a, string b)
{
    using var ba = SKBitmap.Decode(a);
    using var bb = SKBitmap.Decode(b);
    if (ba is null || bb is null || ba.Width != bb.Width || ba.Height != bb.Height) return double.MaxValue;
    long sum = 0; long n = 0;
    for (int y = 0; y < ba.Height; y += 2)
        for (int x = 0; x < ba.Width; x += 2)
        {
            var p = ba.GetPixel(x, y); var q = bb.GetPixel(x, y);
            sum += Math.Abs(p.Red - q.Red) + Math.Abs(p.Green - q.Green) + Math.Abs(p.Blue - q.Blue);
            n += 3;
        }
    return n == 0 ? 0 : (double)sum / n;
}

/// <summary>Mean colour of a band of rows, which is how a sky's colour is read back.</summary>
static (double R, double G, double B) MeanColour(string path, int y0, int y1)
{
    using var bmp = SKBitmap.Decode(path);
    if (bmp is null) return (0, 0, 0);
    y0 = Math.Clamp(y0, 0, bmp.Height - 1);
    y1 = Math.Clamp(y1, y0 + 1, bmp.Height);
    double r = 0, g = 0, b = 0; long n = 0;
    for (var y = y0; y < y1; y++)
        for (var x = 0; x < bmp.Width; x++)
        {
            var c = bmp.GetPixel(x, y);
            r += c.Red; g += c.Green; b += c.Blue; n++;
        }
    return n == 0 ? (0, 0, 0) : (r / n, g / n, b / n);
}

/// <summary>
/// The biggest jump in mean luminance between one row and the next, over a band.
///
/// A sky grades smoothly, so a step much larger than the rows around it is a line drawn across
/// the frame -- which is what a discontinuity in the scattering looks like from the outside.
/// </summary>
static double WorstRowStep(string path, int y0, int y1) => RowSteps(path, y0, y1).DefaultIfEmpty(0).Max();

/// <summary>The middling jump over the same band, which is what a real step has to stand out from.</summary>
static double TypicalRowStep(string path, int y0, int y1)
{
    var steps = RowSteps(path, y0, y1).OrderBy(v => v).ToList();
    return steps.Count == 0 ? 0 : steps[steps.Count / 2];
}

static IEnumerable<double> RowSteps(string path, int y0, int y1)
{
    using var bmp = SKBitmap.Decode(path);
    if (bmp is null) yield break;
    y0 = Math.Clamp(y0, 0, bmp.Height - 1);
    y1 = Math.Clamp(y1, y0 + 2, bmp.Height);
    double previous = double.NaN;
    for (var y = y0; y < y1; y++)
    {
        double sum = 0;
        for (var x = 0; x < bmp.Width; x++)
        {
            var c = bmp.GetPixel(x, y);
            sum += 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;
        }
        var mean = sum / bmp.Width;
        if (!double.IsNaN(previous)) yield return Math.Abs(mean - previous);
        previous = mean;
    }
}

/// <summary>
/// <see cref="BrightenedInHalf"/> over a band of rows rather than the whole frame.
///
/// What this is for: asking whether the <em>sky</em> followed the sun. Over the whole frame the
/// terrain's own hillshading answers instead, and it moves with the sun too -- so the question
/// gets a confident yes from a sky that ignores the sun completely.
/// </summary>
static double BrightenedInBand(string lit, string unlit, bool eastHalf, int y0, int y1)
{
    using var a = SKBitmap.Decode(lit);
    using var b = SKBitmap.Decode(unlit);
    if (a is null || b is null || a.Width != b.Width || a.Height != b.Height) return 0;
    y0 = Math.Clamp(y0, 0, a.Height - 1);
    y1 = Math.Clamp(y1, y0 + 1, a.Height);
    var x0 = eastHalf ? a.Width / 2 : 0;
    var x1 = eastHalf ? a.Width : a.Width / 2;
    double sum = 0; long n = 0;
    for (var y = y0; y < y1; y++)
        for (var x = x0; x < x1; x++)
        {
            var p = a.GetPixel(x, y); var q = b.GetPixel(x, y);
            sum += (p.Red - q.Red) + (p.Green - q.Green) + (p.Blue - q.Blue);
            n++;
        }
    return n == 0 ? 0 : sum / n;
}
