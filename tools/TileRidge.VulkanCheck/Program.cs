using TileRidge;
using TileRidge.Camera;
using TileRidge.Data;
using TileRidge.Tiles;
using TileRidge.Interop;
using TileRidge.Terrain;
using TileRidge.Scene;
using TileRidge.Vulkan;
using SkiaSharp;
using TileRidge.Gl;

// Renders the same view with Vulkan and with OpenGL, offscreen, and compares the two frames.
// OpenGL is the oracle: it has been checked against reality for weeks, Vulkan has not.
const int Width = 900, Height = 600;
const string Ua = "TileRidge-VkTest/0.1 (+https://github.com/steven-powell/tileridge)";
var outDir = args.Length > 0 ? args[0] : ".";

static (double X, double Y) ToMercator(double lon, double lat)
{
    const double R = 6378137.0;
    return (R * lon * Math.PI / 180.0, R * Math.Log(Math.Tan(Math.PI / 4 + lat * Math.PI / 360.0)));
}
var rainier = ToMercator(-121.7603, 46.8523);
int vkDrawn = 0, glDrawn = 0;
(double Median, double P99, double Max) vkPan = default, glPan = default;
double vkSettled = 0, glSettled = 0;
double meanDifference = 0, overEightPercent = 0, shadowedPercent = -1, overheadShadowPercent = -1;
bool shadowsMovedWithLight = false;
bool duskStaysInRange = true;
bool nightIsFlat = true;
bool shadowsLiveInDuskSweep = false;
bool facadesChangeTheWall = false;
bool facadesFadeWithDistance = false;
bool facadesLightUpAtNight = false;
bool roofsAreInView = false;
bool reflectionsBrightenGlass = false, reflectionsFollowTheSun = false;
bool reflectionsOffChangesNothing = false;
bool reflectionsVaryWithAngle = false;
bool roofsStayDark = false;
long warmerPixelsReported = 0;
bool exaggerationSurvives = false;
bool buildingsCastShadows = false;
bool buildingsReceiveShadows = false;
int presetRefusals = 0;
int capabilityLies = 0;
double styleFraction = -1;
double roofFraction = -1, roofShadowFraction = -1;
bool roofShadowsClean = true;
bool roofSameCity = false;
int styleColours = 0;
bool styleReverts = false;
long skippedTiles = 0;
bool stillViewCovered = false, stillViewIdled = false;
double inlineFramePan = 0, queueFramePan = 0, inlinePerTexture = 0, queuePerTexture = 0;
bool qualityTraces = false, balancedTraces = true, presetDrawsFacades = false;
bool sunlitWallsStayLit = false;
double receivedFraction = 0, noonSelfShadow = 0;
bool buildingShadowsFollowTheSun = false;
bool shadowsArriveOnDemand = false;
byte[]? nightScene = null;
byte[]? nightSceneGl = null;
int shadowPanErrors = -1;
var manhattan = ToMercator(-73.9855, 40.7580);
var scene = args.Contains("--scene");   // buildings, traffic and markers rather than bare terrain
// Three more views that Vulkan had drawn but that had never been compared with OpenGL pixel for
// pixel: counters and an absence of validation messages are not the same as the right picture.
var overlay = args.Contains("--overlay");   // roads and labels over the basemap
var flat = args.Contains("--2d");           // orthographic, where the projection matrix differs
var markers = args.Contains("--markers");   // pins, which have their own shader path
// Shapes the caller drew, solid and see-through. The translucent one goes through a pipeline of
// its own on Vulkan - depth read but not written - which nothing else here exercises.
var shapes = args.Contains("--shapes");
// The baked district's cars and people. They are the one DrawScene path that re-uploads its
// instance buffer every frame, and the only one never compared backend to backend.
var movers = args.Contains("--movers");
// Mapsui's own vector layers, which arrive through a third sampler the other modes never bind.
var vectors = args.Contains("--vectors");
// Lamps standing on the map. The one thing both passes read out of the same place -- the tile
// pass gets them from three uniform arrays on OpenGL and from set 0 binding 2 on Vulkan -- so
// the two spellings of the same arithmetic are only held together by comparing them here.
var lights = args.Contains("--lights");
// The atmosphere. Its own pipeline on Vulkan, with no descriptor set and no vertex buffer, and
// the first draw of the frame rather than the last -- so a viewport or scissor not yet set, or a
// triangle wound the other way, would show here and nowhere else. It also puts the scattering
// into the glass on the buildings, where the Vulkan copy of the function is a separate file.
var sky = args.Contains("--sky");
// Roads drawn as geometry on the ground. Set on the engine both backends render from, so there
// is no way to turn it on for one side and compare against a frame that never had it — which is
// the mistake that reads as a 55% pixel difference and means nothing.
var roads = args.Contains("--roads");
// Water as a surface, which is the one thing drawn on the ground that is translucent and that
// reflects - so it exercises the reflection path with no facade pass behind it, which is what
// the sixth facade variant exists for. Same rule as the roads: set on the engine both backends
// render from, never on one side.
//
// KNOWN TO FAIL, and left in because the numbers are worth having. The two backends agree over
// the land and disagree over the water: 23.14% of the frame differs by more than 8, against
// 0.70% for the identical camera with the surface switched off, which is the control that says
// it is the water and not the view. Ruled out by bisection, each with both backends changed
// together and the SPIR-V recompiled:
//
//   the ripple        - switched off entirely: 23.14%, unchanged to three decimals
//   the sky function  - replaced by a constant for water: 22.51%
//   vVariant          - the two vertex shaders compute it identically
//   vWorld and vFade  - likewise, and water fades per pixel on both
//
// Forcing water to flat opaque red in both leaves 3.13%, so about a seventh of it is which
// pixels the sheets cover and the rest is how they are shaded. The most likely remaining cause
// is draw order: water is translucent and does not write depth, VulkanCheck runs two engines
// with their own tile dictionaries, and tiles arrive in whatever order they arrive - so the
// sheets are painted in different orders and overlapping ones blend differently. That is a
// property of translucent geometry rather than of this shader, but it is a guess, and it is
// written down as a guess.
var water = args.Contains("--water");
// The globe: the one vertex warp either backend applies to the tile mesh, and the only check
// that two separately written copies of it - TileShaders.Vertex and Shaders/tile.vert - agree.
// Set inside Configure, which both engines pass through, because setting it in the Vulkan
// section alone compares a round planet with a flat one and reads as a enormous difference
// that is nothing but the feature being absent from the control.
var globe = args.Contains("--globe");
// A field of data over the ground: the fifth texture the tile shader samples, and the fifth
// binding in a push descriptor set that has to be written in full on every draw. Invented here
// rather than fetched, so the comparison cannot drift with the weather. Set inside Configure,
// for the reason above.
var dataField = args.Contains("--data");
// How many textures a frame may upload. The default of eight is there so an arrival burst
// cannot stall a frame; raising it says how much of a travelling frame that cap is costing,
// which is the question a dedicated transfer queue would be answering.
var uploadsArg = Array.IndexOf(args, "--uploads");
var uploadsPerFrame = uploadsArg >= 0 && uploadsArg + 1 < args.Length
    && int.TryParse(args[uploadsArg + 1], out var u) ? u : 0;
var amsterdam = ToMercator(4.8965, 52.36825);   // the centre of the baked district
double moverPixelsPercent = -1;
int moverCars = 0, moverWalkers = 0;

// Facades are on for the comparison whenever the scene is drawn at all. They used to be forced
// off because only Vulkan had them; now that the shader is shared, comparing with them off
// leaves the facade arithmetic — the largest piece of per-pixel work in the scene pass — out of
// the one check that holds the two backends together.
//
// It has to be set here, where both engines pass, and not in the Vulkan section: setting it
// there drew the Vulkan frame with windows and the OpenGL frame without.
var comparisonFacades = scene ? 1f : 0f;

void Configure(TileRidgeEngine engine)
{
    engine.Gpu.BuildingFacades = comparisonFacades;
    engine.Gpu.Reflections = comparisonFacades;
    engine.SetTileSource(MapsuiInterop.OpenStreetMapSource(Ua).WithDiskCache());
    engine.SetTerrainSource(TerrainSource.AwsTerrarium(Ua).WithDiskCache());
    engine.SetTerrainEnabled(true);
    engine.TerrainOptions.Exaggeration = 1.6;
    engine.TerrainOptions.HillshadeStrength = 0.6;
    engine.Camera.MaxPitch = 70;
    if (scene)
    {
        // Buildings and pins, which is the only way DrawScene gets exercised at all.
        var source = BuildingSources.OpenFreeMapAsync(Ua).GetAwaiter().GetResult();
        if (source is not null) engine.SetBuildingSource(source.WithDiskCache());
        engine.Camera.CenterX = manhattan.X;
        engine.Camera.CenterY = manhattan.Y;
        // Close enough that a window is several pixels across. At 2 m/px the towers were small
        // enough that turning facades on moved only 2.6% of the frame, which is too weak a
        // signal to tell "drawn" from "barely drawn".
        engine.Camera.Resolution = 0.5;
        engine.Camera.Pitch = 62;
        engine.Camera.Bearing = 25;
        for (int i = 0; i < 12; i++)
        {
            var a = i * Math.PI * 2 / 12;
            engine.Markers.Add(new MapMarker(
                manhattan.X + Math.Cos(a) * 400, manhattan.Y + Math.Sin(a) * 400,
                $"pin{i}", (1f, 0.2f + i * 0.06f, 0.2f)));
        }
    }
    if (dataField)
    {
        // A step across the middle of the frame, so one half is painted and one is not: a field
        // that covered everything would agree between the backends just as well if neither were
        // drawing it. 0.49/0.51 rather than 0/1, so the turn is inside one pair of posts.
        var ramp = new ColourRamp((0.49, 0.2f, 0.9f, 1f, 0.85f), (0.51, 0.2f, 0.9f, 1f, 0f));
        var grid = new ValueGrid(-100, 30, 14.0, 20.0, 4, 2,
            new double[] { 0, 0, 1, 1,
                           0, 0, 1, 1 });
        var layer = MapDataLayer.FromGrid("check", ramp, grid);
        layer.Attribution = "a grid this check invented";
        engine.DataLayers.Add(layer);
        engine.DataLayers.Show("check");

        var here = ToMercator(-79.0, 44.0);
        engine.Camera.CenterX = here.X;
        engine.Camera.CenterY = here.Y;
        engine.Camera.Resolution = 3000;
        engine.Camera.Pitch = 0;
        engine.Camera.Projection = ProjectionMode.Perspective;
        // Terrain is left alone. Switching it off here is the trap CLAUDE.md records against
        // the globe arm and it caught this one too: the ray-traced shadow checks further down
        // need a mountain and read whatever Configure last left set, so four of them failed
        // with nothing wrong in either backend. A field draped over terrain is the better
        // comparison anyway.
    }
    if (globe)
    {
        // Far enough out that the blend is a full 1, over London, where land and sea and the
        // limb are all in frame. Terrain is deliberately left alone here: switching it off made
        // the globe comparison cheaper and silently failed the three ray-traced shadow checks
        // further down, which need a mountain and read whatever Configure last left set.
        engine.Globe.Enabled = true;
        engine.TileOptions.MaxLevel = 4;
        var london = ToMercator(-0.1276, 51.5072);
        engine.Camera.CenterX = london.X;
        engine.Camera.CenterY = london.Y;
        engine.Camera.Pitch = 0;
        engine.Camera.Projection = ProjectionMode.Perspective;
        // Height, the constant, and not engine.Camera.Height: Configure runs before the first
        // frame has sized the camera, so the camera's own height is still zero here. Dividing by
        // it gave an infinite resolution, nothing was selected, and both backends drew an empty
        // frame - which agrees with itself perfectly and printed VULKAN MATCHES OPENGL.
        engine.Camera.Resolution = 2 * 6378137.0
            * MercatorElevation.UnitsPerMetre(engine.Camera.CenterY) / (Height * 0.8);

        // The sun, frozen. Both backends have their own engine and their own clock, so a clock
        // that is running puts them at two different instants and the terminator falls in two
        // different places -- which would read as a backend disagreeing about the shader when
        // all that differed was the time. SetTime before Enabled: a clock told to run before
        // anyone has said what time it is starts from now instead.
        engine.Sun.SetTime(new DateTimeOffset(2026, 3, 20, 9, 0, 0, TimeSpan.Zero));
        engine.Sun.TimeScale = 0;
        engine.Sun.Enabled = true;

        // And the city lights, which are a fourth sampler and a fourth descriptor binding: the
        // part of this feature most likely to differ between the two backends, and invisible
        // unless something is actually bound to it. --globe-dark leaves the source off instead,
        // which is the case where an unbound descriptor would show up under validation.
        if (!args.Contains("--globe-dark"))
        {
            engine.SetNightLightsSource(Basemaps.NasaBlackMarble(Ua));
            engine.NightLightsOpacity = 1f;
        }
    }

    if (water)
    {
        // Water comes off the same vector tiles, so it needs the same source.
        if (!engine.BuildingTiles.HasSource)
        {
            var source = BuildingSources.OpenFreeMapAsync(Ua).GetAwaiter().GetResult();
            if (source is not null) engine.SetBuildingSource(source.WithDiskCache());
        }
        if (!scene && !roads)
        {
            // Miami Beach looking out over the Atlantic, at a grazing angle, which is where the
            // surface is most of a mirror and most of what there is to disagree about.
            var atlantic = ToMercator(-80.1300, 25.7907);
            engine.Camera.CenterX = atlantic.X;
            engine.Camera.CenterY = atlantic.Y;
            engine.Camera.Resolution = 2.2;
            engine.Camera.Pitch = 72;
            engine.Camera.Bearing = 270;            // bearing turns the map: the view faces east
        }
        engine.Water.Enabled = true;
        engine.Water.MaxResolution = 24.0;
    }
    if (roads)
    {
        // Roads come off the building tiles, so without a source there is nothing to draw and
        // the comparison would be of two identical empty frames.
        if (!engine.BuildingTiles.HasSource)
        {
            var source = BuildingSources.OpenFreeMapAsync(Ua).GetAwaiter().GetResult();
            if (source is not null) engine.SetBuildingSource(source.WithDiskCache());
        }
        // Its own camera, and only when --scene has not already set one. Every check in the
        // scene mode is calibrated against the view that mode sets up — the reflection and the
        // night comparison both read the glass of particular towers — so moving it breaks them.
        // Run --roads on its own to see the roads; run it with --scene to prove they do not
        // disturb anything else.
        if (!scene && !water)
        {
            // South Beach rather than Midtown. Manhattan at this range is roofs and walls with
            // slivers of ground between them, and a comparison of two frames that contain almost
            // no road agrees about roads by not having any. Here the street grid is most of the
            // frame.
            var southBeach = ToMercator(-80.1300, 25.7850);
            engine.Camera.CenterX = southBeach.X;
            engine.Camera.CenterY = southBeach.Y;
            engine.Camera.Resolution = 0.40;
            engine.Camera.Pitch = 45;
            engine.Camera.Bearing = 0;
        }
        engine.Roads.Enabled = true;
        engine.Roads.MaxResolution = 4.0;
    }
    else if (!water && !globe)
    {
        // Not when water is on: this else belongs to the roads block, and without the guard it
        // put the camera back on Mount Rainier after the water block had aimed it at the
        // Atlantic - so the comparison was of two frames with no sea in them, which agree about
        // water perfectly and say nothing. It reported "water surfaces drawn: 0" and passed.
        //
        // And not when the globe is on, for the same reason and with a nastier symptom: the
        // camera went back to Rainier at 24 metres a pixel, where the blend is zero, while the
        // globe block's MaxLevel of 4 stayed behind. Both backends then drew one tile stretched
        // across a mountainside, agreed about it perfectly, and reported VULKAN MATCHES OPENGL
        // for a frame with no globe in it at all.
        engine.Camera.CenterX = rainier.X;
        engine.Camera.CenterY = rainier.Y;
        engine.Camera.Resolution = 24.0;
        engine.Camera.Pitch = 68;
        engine.Camera.Bearing = 20;
    }
    engine.Camera.Projection = ProjectionMode.Perspective;
    if (uploadsPerFrame > 0) engine.MaxUploadsPerFrame = uploadsPerFrame;

    // After the camera, deliberately: the projection is set just above, and the pins are placed
    // relative to wherever the view ended up. Done before this, two of the three modes drew
    // exactly the same picture as the plain run and the comparison said nothing.
    if (overlay)
    {
        engine.SetOverlaySource(Basemaps.EsriWorldTransportation(Ua).WithDiskCache());
        engine.OverlayOpacity = 0.85f;
    }
    if (flat)
    {
        engine.Camera.Projection = ProjectionMode.Orthographic;
        engine.Camera.Pitch = 0;
    }
    if (movers)
    {
        // The city ships beside this executable, exactly as it does beside the samples.
        var path = Path.Combine(AppContext.BaseDirectory, "cities", "amsterdam.json");
        engine.Scene = CityScene.TryLoad(path)
            ?? throw new FileNotFoundException("the baked city is missing", path);
        moverCars = engine.Scene.CarCount;
        moverWalkers = engine.Scene.WalkerCount;
        engine.Camera.CenterX = amsterdam.X;
        engine.Camera.CenterY = amsterdam.Y;
        // Close enough that a car is several pixels long: at 2 m/px they are one pixel, and
        // "drawn" could not be told from "not drawn". The first attempt at this put the camera
        // just north of the district's bounding box, where most of the traffic was behind it.
        engine.Camera.Resolution = 0.5;
        engine.Camera.Pitch = 55;
        engine.Camera.Bearing = 10;
    }
    if (vectors)
    {
        // A polygon and a label on the view centre, rendered by Mapsui into tiles and composited
        // through the third sampler. Built here rather than shared with a sample, so the check
        // depends on nothing but this project.
        var half = engine.Camera.Resolution * 160;
        var cx = engine.Camera.CenterX;
        var cy = engine.Camera.CenterY;
        var ring = new NetTopologySuite.Geometries.LinearRing(
        [
            new NetTopologySuite.Geometries.Coordinate(cx - half, cy - half),
            new NetTopologySuite.Geometries.Coordinate(cx + half, cy - half),
            new NetTopologySuite.Geometries.Coordinate(cx + half, cy + half),
            new NetTopologySuite.Geometries.Coordinate(cx - half, cy + half),
            new NetTopologySuite.Geometries.Coordinate(cx - half, cy - half),
        ]);
        var zone = new Mapsui.Nts.GeometryFeature(new NetTopologySuite.Geometries.Polygon(ring));
        zone.Styles.Add(new Mapsui.Styles.VectorStyle
        {
            Fill = new Mapsui.Styles.Brush(new Mapsui.Styles.Color(230, 40, 40, 180)),
            Outline = new Mapsui.Styles.Pen(new Mapsui.Styles.Color(0, 0, 0), 4),
        });
        var label = new Mapsui.Layers.PointFeature(cx, cy);
        label.Styles.Add(new Mapsui.Styles.LabelStyle
        {
            Text = "ZONE A",
            ForeColor = Mapsui.Styles.Color.White,
            BackColor = new Mapsui.Styles.Brush(Mapsui.Styles.Color.Black),
        });
        var vectorMap = new Mapsui.Map();
        vectorMap.Layers.Add(new Mapsui.Layers.MemoryLayer("zones") { Features = [zone, label] });
        engine.SetVectorSource(new MapsuiVectorSource(vectorMap));
    }
    if (markers)
    {
        // Built here rather than shared with the samples, so the check does not depend on a
        // sample project: three pins at fixed offsets is all the shader path needs.
        engine.Markers.Clear();
        var step = engine.Camera.Resolution * 120;
        for (var i = -1; i <= 1; i++)
            engine.Markers.Add(new MapMarker(engine.Camera.CenterX + i * step,
                                             engine.Camera.CenterY + i * step));
    }
    if (sky)
    {
        engine.Sky.Enabled = true;
        engine.Sky.Haze = 1.4;
        // The camera is tilted past the horizon only when the city is not also being drawn.
        //
        // Every check in the scene mode is calibrated against the view that mode sets up, and a
        // near-horizontal one fills the frame with window panes instead. Measured: the reflection
        // check counts 309,121 pixels brightening at the scene camera and 617 at this one, and
        // the night comparison goes from 1.19% of pixels differing to 43.39% -- the same 43.39%
        // whether the sky is drawn or not, so none of it is the sky. With the city on, the sky is
        // switched on where the camera already stands and the glass reflects it, which is the
        // part worth comparing; the sky pass itself is compared by --sky on its own.
        //
        // The sun is well off the view axis in both angles: a flip in either would leave the
        // bright side of the sky on the wrong side of the frame, and a sun straight ahead or
        // straight up would hide it.
        if (!scene)
        {
            engine.Camera.MaxPitch = MapCamera.PitchCeiling;
            engine.Camera.Pitch = 80;
            engine.Camera.Bearing = 20;
            engine.TerrainOptions.LightAzimuthDegrees = 115;
            engine.TerrainOptions.LightAltitudeDegrees = 12;
        }
    }
    if (lights)
    {
        // Dusk, or the lamps would be lost in daylight -- and so would a difference between
        // them. Two, aimed opposite ways and different colours, so a backend that lit only the
        // first or got the array stride wrong cannot match.
        engine.SetDaylightForTest(0.15f);
        engine.Lights.Clear();
        engine.Lights.Add(new MapLight(
            engine.Camera.CenterX, engine.Camera.CenterY,
            HeightMetres: 14, BearingDegrees: 90, TiltDegrees: 25,
            ConeDegrees: 60, RangeMetres: 500, Intensity: 1.6));
        engine.Lights.Add(new MapLight(
            engine.Camera.CenterX, engine.Camera.CenterY,
            HeightMetres: 14, BearingDegrees: 250, TiltDegrees: 40,
            ConeDegrees: 100, RangeMetres: 350,
            Colour: new ShapeColour(0.4f, 0.7f, 1f), Intensity: 1.2));
        engine.Lights.Enabled = true;
    }
    if (shapes)
    {
        // One solid and one see-through, which is the only place either is compared backend to
        // backend at all.
        engine.Shapes.Clear();
        var r = engine.Camera.Resolution * 200;
        Mapsui.MPoint[] Ring(double offset) =>
        [
            new(engine.Camera.CenterX - r + offset, engine.Camera.CenterY - r),
            new(engine.Camera.CenterX + offset,     engine.Camera.CenterY - r),
            new(engine.Camera.CenterX + offset,     engine.Camera.CenterY + r),
            new(engine.Camera.CenterX - r + offset, engine.Camera.CenterY + r),
        ];
        engine.Shapes.Add(new MapShape
        {
            Kind = ShapeKind.Polygon,
            Points = Ring(0),
            Fill = new ShapeColour(0.1f, 0.6f, 1f),
            Stroke = new ShapeColour(1f, 1f, 1f),
            StrokeWidthPixels = 3,
        });
        engine.Shapes.Add(new MapShape
        {
            Kind = ShapeKind.Polygon,
            Points = Ring(r * 1.4),
            Fill = new ShapeColour(1f, 0.2f, 0.1f, 0.4f),
            Stroke = new ShapeColour(1f, 0.9f, 0.2f, 0.7f),
            StrokeWidthPixels = 3,
        });
    }
}

static void Settle(TileRidgeEngine engine, int w, int h, double seconds)
{
    var clock = System.Diagnostics.Stopwatch.StartNew();
    var quiet = 0;
    while (clock.Elapsed.TotalSeconds < seconds)
    {
        var s = engine.RenderFrame(0, w, h, 1.0, 1 / 60.0);
        // TextureUploadsPending as well as the tile counts: with uploads on a worker, a tile
        // whose pixels are still in flight draws its coarser ancestor, so every count above can
        // say settled while the picture is still about to change under it. A capture taken then
        // is a capture of a different picture from the one the other backend took.
        if (s.TilesInFlight == 0 && s.TilesUploaded == 0 && s.TilesSelected > 0
            && s.TilesDrawn >= s.TilesSelected && engine.TextureUploadsPending == 0)
        { if (++quiet > 20) break; }
        else quiet = 0;
        Thread.Sleep(10);
    }
    for (int i = 0; i < 4; i++) engine.RenderFrame(0, w, h, 1.0, 1 / 60.0);
}

static (double Median, double P99, double Max) Pan(TileRidgeEngine engine, int w, int h, int frames)
{
    // A travel pan, the same motion the performance harness uses, so the two backends are
    // compared doing the work that actually costs something rather than sitting still.
    var times = new List<double>();
    var clock = System.Diagnostics.Stopwatch.StartNew();
    for (int i = 0; i < frames; i++)
    {
        engine.Drag((w / 2.0, h / 2.0), (w / 2.0 - 30, h / 2.0 - 12));
        var before = clock.Elapsed.TotalMilliseconds;
        engine.RenderFrame(0, w, h, 1.0, 1 / 60.0);
        times.Add(clock.Elapsed.TotalMilliseconds - before);
    }
    times.Sort();
    return (times[times.Count / 2], times[(int)(times.Count * 0.99)], times[^1]);
}

// Traffic is seeded, so resetting it and then advancing a fixed number of fixed-length frames
// puts both backends on exactly the same picture. Without this the settle loop, which runs on
// wall-clock, leaves the cars metres apart and every mover pixel reads as a difference.
static void SyncMovers(TileRidgeEngine engine, int w, int h)
{
    engine.Scene?.ResetMovers();
    for (int i = 0; i < 30; i++) engine.RenderFrame(0, w, h, 1.0, 1 / 60.0);
}

static void SavePng(ReadOnlySpan<byte> rgba, int w, int h, string path, bool flip)
{
    var bytes = rgba.ToArray();
    if (flip)
    {
        var flipped = new byte[bytes.Length];
        int stride = w * 4;
        for (int y = 0; y < h; y++) Array.Copy(bytes, (h - 1 - y) * stride, flipped, y * stride, stride);
        bytes = flipped;
    }
    var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
    using var bmp = new SKBitmap();
    var handle = System.Runtime.InteropServices.GCHandle.Alloc(bytes, System.Runtime.InteropServices.GCHandleType.Pinned);
    try
    {
        bmp.InstallPixels(info, handle.AddrOfPinnedObject(), w * 4);
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 95);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }
    finally { handle.Free(); }
}

// ---- Vulkan ----
Console.WriteLine("=== Vulkan ===");
using var context = VulkanContext.Create(null, null, validate: true);
Console.WriteLine($"device: {context.DeviceName}  maxSamples={context.MaxSampleCount}  aniso={context.MaxAnisotropy}");
var vkPixels = new byte[Width * Height * 4];
{
    var device = new VulkanGlDevice(context, exportable: false);
    using var engine = new TileRidgeEngine();
    engine.Initialize(device);
    Console.WriteLine($"caps: {engine.Capabilities}");
    Console.WriteLine($"depth bits: {device.QueryDepthBits(0)}");
    Configure(engine);
    Settle(engine, Width, Height, 90);
    var last = engine.LastFrame;
    Console.WriteLine($"vulkan frame: {last}");
    vkDrawn = last.TilesDrawn;
    if (scene) Console.WriteLine($"  buildings {engine.BuildingTiles.BuildingCount} in {engine.BuildingTiles.ResidentTiles} tiles, markers {engine.Markers.Count}");
    // Proof that there was something to compare: two frames with no roads in them agree
    // perfectly and say nothing at all.
    if (roads) Console.WriteLine($"  road surfaces drawn: {engine.BuildingTiles.RoadDraws().Count()}");
    // The same proof for water: two frames with no water in them agree about water perfectly.
    if (water) Console.WriteLine($"  water surfaces drawn: {engine.BuildingTiles.WaterDraws().Count()}");
    // The optional features, on the backend that implements them natively.
    Console.WriteLine();
    Console.WriteLine("--- graphics-card switches ---");
    engine.Gpu.GpuTiming = true;
    engine.Gpu.Anisotropy = 16f;
    for (int i = 0; i < 8; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
    Console.WriteLine($"  {engine.GpuFeatures.Summary}");
    Console.WriteLine($"  gpu time: {engine.LastFrame.GpuMs?.ToString("F3") ?? "none"} ms");
    engine.Gpu.SizeCachesFromVideoMemory = true;
    engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
    foreach (var f in engine.GpuFeatures.Features) Console.WriteLine($"    {f}");

    // ---- settings chosen for this device ----
    //
    // Run here as well as on the GL side, because this is the only backend where a preset can
    // reach ray tracing at all: on GL the Quality preset has nothing extra to ask for beyond
    // what Balanced already does, so GL alone would never exercise the branch that matters.
    Console.WriteLine($"  device: {engine.Capabilities!.DeviceClass}, {engine.Capabilities.Renderer}");
    foreach (var preset in new[] { GpuPreset.Balanced, GpuPreset.Quality })
    {
        engine.AutoConfigureGpu = GpuPreset.Off;
        engine.Gpu.Multisampling = 0;
        engine.Gpu.Anisotropy = 1f;
        engine.Gpu.RayTracedShadows = 0f;
        engine.Gpu.BuildingFacades = 0f;
        engine.AutoConfigureGpu = preset;
        for (var i = 0; i < 3; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
        var refused = string.Join("; ", engine.GpuFeatures.Unavailable.Select(f => f.ToString()));
        Console.WriteLine($"  {preset,-8} -> msaa {engine.Gpu.Multisampling}x aniso {engine.Gpu.Anisotropy:0.#}x"
            + $" facades {engine.Gpu.BuildingFacades:0.##} shadows {engine.Gpu.RayTracedShadows:0.##}"
            + (refused.Length == 0 ? "  (nothing refused)" : $"  REFUSED {refused}"));
        if (refused.Length > 0) presetRefusals++;
        if (preset == GpuPreset.Quality) qualityTraces = engine.Gpu.RayTracedShadows > 0;
        if (preset == GpuPreset.Balanced) balancedTraces = engine.Gpu.RayTracedShadows > 0;
        presetDrawsFacades = engine.Gpu.BuildingFacades > 0;
    }
    // ---- the capability record against what asking actually gets you ----
    //
    // The same loop the GL harness runs, and this is where it belongs: both of the under-claims
    // it was written for were this backend's. Vulkan reported no timer query while timing worked,
    // and no video-memory query while VK_EXT_memory_budget was answering, because the record was
    // reading GL version numbers and GL extension strings that Vulkan has neither of.
    {
        var caps = engine.Capabilities!;
        var claims = new (string Feature, bool Claimed, Action TurnOn)[]
        {
            ("msaa",             caps.SupportsMultisampling,   () => engine.Gpu.Multisampling = 4),
            ("anisotropy",       caps.SupportsAnisotropy,      () => engine.Gpu.Anisotropy = 8f),
            ("gpu timing",       caps.SupportsTimerQuery,      () => engine.Gpu.GpuTiming = true),
            ("vram sizing",      caps.SupportsGpuMemoryInfo,   () => engine.Gpu.SizeCachesFromVideoMemory = true),
            ("ray shadows",      caps.SupportsRayQuery,        () => engine.Gpu.RayTracedShadows = 0.5f),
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
            for (var i = 0; i < 4; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
            var status = engine.GpuFeatures.Features.FirstOrDefault(f => f.Name == feature);
            var worked = status.Name is not null && !status.Disappointed;
            Console.WriteLine($"  {feature,-17} record says {(claimed ? "yes" : "no "),-3}  asking got {(worked ? "it" : "refused"),-7}  [{status}]");
            if (claimed != worked) capabilityLies++;
        }
        engine.Gpu.Multisampling = 0;
        engine.Gpu.GpuTiming = false;
        engine.Gpu.SizeCachesFromVideoMemory = false;
    }

    engine.AutoConfigureGpu = GpuPreset.Off;
    engine.Gpu.RayTracedShadows = 0f;
    // Back to what Configure asked for, not to zero: this section is Vulkan-only, and leaving
    // it at zero here while OpenGL still had facades is exactly the mistake that made the two
    // frames 54.92% different.
    engine.Gpu.BuildingFacades = comparisonFacades;
    engine.Gpu.Reflections = comparisonFacades;
    engine.Gpu.Anisotropy = 16f;

    // Multisampling: hard-edge counts at 0x, 4x and 8x, the same measurement the GL checks use.
    foreach (var samples in new[] { 0, 4, 8 })
    {
        engine.Gpu.Multisampling = samples;
        for (int i = 0; i < 6; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
        var px = new byte[Width * Height * 4];
        device.Readback(px);
        long hard = 0;
        for (int y = 0; y < Height - 1; y++)
            for (int x = 0; x < Width - 1; x++)
            {
                int i0 = (y * Width + x) * 4, ir = (y * Width + x + 1) * 4, id = ((y + 1) * Width + x) * 4;
                foreach (var n in new[] { ir, id })
                {
                    var d = Math.Max(Math.Abs(px[i0] - px[n]),
                            Math.Max(Math.Abs(px[i0 + 1] - px[n + 1]), Math.Abs(px[i0 + 2] - px[n + 2])));
                    if (d > 90) hard++;
                }
            }
        Console.WriteLine($"  msaa {(samples == 0 ? "off" : samples + "x"),-4} hard edges {hard,7}   [{engine.GpuFeatures.Features.First(f => f.Name == "msaa")}]");
        if (samples == 8) SavePng(px, Width, Height, Path.Combine(outDir, "vk-msaa8.png"), flip: false);
    }
    engine.Gpu.Multisampling = 0;
    engine.Gpu.GpuTiming = false;
    for (int i = 0; i < 4; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
    Console.WriteLine();

    // Taken before anything below moves the camera or the light: everything after this point
    // is a measurement, and the comparison with OpenGL must be of the view both backends settled
    // on, not of wherever the last test left things.
    device.Readback(vkPixels);
    vkSettled = engine.LastFrame.FrameMs;
    SavePng(vkPixels, Width, Height, Path.Combine(outDir, scene ? "vk-scene.png" : "vk.png"), flip: false);

    // ---- the city's cars and people ----
    // Counters say the draw was issued; they do not say anything reached the picture. Movers off
    // and movers on, same camera, same frame budget: if the frames match, nothing was drawn.
    if (movers)
    {
        Console.WriteLine();
        Console.WriteLine("--- cars and people ---");
        var withMovers = new byte[Width * Height * 4];
        Array.Copy(vkPixels, withMovers, vkPixels.Length);
        engine.ShowMovers = false;
        for (int i = 0; i < 6; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
        var without = new byte[Width * Height * 4];
        device.Readback(without);
        long changed = 0;
        for (int i = 0; i < withMovers.Length; i += 4)
            if (Math.Abs(withMovers[i] - without[i]) > 8 ||
                Math.Abs(withMovers[i + 1] - without[i + 1]) > 8 ||
                Math.Abs(withMovers[i + 2] - without[i + 2]) > 8) changed++;
        moverPixelsPercent = changed * 100.0 / (Width * Height);
        Console.WriteLine($"  {moverCars} cars and {moverWalkers} on foot cover {moverPixelsPercent:F2}% of the frame");
        SavePng(withMovers, Width, Height, Path.Combine(outDir, "vk-movers.png"), flip: false);
        SavePng(without, Width, Height, Path.Combine(outDir, "vk-no-movers.png"), flip: false);
        engine.ShowMovers = true;
        SyncMovers(engine, Width, Height);
        device.Readback(vkPixels);
        SavePng(vkPixels, Width, Height, Path.Combine(outDir, "vk-movers.png"), flip: false);
    }

    // ---- ray-traced shadows ----
    // Not with shapes on screen. The battery below is about the ground: hillshade, cast
    // shadows, dusk and midnight. A drawn shape is an annotation and is deliberately exempt
    // from the hour - it keeps the colour it was given after dark - but it is still shaded by
    // the light, and a draped one takes the slope of the hill with it. So moving the sun at
    // midnight does change it, which is right for an annotation and makes the midnight check
    // below say something it was not written to say. Measured: 1.6% of the frame.
    if (context.SupportsRayQuery && !scene && !movers && !shapes && !roads && !water && !globe)
    {
        Console.WriteLine();
        Console.WriteLine("--- ray-traced shadows ---");

        // Hillshade off and the light held still, so the only thing that changes between the two
        // captures is the ray tracing. With hillshade on, relief alone darkens the frame and
        // swaps sides with the azimuth, and both checks below would pass with the rays switched
        // off entirely — which is exactly what they are supposed to catch.
        var hillshadeWas = engine.TerrainOptions.HillshadeStrength;
        engine.TerrainOptions.HillshadeStrength = 0.0;
        engine.TerrainOptions.LightAzimuthDegrees = 315;
        engine.TerrainOptions.LightAltitudeDegrees = 12;
        for (int i = 0; i < 20; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
        var lit = new byte[Width * Height * 4];
        device.Readback(lit);

        engine.Gpu.RayTracedShadows = 0.7f;
        for (int i = 0; i < 60; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
        var shaded = new byte[Width * Height * 4];
        device.Readback(shaded);
        Console.WriteLine($"  {engine.GpuFeatures.Features.First(f => f.Name == "ray shadows")}");
        Console.WriteLine($"  shadows active: {device.ShadowsActive}");

        long darkened = 0; long sum = 0;
        for (int i = 0; i < lit.Length; i += 4)
        {
            var before = lit[i] + lit[i + 1] + lit[i + 2];
            var after = shaded[i] + shaded[i + 1] + shaded[i + 2];
            if (before - after > 24) darkened++;
            sum += before - after;
        }
        shadowedPercent = 100.0 * darkened / (Width * Height);
        Console.WriteLine($"  {shadowedPercent:F1}% of the frame fell into shadow, mean darkening {(double)sum / (Width * Height) / 3.0:F1}");
        SavePng(shaded, Width, Height, Path.Combine(outDir, "vk-shadows.png"), flip: false);
        SavePng(lit, Width, Height, Path.Combine(outDir, "vk-no-shadows.png"), flip: false);

        // Moving the sun with the rays still on, and hillshade still off: nothing but the
        // shadows can change.
        engine.TerrainOptions.LightAzimuthDegrees = 135;
        for (int i = 0; i < 60; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
        var other = new byte[Width * Height * 4];
        device.Readback(other);
        SavePng(other, Width, Height, Path.Combine(outDir, "vk-shadows-se.png"), flip: false);

        long firstOnly = 0, secondOnly = 0, both = 0;
        for (int i = 0; i < lit.Length; i += 4)
        {
            var before = lit[i] + lit[i + 1] + lit[i + 2];
            var a = before - (shaded[i] + shaded[i + 1] + shaded[i + 2]) > 24;
            var b = before - (other[i] + other[i + 1] + other[i + 2]) > 24;
            if (a && b) both++;
            else if (a) firstOnly++;
            else if (b) secondOnly++;
        }
        shadowsMovedWithLight = firstOnly + secondOnly > both;
        Console.WriteLine($"  moving the sun north-west to south-east: {firstOnly} pixels shaded only "
            + $"by the first, {secondOnly} only by the second, {both} by both");

        // ---- the hillside shadowing itself ----
        //
        // Put the sun almost overhead. Nothing on a mountain can legitimately be in shadow then
        // except the few faces that overhang and the floors of the deepest valleys: a reading of
        // a few percent is the scene, and a large one is the terrain shadowing itself, because
        // the ray left the smooth interpolated normal and re-entered the flat triangle under it.
        //
        // That is not a theoretical failure. With the ray lifted two metres straight up, as it
        // was, the sunless faces of the Rockies and the hills behind Rio filled with solid black
        // blobs, and they survived every check above: they move with the sun, they darken a
        // meaningful part of the frame, and they are nowhere near the night tests. Only the
        // overhead sun separates them from a shadow.
        engine.TerrainOptions.LightAzimuthDegrees = 315;
        engine.TerrainOptions.LightAltitudeDegrees = 80;
        engine.Gpu.RayTracedShadows = 0f;
        for (int i = 0; i < 40; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
        var overheadLit = new byte[Width * Height * 4];
        device.Readback(overheadLit);

        engine.Gpu.RayTracedShadows = 0.7f;
        for (int i = 0; i < 60; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
        var overheadShaded = new byte[Width * Height * 4];
        device.Readback(overheadShaded);
        SavePng(overheadShaded, Width, Height, Path.Combine(outDir, "vk-shadows-overhead.png"), flip: false);

        long overheadDark = 0;
        for (int i = 0; i < overheadLit.Length; i += 4)
        {
            var before = overheadLit[i] + overheadLit[i + 1] + overheadLit[i + 2];
            var after = overheadShaded[i] + overheadShaded[i + 1] + overheadShaded[i + 2];
            if (before - after > 24) overheadDark++;
        }
        overheadShadowPercent = 100.0 * overheadDark / (Width * Height);
        Console.WriteLine($"  with the sun 80 degrees up, {overheadShadowPercent:F2}% of the mountain "
            + "is in shadow (a large figure is the hillside shadowing itself)");
        engine.TerrainOptions.LightAltitudeDegrees = 12;

        // A pan with the rays on: the structures are rebuilt as tiles come and go, which a
        // settled view never exercises at all.
        engine.Gpu.RayTracedShadows = 0.7f;
        for (int i = 0; i < 20; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
        var shadowPan = Pan(engine, Width, Height, 180);
        Console.WriteLine($"  panning with shadows: median {shadowPan.Median:F2} ms"
            + $"  p99 {shadowPan.P99:F2}  max {shadowPan.Max:F2}");
        Console.WriteLine($"  validation during the pan: {context.ValidationErrors} errors, {context.ValidationWarnings} warnings");
        shadowPanErrors = context.ValidationErrors;

        // ---- what nightfall may and may not do ----
        //
        // "Only ever darkens" is the wrong rule, and believing it cost a wrong fix. After dark
        // there is no sun, so there is no relief shading and nothing casting a shadow, and
        // ground that was pitch black in shadow comes UP to the same dim moonlight as the rest.
        // What nightfall must never do is leave the range between full daylight and that flat
        // night, which is what fading each effect separately did.
        //
        // Two checks, because either alone passes a fix that is wrong in the other direction:
        // the bound alone passes a multiply that keeps the ground lit from a turning direction
        // all night; the flatness alone passes shading that overshoots at dusk.
        Console.WriteLine();
        Console.WriteLine("--- nightfall ---");

        // Back to the mountain. The pan above left the camera somewhere with nothing standing
        // between the ground and the sun, so an earlier version of this was looking at a view
        // with no shadows in it at all — and reported a pass twice while saying nothing.
        engine.Camera.CenterX = rainier.X;
        engine.Camera.CenterY = rainier.Y;
        engine.Camera.Resolution = 24.0;
        engine.Camera.Pitch = 68;
        engine.Camera.Bearing = 20;
        engine.TerrainOptions.HillshadeStrength = 1.0;
        engine.Sun.Enabled = false;
        engine.TerrainOptions.LightAzimuthDegrees = 315;
        engine.TerrainOptions.LightAltitudeDegrees = 12.0;
        for (int i = 0; i < 80; i++) { engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0); Thread.Sleep(12); }

        byte[] Capture(float daylight, double azimuth)
        {
            engine.TerrainOptions.LightAzimuthDegrees = azimuth;
            engine.SetDaylightForTest(daylight);
            var px = new byte[Width * Height * 4];
            var previous = new byte[Width * Height * 4];
            for (int attempt = 0; attempt < 40; attempt++)
            {
                for (int i = 0; i < 4; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
                device.Readback(px);
                if (attempt > 0 && px.AsSpan().SequenceEqual(previous)) break;
                px.CopyTo(previous, 0);
                Thread.Sleep(40);
            }
            return px;
        }

        // Proof that any of this is looking at shadows at all.
        engine.Gpu.RayTracedShadows = 0f;
        var noShadows = Capture(1f, 315);
        engine.Gpu.RayTracedShadows = 0.8f;
        var fullDay = Capture(1f, 315);
        long shadowed = 0;
        for (int i = 0; i < fullDay.Length; i += 4) if (noShadows[i] - fullDay[i] > 12) shadowed++;
        var shadowFraction = (double)shadowed / (Width * Height);
        Console.WriteLine($"    shadows are live in this view: {shadowFraction:P1} of pixels darkened by them");
        shadowsLiveInDuskSweep = shadowFraction > 0.05;

        var night = Capture(0f, 315);

        // 1. Every pixel at every daylight level stays between its full-day and its night value.
        long outsideRange = 0;
        var worstExcess = 0;
        foreach (var daylight in new[] { 0.9f, 0.75f, 0.5f, 0.25f, 0.1f })
        {
            var frame = Capture(daylight, 315);
            for (int i = 0; i < frame.Length; i += 4)
                for (int c = 0; c < 3; c++)
                {
                    int low = Math.Min(fullDay[i + c], night[i + c]);
                    int high = Math.Max(fullDay[i + c], night[i + c]);
                    var excess = Math.Max(low - frame[i + c], frame[i + c] - high);
                    if (excess > 10) { outsideRange++; worstExcess = Math.Max(worstExcess, excess); }
                }
            Console.WriteLine($"    daylight {daylight:F2}: {outsideRange} channel readings outside the day-to-night range so far");
        }
        duskStaysInRange = outsideRange < Width * Height / 200;
        if (!duskStaysInRange) Console.WriteLine($"    worst overshoot {worstExcess} of 255");

        // 2. At midnight the picture does not depend on where the sun is, because there is no
        //    sun. A multiply fails this: hillshade and shadows stay at full strength and swap
        //    sides with the azimuth.
        var nightOtherWay = Capture(0f, 135);
        long nightDiffering = 0;
        for (int i = 0; i < night.Length; i += 4)
            if (Math.Abs(night[i] - nightOtherWay[i]) > 8) nightDiffering++;
        var nightDirectional = (double)nightDiffering / (Width * Height);
        Console.WriteLine($"    moving the sun at midnight changes {nightDirectional:P1} of pixels");
        nightIsFlat = nightDirectional < 0.01;

        engine.SetDaylightForTest(null);
        engine.TerrainOptions.LightAzimuthDegrees = 315;

        engine.Gpu.RayTracedShadows = 0f;
        engine.TerrainOptions.HillshadeStrength = hillshadeWas;
        engine.TerrainOptions.LightAzimuthDegrees = 315;
        engine.TerrainOptions.LightAltitudeDegrees = 45;
        for (int i = 0; i < 12; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
    }

    vkPan = Pan(engine, Width, Height, 240);

    // ---- where an upload-heavy frame's time actually goes ----
    //
    // The per-frame upload cap was taken on faith as the thing to lift. Measured, the cap is
    // protecting the frame rather than throttling the view, so the case for moving uploads off
    // the drawing thread rests on what they cost there. These are the two candidates: work done
    // on the calling thread inside CreateTexture, and waiting at the top of the next frame for
    // the previous one's copies and blits to finish on the GPU.
    if (uploadsPerFrame > 0)
    {
        Console.WriteLine();
        Console.WriteLine($"--- where the time goes at {engine.MaxUploadsPerFrame} uploads a frame ---");
        Console.WriteLine($"  the graphics queue family offers {context.QueueFamilyCount} queue(s)");

        // Both passes in one process, against the same disk cache and the same warmed driver.
        // Measured across two runs instead, the pool looked twice as good as it is: the second
        // run had a warm tile cache and was doing less work of every kind.
        //
        // The order is deliberately not fixed: an A then B that always runs in that order
        // measures warm-up as well as the change, so the second time round it runs B then A.
        var passes = new[] { (Pool: false, Queue: false), (Pool: true, Queue: false),
                             (Pool: true, Queue: true),  (Pool: true, Queue: false) };
        foreach (var (pooling, queue) in passes)
        {
            device.MaxPooledImages = pooling ? 192 : 0;
            device.UseTransferQueue = queue;
            device.ResetImagePoolCounts();
            device.ResetSkippedTileCount();
            engine.ClearCache();
            // Back to the same place each pass, because 240 drags move a long way and the two
            // passes would otherwise be over different ground.
            engine.Camera.CenterX = scene ? manhattan.X : rainier.X;
            engine.Camera.CenterY = scene ? manhattan.Y : rainier.Y;
            Settle(engine, Width, Height, 40);

            double cpuTotal = 0, allocTotal = 0, stageTotal = 0, waitTotal = 0;
            int uploads = 0, frames = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var wall = 0.0;
            for (var i = 0; i < 240; i++)
            {
                engine.Drag((Width / 2.0, Height / 2.0), (Width / 2.0 - 30, Height / 2.0 - 12));
                var before = clock.Elapsed.TotalMilliseconds;
                engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
                wall += clock.Elapsed.TotalMilliseconds - before;
                cpuTotal += device.UploadCpuMs;
                allocTotal += device.UploadAllocMs;
                stageTotal += device.UploadStageMs;
                waitTotal += device.FenceWaitMs;
                uploads += device.UploadsThisFrame;
                frames++;
            }
            var imagePool = device.ImagePoolCounts;
            var queueCounts = device.UploadQueueCounts;
            Console.WriteLine($"  pool {(pooling ? "on " : "off")} queue {(queue ? "on " : "off")}:"
                + $" {uploads} textures over {frames} frames, {wall / frames:F2} ms a frame in all");
            Console.WriteLine($"      calling thread inside CreateTexture : {cpuTotal / frames:F2} ms a frame"
                + $"  ({(uploads > 0 ? cpuTotal / uploads : 0):F3} ms each)");
            Console.WriteLine($"        vkCreateImage + vkAllocateMemory  : {allocTotal / frames:F2} ms a frame");
            Console.WriteLine($"        the copy into staging memory      : {stageTotal / frames:F2} ms a frame");
            Console.WriteLine($"      waiting for the previous frame      : {waitTotal / frames:F2} ms a frame");
            Console.WriteLine($"      images created {imagePool.Allocations}, reused {imagePool.Reuses}");
            if (queue)
            {
                Console.WriteLine($"      worker published {queueCounts.Published}, cancelled in flight {queueCounts.Cancelled}");
                queueFramePan = wall / frames;
                queuePerTexture = uploads > 0 ? cpuTotal / uploads : 0;
            }
            else
            {
                inlineFramePan = wall / frames;
                inlinePerTexture = uploads > 0 ? cpuTotal / uploads : 0;
            }
            // Zero whether the queue is on or off. With it on this is the check that earns its
            // keep: a tile whose upload has not landed must go on borrowing its coarser
            // ancestor, and if it does not, a hole opens where it used to be.
            Console.WriteLine($"      tiles the device could not draw: {device.TilesSkippedForMissingTexture}");
            if (device.TilesSkippedForMissingTexture > 0) skippedTiles += device.TilesSkippedForMissingTexture;
        }
        device.MaxPooledImages = 192;

        // ---- a still view, with uploads on the worker ----
        //
        // The failure mode this is for: nothing draws when the worker's fence signals. On a host
        // that only draws when asked, the frame that would show the last tile to arrive never
        // happens, and the map stops half covered with no way to tell why. So: a cold cache, a
        // camera that does not move, and frames drawn only while the engine keeps asking for
        // them. It has to reach full coverage, and then it has to stop.
        device.UseTransferQueue = true;
        engine.ClearCache();
        var asked = false;
        void OnAsk() => asked = true;
        engine.InvalidateRequested += OnAsk;
        asked = true;
        var onDemandFrames = 0;
        FrameStats stats = default;
        while (asked && onDemandFrames < 3000)
        {
            asked = false;
            stats = engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
            onDemandFrames++;
            Thread.Sleep(2);
        }
        engine.InvalidateRequested -= OnAsk;
        stillViewCovered = stats.TilesSelected > 0 && stats.TilesDrawn >= stats.TilesSelected
                           && engine.TextureUploadsPending == 0;
        stillViewIdled = !asked;
        Console.WriteLine($"  a still view on a draw-when-asked host: {onDemandFrames} frames,"
            + $" {stats.TilesDrawn}/{stats.TilesSelected} tiles drawn,"
            + $" {engine.TextureUploadsPending} uploads still in flight,"
            + $" {(stillViewIdled ? "then it went quiet" : "STILL ASKING")}");

        device.UseTransferQueue = false;
    }

    if (scene && context.SupportsRayQuery)
    {
        // The gate for ray-traced shadows: a bottom-level structure is built once per mesh and
        // only the top-level one is rebuilt per frame, so what matters is the hitch when a tile
        // arrives and how much memory the lot takes.
        Console.WriteLine();
        Console.WriteLine("--- acceleration structures over the resident building tiles ---");
        foreach (var fast in new[] { true, false })
        {
            var cost = device.MeasureAccelerationStructures(fastTrace: fast);
            Console.WriteLine($"  {(fast ? "fast trace" : "fast build"),-11}"
                + $" {cost.Meshes,3} meshes, {cost.Triangles,8} triangles"
                + $" -> {cost.StructureBytes / (1024.0 * 1024.0),7:F1} MB structures,"
                + $" {cost.ScratchBytes / (1024.0 * 1024.0),6:F1} MB peak scratch");
            Console.WriteLine($"              total {cost.BuildMs,7:F1} ms, worst single tile"
                + $" {cost.LargestBuildMs,6:F1} ms over {cost.LargestTriangles} triangles");
        }
        Console.WriteLine($"  mesh geometry kept on the CPU for occluders:"
            + $" {device.OccluderSourceBytes / (1024.0 * 1024.0):F1} MB");
        var free = device.FreeVideoMemoryMb;
        Console.WriteLine($"  free video memory: {free?.ToString() ?? "unknown"} MB");
    }
    else if (scene)
    {
        Console.WriteLine("  ray query unavailable on this device; no acceleration structures measured");
    }

// ---- procedural facades ----
//
// Vulkan only, so there is nothing to diff against OpenGL: these check the thing itself.
if (scene)
{
    Console.WriteLine();
    // ---- colouring buildings by what they are for ----
    //
    // Over a Toronto suburb, not the Manhattan view the rest of this file uses. Measured first:
    // the suburb classifies 99% of its buildings and the dense core 36-39%, and at street level
    // in the core the few towers filling the screen have no tenant inside their footprint and
    // sit under an administrative polygon the classifier deliberately ignores. Run there, this
    // repainted under 0.05% of the frame — the feature working exactly as the data allows, and
    // a check that said nothing.
    //
    // Colouring is switched on before the camera moves, so the tiles arrive classified and
    // there is no rebuild to wait for: turning it on drops every resident tile, and over
    // Manhattan only 1,417 of 19,769 buildings had come back twelve seconds later.
    {
        Console.WriteLine();
        Console.WriteLine("--- colouring buildings by what they are ---");
        var camWas = (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution, engine.Camera.Pitch);
        engine.Gpu.BuildingFacades = 0f;
        engine.Gpu.RayTracedShadows = 0f;
        var shadeWasStyles = engine.TerrainOptions.HillshadeStrength;
        engine.TerrainOptions.HillshadeStrength = 0.0;

        var suburb = ToMercator(-79.2500, 43.7700);
        engine.Camera.CenterX = suburb.X;
        engine.Camera.CenterY = suburb.Y;
        engine.Camera.Resolution = 1.2;
        engine.Camera.Pitch = 50;
        Settle(engine, Width, Height, 60);
        for (var i = 0; i < 400 && engine.BuildingTiles.WorkRemaining; i++)
        {
            engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
            Thread.Sleep(10);
        }
        var beforeStyles = new byte[Width * Height * 4];
        device.Readback(beforeStyles);
        var buildingsBefore = engine.BuildingTiles.BuildingCount;

        engine.BuildingColours.Enabled = true;
        for (var i = 0; i < 2000 && engine.BuildingTiles.BuildingCount < buildingsBefore; i++)
        {
            engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
            Thread.Sleep(10);
        }
        Settle(engine, Width, Height, 30);
        Console.WriteLine($"  Toronto suburb: {buildingsBefore} buildings before,"
            + $" {engine.BuildingTiles.BuildingCount} after reclassifying");
        var coloured = new byte[Width * Height * 4];
        device.Readback(coloured);

        long moved = 0;
        var hues = new HashSet<(int, int, int)>();
        for (var i = 0; i < beforeStyles.Length; i += 4)
        {
            if (Math.Abs(beforeStyles[i] - coloured[i]) > 10
                || Math.Abs(beforeStyles[i + 1] - coloured[i + 1]) > 10
                || Math.Abs(beforeStyles[i + 2] - coloured[i + 2]) > 10)
            {
                moved++;
                // Quantised, so that shading within one style does not read as another style.
                hues.Add((coloured[i] / 24, coloured[i + 1] / 24, coloured[i + 2] / 24));
            }
        }
        styleFraction = (double)moved / (Width * Height);
        styleColours = hues.Count;
        Console.WriteLine($"  {styleFraction:P1} of the frame changed colour, in {hues.Count} distinct shades");
        SavePng(coloured, Width, Height, Path.Combine(outDir, "vk-building-styles.png"), flip: false);
        SavePng(beforeStyles, Width, Height, Path.Combine(outDir, "vk-building-plain.png"), flip: false);

        // And off again returns the city as it was: the palette is a uniform, not something
        // baked into a mesh that would need rebuilding to undo.
        engine.BuildingColours.Enabled = false;
        for (var i = 0; i < 2000 && engine.BuildingTiles.BuildingCount < buildingsBefore; i++)
        {
            engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
            Thread.Sleep(10);
        }
        Settle(engine, Width, Height, 30);
        var back = new byte[Width * Height * 4];
        device.Readback(back);
        long stillDifferent = 0;
        for (var i = 0; i < beforeStyles.Length; i += 4)
            if (Math.Abs(beforeStyles[i] - back[i]) > 10) stillDifferent++;
        styleReverts = (double)stillDifferent / (Width * Height) < 0.02;
        Console.WriteLine($"  switched off again: {(double)stillDifferent / (Width * Height):P2} of the frame still differs");

        // ---- and pitched roofs on the same suburb ----
        //
        // Every capture here waits for the building layer to come back and stop changing, not
        // for a number of frames. Turning roofs on drops every resident tile — a roof is
        // geometry — and the first version of this captured during the rebuild: it reported
        // 19.6% of the frame changed, which was the city disappearing, not roofs appearing.
        // A close-up showed the houses as flat pads with no walls at all.
        int SettledBuildings()
        {
            var last = -1; var same = 0;
            for (var i = 0; i < 8000; i++)
            {
                engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
                var now = engine.BuildingTiles.BuildingCount;
                // InFlight as well as WorkRemaining. WorkRemaining only counts tiles already
                // decoded and waiting to be built, so during a rebuild there are lulls where
                // nothing is waiting because everything is still being fetched — and the count
                // sits still long enough to look settled. That is how a fifth of the city
                // passed for all of it.
                var busy = engine.BuildingTiles.WorkRemaining || engine.BuildingTiles.InFlight > 0;
                if (now == last && now > 0 && !busy) { if (++same > 60) break; }
                else same = 0;
                last = now;
                Thread.Sleep(5);
            }
            return last;
        }

        {
            engine.Camera.Resolution = 0.25;
            engine.Camera.Pitch = 62;
            engine.TerrainOptions.LightAltitudeDegrees = 35;
            engine.TerrainOptions.LightAzimuthDegrees = 220;
            engine.TerrainOptions.HillshadeStrength = 0.0;
            engine.Roofs.Enabled = false;
            // Cleared first. Without it the flat count is whatever was left resident from the
            // wider view this block arrives from — 6,509 buildings against the 1,800 this view
            // actually covers — and the roofed pass, which starts from a clear, looks like a
            // city that never came back.
            engine.BuildingTiles.Clear();
            var flatCount = SettledBuildings();
            Settle(engine, Width, Height, 30);
            var closeFlat = new byte[Width * Height * 4];
            device.Readback(closeFlat);
            SavePng(closeFlat, Width, Height, Path.Combine(outDir, "vk-roofs-close-flat.png"), flip: false);

            engine.Roofs.Enabled = true;
            var roofCount = SettledBuildings();
            Settle(engine, Width, Height, 30);
            var closeRoofs = new byte[Width * Height * 4];
            device.Readback(closeRoofs);
            SavePng(closeRoofs, Width, Height, Path.Combine(outDir, "vk-roofs-close.png"), flip: false);

            long changed = 0;
            for (var i = 0; i < closeFlat.Length; i += 4)
                if (Math.Abs(closeFlat[i] - closeRoofs[i]) > 10
                    || Math.Abs(closeFlat[i + 1] - closeRoofs[i + 1]) > 10
                    || Math.Abs(closeFlat[i + 2] - closeRoofs[i + 2]) > 10) changed++;
            roofFraction = (double)changed / (Width * Height);
            // The same city both times, or the measurement is of a rebuild rather than a roof.
            roofSameCity = roofCount > 0 && flatCount > 0
                && Math.Abs(roofCount - flatCount) < Math.Max(flatCount * 0.05, 20);
            Console.WriteLine($"  pitched roofs close up: {flatCount} buildings flat, {roofCount} after,"
                + $" {engine.BuildingTiles.RoofedCount} given a roof, {roofFraction:P1} of the frame changed");

            if (context.SupportsRayQuery)
            {
                var errorsBefore = context.ValidationErrors;
                // The per-frame cap on acceleration-structure builds is there to stop a burst
                // costing a frame; here it only means the shadows arrive over several seconds,
                // which a capture does not wait for.
                var capWasRoofs = device.MaxOccluderBuildsPerFrame;
                device.MaxOccluderBuildsPerFrame = 10000;
                engine.Gpu.RayTracedShadows = 0.8f;
                engine.TerrainOptions.LightAltitudeDegrees = 26;
                Settle(engine, Width, Height, 30);
                for (var i = 0; i < 300; i++) { engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0); Thread.Sleep(4); }
                var shadowed = new byte[Width * Height * 4];
                device.Readback(shadowed);
                long darker = 0;
                for (var i = 0; i < closeRoofs.Length; i += 4)
                    if (closeRoofs[i] - shadowed[i] > 12) darker++;
                roofShadowFraction = (double)darker / (Width * Height);
                roofShadowsClean = context.ValidationErrors == errorsBefore;
                Console.WriteLine($"  roofs with shadows: {roofShadowFraction:P1} darkened,"
                    + $" {context.ValidationErrors - errorsBefore} validation errors");
                SavePng(shadowed, Width, Height, Path.Combine(outDir, "vk-roofs-shadowed.png"), flip: false);
                Console.WriteLine($"  occluders over the roofed suburb: {device.OccluderCount}");
                device.MaxOccluderBuildsPerFrame = capWasRoofs;
                engine.Gpu.RayTracedShadows = 0f;
                engine.TerrainOptions.LightAltitudeDegrees = 45;
            }
            engine.Roofs.Enabled = false;
            SettledBuildings();
        }

        engine.TerrainOptions.HillshadeStrength = shadeWasStyles;
        (engine.Camera.CenterX, engine.Camera.CenterY, engine.Camera.Resolution, engine.Camera.Pitch) = camWas;
        Settle(engine, Width, Height, 60);
    }

    Console.WriteLine("--- building facades ---");

    byte[] Shot()
    {
        var px = new byte[Width * Height * 4];
        var previous = new byte[Width * Height * 4];
        for (int attempt = 0; attempt < 30; attempt++)
        {
            for (int i = 0; i < 4; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
            device.Readback(px);
            if (attempt > 0 && px.AsSpan().SequenceEqual(previous)) break;
            px.CopyTo(previous, 0);
            Thread.Sleep(30);
        }
        return px;
    }

    long Differing(byte[] a, byte[] b)
    {
        long n = 0;
        for (var i = 0; i < a.Length; i += 4) if (Math.Abs(a[i] - b[i]) > 8) n++;
        return n;
    }

    engine.SetDaylightForTest(1f);
    engine.Gpu.BuildingFacades = 0f;
    var plain = Shot();
    engine.Gpu.BuildingFacades = 1f;
    var textured = Shot();
    var changedClose = (double)Differing(plain, textured) / (Width * Height);
    Console.WriteLine($"    close up, facades change {changedClose:P1} of the frame");

    // Aliasing is not "the picture changed", it is "the picture crawls". Measured as how much
    // a third-of-a-pixel camera nudge moves the frame, at a distance where a window is smaller
    // than a pixel. A pattern that is properly faded out contributes nothing extra to that;
    // one that is still being drawn at sub-pixel size shimmers, and the number jumps.
    //
    // The first version of this check asked whether facades changed a distant frame at all. It
    // passed with the fade deliberately removed, because at that distance the buildings cover
    // so few pixels that even full aliasing moved only 0.18% of the frame.
    var resolutionWas = engine.Camera.Resolution;
    engine.Camera.Resolution = resolutionWas * 9;
    var centreWas = engine.Camera.CenterX;

    // Settled hard before measuring anything. Pulling back nine times asks for a different set
    // of tiles, and a frame still streaming them moves far more than any shimmer would: the
    // first version of this read a 61% "flat-shaded" baseline, which is tiles arriving, not
    // aliasing, and it made the comparison meaningless.
    for (var warm = 0; warm < 6; warm++) { Shot(); Thread.Sleep(120); }

    double Crawl()
    {
        engine.Camera.CenterX = centreWas;
        var a = Shot();
        engine.Camera.CenterX = centreWas + engine.Camera.Resolution * 0.3;   // a third of a pixel
        var b = Shot();
        engine.Camera.CenterX = centreWas;
        long n = 0;
        for (var i = 0; i < a.Length; i += 4) if (Math.Abs(a[i] - b[i]) > 16) n++;
        return (double)n / (Width * Height);
    }

    engine.Gpu.BuildingFacades = 0f;
    var crawlPlain = Crawl();
    engine.Gpu.BuildingFacades = 1f;
    var crawlTextured = Crawl();
    Console.WriteLine($"    a third-of-a-pixel nudge at {engine.Camera.Resolution:F1} m/px moves"
        + $" {crawlPlain:P2} of the frame flat-shaded, {crawlTextured:P2} with facades");
    engine.Camera.Resolution = resolutionWas;

    // ---- reflections ----
    //
    // Directional, the way the hillshade check is: a reflection is of something, so moving what
    // it reflects has to move it. A check that only asked "did the picture change" would pass
    // on a flat tint added to every pane, which is the thing most likely to be built by mistake.
    Console.WriteLine();
    Console.WriteLine("--- reflections on glass ---");
    engine.Gpu.BuildingFacades = 1f;
    var azimuthWas = engine.TerrainOptions.LightAzimuthDegrees;

    // Four frames, not two. Moving the sun moves the hillshade and the wall shading as well,
    // so comparing two lit frames measures mostly those: the first version of this check
    // reported 256,135 pixels "following the sun" while reflections were doing nothing at all.
    // What has to move is the reflection's own contribution, which is the difference the
    // feature makes at one sun angle, compared against the difference it makes at another.
    engine.Gpu.Reflections = 0f;
    var reflectOff = Shot();
    engine.Gpu.Reflections = 1f;
    var reflectEast = Shot();

    engine.TerrainOptions.LightAzimuthDegrees = azimuthWas + 180;
    engine.Gpu.Reflections = 0f;
    var offWest = Shot();
    engine.Gpu.Reflections = 1f;
    var reflectWest = Shot();
    engine.TerrainOptions.LightAzimuthDegrees = azimuthWas;

    long litByReflection = 0, movedWithTheSun = 0;
    for (var i = 0; i < reflectOff.Length; i += 4)
    {
        if (reflectEast[i] > reflectOff[i] + 12) litByReflection++;
        var contributionEast = reflectEast[i] - reflectOff[i];
        var contributionWest = reflectWest[i] - offWest[i];
        if (Math.Abs(contributionEast - contributionWest) > 12) movedWithTheSun++;
    }
    Console.WriteLine($"    {litByReflection} pixels brighten when glass reflects, and on"
        + $" {movedWithTheSun} of them the reflection itself changes when the sun crosses over");

    // Fresnel's own signature: a pane seen face on barely reflects and the same pane seen along
    // the wall is a mirror, so the strength has to vary widely across a street of towers. A
    // check that only asked "does glass brighten" passes just as well when every pane is fully
    // mirrored, which is what an inverted normal gives — it reads as a bright city rather than
    // as a fault, and nothing but looking at the picture caught it. With the normal inverted
    // this reads 1.0; with Fresnel working the brightest panes are several times the median.
    var contributions = new List<int>();
    for (var i = 0; i < reflectOff.Length; i += 4)
    {
        var c = reflectEast[i] - reflectOff[i];
        if (c > 2) contributions.Add(c);
    }
    double spread = 0;
    if (contributions.Count > 50)
    {
        contributions.Sort();
        var median = contributions[contributions.Count / 2];
        var high = contributions[(int)(contributions.Count * 0.98)];
        spread = median > 0 ? (double)high / median : 0;
    }
    Console.WriteLine($"    the strongest reflections are {spread:F1} times the median,"
        + " which is the angle dependence Fresnel gives");
    reflectionsVaryWithAngle = spread > 1.8;
    reflectionsBrightenGlass = litByReflection > 3000;
    reflectionsFollowTheSun = movedWithTheSun > 3000;

    // And nothing at all with the strength at zero, which is what every other backend and
    // every unchanged frame depends on.
    engine.Gpu.Reflections = 0f;
    var reflectOffAgain = Shot();
    long driftWithReflectionsOff = 0;
    for (var i = 0; i < reflectOff.Length; i += 4)
        if (reflectOff[i] != reflectOffAgain[i]) driftWithReflectionsOff++;
    Console.WriteLine($"    with reflections off the frame is unchanged on"
        + $" {reflectOff.Length / 4 - driftWithReflectionsOff} of {reflectOff.Length / 4} pixels");
    reflectionsOffChangesNothing = driftWithReflectionsOff == 0;

    // Night: windows light up, and none of that light lands on a roof. Roofs are found as the
    // pixels that a straight-down light leaves brightest, which is what an upward face is.
    engine.SetDaylightForTest(0f);
    engine.Gpu.BuildingFacades = 0f;
    var nightPlain = Shot();
    engine.Gpu.BuildingFacades = 1f;
    var nightLit = Shot();
    long warmerPixels = 0;
    for (var i = 0; i < nightLit.Length; i += 4)
        if (nightLit[i] > nightPlain[i] + 25 && nightLit[i] > nightLit[i + 2] + 10) warmerPixels++;
    Console.WriteLine($"    at night {warmerPixels} pixels are lit windows");

    facadesChangeTheWall = changedClose > 0.05;
    // Allowed a little more movement than flat shading, not several times more.
    facadesFadeWithDistance = crawlTextured < crawlPlain + 0.004;
    facadesLightUpAtNight = warmerPixels > 200;
    warmerPixelsReported = warmerPixels;

    // Roofs, measured against the same frame from straight above rather than against a number.
    //
    // The glow was first computed from the wall pattern without asking which way the surface
    // faced, and laid bright bars across every flat roof. Two earlier versions of this check
    // were a bound on the warm-pixel count of the tilted view, which had to be re-derived by
    // hand every time anything about the facade changed — and silently stopped separating when
    // the lit-pane density moved. This compares two views of the same city instead: from
    // straight above almost nothing but roof is in sight, so if roofs glow the count is of the
    // same order as the tilted one, and if they do not it is a rounding error beside it.
    //
    // Self-calibrating, so a change to how many panes light up moves both numbers together.
    // Measured: 0 lit pixels from above with the roof exemption in place, 28,976 without it,
    // against about 100,000 from the tilted view either way.
    // Orthographic, not just pitch 0. A perspective camera looking straight down still shows
    // the sides of everything away from the centre of the frame, and that wall glow is real:
    // it read 17,258 pixels with the roof exemption working, which is a fifth of the tilted
    // count and far too close to the 41,918 a broken one gives. Orthographic has no such
    // spread — nothing but roof is in sight — so the two cases separate properly.
    var pitchWas = engine.Camera.Pitch;
    var projectionWas = engine.Camera.Projection;
    engine.Camera.Pitch = 0;
    engine.Camera.Projection = ProjectionMode.Orthographic;
    for (var i = 0; i < 8; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
    engine.Gpu.BuildingFacades = 0f;
    var downPlain = Shot();
    engine.Gpu.BuildingFacades = 1f;
    var downLit = Shot();
    long warmFromAbove = 0;
    for (var i = 0; i < downLit.Length; i += 4)
        if (downLit[i] > downPlain[i] + 25 && downLit[i] > downLit[i + 2] + 10) warmFromAbove++;

    // The control. Without it "no window light from above" passes on a picture with no roofs
    // in it, or with the facade not running on them at all — the two ways this check could
    // report success while measuring nothing. By day the same view must visibly change when
    // facades come on, which is only true if roofs are in sight and taking the facade path.
    engine.SetDaylightForTest(1f);
    engine.Gpu.BuildingFacades = 0f;
    var downDayPlain = Shot();
    engine.Gpu.BuildingFacades = 1f;
    var downDayLit = Shot();
    long roofPixelsChanged = 0;
    for (var i = 0; i < downDayLit.Length; i += 4)
        if (Math.Abs(downDayLit[i] - downDayPlain[i]) > 4) roofPixelsChanged++;
    Console.WriteLine($"    and by day the same view changes on {roofPixelsChanged} pixels,"
        + " so roofs are in sight and taking the facade path");
    roofsAreInView = roofPixelsChanged > 20000;

    engine.Camera.Pitch = pitchWas;
    engine.Camera.Projection = projectionWas;
    engine.Gpu.BuildingFacades = 0f;
    engine.SetDaylightForTest(null);

    Console.WriteLine($"    from straight above {warmFromAbove} pixels are lit,"
        + $" against {warmerPixels} from the tilted view");
    warmerPixelsReported = warmFromAbove;
    roofsStayDark = warmerPixels > 0 && warmFromAbove < warmerPixels * 0.05;
}

    // ---- buildings as occluders ----
    //
    // Read back from the device's own image, so none of this depends on a window: the compositor
    // on this machine is currently showing white for Vulkan windows, and an offscreen readback
    // is the honest way to check what was drawn regardless.
    if (scene && context.SupportsRayQuery)
    {
        Console.WriteLine();
        Console.WriteLine("--- buildings casting shadows ---");

        byte[] ShotRt()
        {
            var px = new byte[Width * Height * 4];
            var previous = new byte[Width * Height * 4];
            for (int attempt = 0; attempt < 40; attempt++)
            {
                for (int i = 0; i < 4; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
                device.Readback(px);
                if (attempt > 0 && px.AsSpan().SequenceEqual(previous)) break;
                px.CopyTo(previous, 0);
                Thread.Sleep(40);
            }
            return px;
        }

        // Hillshade off and the light held still, so the only thing that changes between the two
        // captures is whether the buildings are in the acceleration structure. A low sun, so a
        // tower throws its shadow a long way down the street rather than onto its own footprint.
        var shadeWas = engine.TerrainOptions.HillshadeStrength;
        engine.TerrainOptions.HillshadeStrength = 0.0;
        engine.Gpu.BuildingFacades = 1f;   // the picture is worth looking at; measured below with it off
        engine.TerrainOptions.LightAzimuthDegrees = 240;
        // Not a low sun. At 14 degrees the shadows are so long that a street between towers is
        // shaded whichever way the sun points, which is physically right and useless as a test:
        // turning the sun around moved 387 pixels out of the shade and left 29,222 in it.
        engine.TerrainOptions.LightAltitudeDegrees = 42;
        engine.Gpu.BuildingFacades = 0f;      // nothing on the walls to confuse the measurement
        engine.Gpu.RayTracedShadows = 0f;
        var noShadow = ShotRt();
        engine.Gpu.RayTracedShadows = 0.85f;
        var withShadow = ShotRt();

        long darkened = 0; long sum = 0;
        for (var i = 0; i < noShadow.Length; i += 4)
        {
            var drop = noShadow[i] - withShadow[i];
            if (drop > 12) { darkened++; sum += drop; }
        }
        SavePng(withShadow, Width, Height, Path.Combine(outDir, "vk-building-shadows.png"), flip: false);
        SavePng(noShadow, Width, Height, Path.Combine(outDir, "vk-building-noshadows.png"), flip: false);
        var shadowFraction = (double)darkened / (Width * Height);
        Console.WriteLine($"  {shadowFraction:P1} of the frame darkened, mean drop"
            + $" {(darkened > 0 ? (double)sum / darkened : 0):F1} of 255");
        Console.WriteLine($"  occluders this frame: {device.OccluderCount}");

        // And they have to move with the sun, or a fixed darkening somewhere would pass.
        engine.TerrainOptions.LightAzimuthDegrees = 60;
        var fromTheOtherSide = ShotRt();
        long movedAway = 0, stayed = 0;
        for (var i = 0; i < withShadow.Length; i += 4)
        {
            var wasDark = noShadow[i] - withShadow[i] > 12;
            var isDark = noShadow[i] - fromTheOtherSide[i] > 12;
            if (wasDark && !isDark) movedAway++;
            else if (wasDark && isDark) stayed++;
        }
        Console.WriteLine($"  turning the sun around: {movedAway} pixels left the shade, {stayed} stayed in it");

        // ---- the same thing on a host that draws only when asked ----
        //
        // Every capture above loops frames, which no real host does: Avalonia and WPF draw when
        // something asks them to. Occluders are collected during the draws and the structure for
        // the frame was recorded before them, so a shadow appears one frame later — and on a
        // settled city there is no later frame unless the engine asks for one.
        // The per-frame build cap asks for another frame when it is hit, which would carry this
        // test on its own and hide whether a built occluder asks for the frame that uses it. The
        // cap is lifted so it cannot: this is also the ordinary case for a small city, where
        // there are fewer tiles than the cap and it never trips.
        var capWas = device.MaxOccluderBuildsPerFrame;
        device.MaxOccluderBuildsPerFrame = 10000;
        engine.Gpu.RayTracedShadows = 0f;
        for (var i = 0; i < 40; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
        Thread.Sleep(400);
        var settled = new byte[Width * Height * 4];
        device.Readback(settled);

        var asked = false;
        void OnAsk() => asked = true;
        engine.InvalidateRequested += OnAsk;
        engine.Gpu.RayTracedShadows = 0.85f;
        // One frame for the change, then frames ONLY while the engine keeps asking for them.
        asked = true;
        var onDemandFrames = 0;
        while (asked && onDemandFrames < 400)
        {
            asked = false;
            engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
            onDemandFrames++;
            Thread.Sleep(4);
        }
        engine.InvalidateRequested -= OnAsk;
        device.MaxOccluderBuildsPerFrame = capWas;
        var onDemand = new byte[Width * Height * 4];
        device.Readback(onDemand);
        long onDemandDark = 0;
        for (var i = 0; i < settled.Length; i += 4) if (settled[i] - onDemand[i] > 12) onDemandDark++;
        var onDemandFraction = (double)onDemandDark / (Width * Height);
        Console.WriteLine($"  drawing only when asked: {onDemandFrames} frames,"
            + $" {onDemandFraction:P1} of the frame in shade");
        shadowsArriveOnDemand = onDemandFraction > 0.03;

        buildingsCastShadows = shadowFraction > 0.03;
        // A fifth of the shade, not a majority of it. Between towers this close together a good
        // deal of the street is in a permanent well and is shaded whichever way the sun points,
        // which is correct rather than a fault: at 14 degrees altitude only 387 pixels of 29,609
        // came out of the shade, and even at 42 degrees it is 8,777 of 23,079. What the check is
        // actually for is that the shade depends on where the sun is at all.
        var shadeTotal = movedAway + stayed;
        buildingShadowsFollowTheSun = shadeTotal > 0 && movedAway > shadeTotal / 5;

        // The exaggeration slider with shadows on. Building geometry carries the ground folded
        // in, so every structure has to be rebuilt when it moves — the one case terrain does not
        // have, and the one most likely to leave shadows standing where the ground used to be.
        // The reference is taken HERE, not reused from above: the sun was moved for the test
        // before this one, so comparing against the earlier frame measured the light, not the
        // rebuild, and read 39.88%.
        var beforeExaggeration = ShotRt();
        var exaggerationWas = engine.TerrainOptions.Exaggeration;
        engine.TerrainOptions.Exaggeration = exaggerationWas * 2.5;
        var stretched = ShotRt();
        long stretchedDiff = 0;
        for (var i = 0; i < stretched.Length; i += 4)
            if (Math.Abs(beforeExaggeration[i] - stretched[i]) > 8) stretchedDiff++;
        engine.TerrainOptions.Exaggeration = exaggerationWas;
        var backAgain = ShotRt();
        long exaggerationDiff = 0;
        for (var i = 0; i < beforeExaggeration.Length; i += 4)
            if (Math.Abs(beforeExaggeration[i] - backAgain[i]) > 8) exaggerationDiff++;
        Console.WriteLine($"  stretching the ground 2.5x moved {(double)stretchedDiff / (Width * Height):P1}"
            + " of the frame, so the slider was doing something");
        var exaggerationFraction = (double)exaggerationDiff / (Width * Height);
        Console.WriteLine($"  exaggeration out and back with shadows on: {exaggerationFraction:P2} of pixels differ"
            + $" from before, {context.ValidationErrors} validation errors");
        exaggerationSurvives = exaggerationFraction < 0.02 && context.ValidationErrors == 0;

        // ---- buildings receiving shadows ----
        //
        // The casting test above measures the whole frame, where a darkened street and a
        // darkened wall count the same. This measures only the pixels the buildings themselves
        // cover, found by drawing the view with the building layer off and taking the pixels
        // that change when it comes back. Geometry does not move between the captures, so the
        // mask holds for the later ones taken under a different sun.
        var receiveMask = new bool[Width * Height];
        {
            engine.Gpu.BuildingFacades = 0f;
            engine.Gpu.RayTracedShadows = 0f;
            engine.TerrainOptions.LightAzimuthDegrees = 240;
            // Low, so one tower reaches the one beside it rather than only the street.
            engine.TerrainOptions.LightAltitudeDegrees = 26;

            engine.BuildingTiles.Visible = false;
            var groundOnly = ShotRt();
            engine.BuildingTiles.Visible = true;
            var litBuildings = ShotRt();
            engine.Gpu.RayTracedShadows = 0.85f;
            var shadedBuildings = ShotRt();

            long masked = 0, onWalls = 0, dropSum = 0;
            for (var i = 0; i < groundOnly.Length; i += 4)
            {
                var isBuilding = Math.Abs(groundOnly[i] - litBuildings[i]) > 8
                              || Math.Abs(groundOnly[i + 1] - litBuildings[i + 1]) > 8
                              || Math.Abs(groundOnly[i + 2] - litBuildings[i + 2]) > 8;
                receiveMask[i / 4] = isBuilding;
                if (!isBuilding) continue;
                masked++;
                var drop = litBuildings[i] - shadedBuildings[i];
                if (drop > 12) { onWalls++; dropSum += drop; }
            }
            receivedFraction = masked > 0 ? (double)onWalls / masked : 0;
            Console.WriteLine($"  buildings cover {masked} pixels; {receivedFraction:P1} of them darken"
                + $" when shadows come on, mean drop {(onWalls > 0 ? (double)dropSum / onWalls : 0):F1} of 255");
            SavePng(shadedBuildings, Width, Height, Path.Combine(outDir, "vk-buildings-receiving.png"), flip: false);
            SavePng(litBuildings, Width, Height, Path.Combine(outDir, "vk-buildings-lit.png"), flip: false);
            // A twentieth of the building pixels. Most of a facade is either turned away from a
            // low sun — already at the shade floor, and never traced — or has nothing in front
            // of it. What has to be true is that some of it is shadowed by something else at all.
            buildingsReceiveShadows = receivedFraction > 0.05;
        }

        // ---- and the same walls must not shadow themselves ----
        //
        // With the sun nearly overhead almost nothing in a city can be in shade. This is the
        // self-shadowing check: a ray that leaves a surface still inside its own geometry can
        // hit it immediately, and a sunlit wall comes out shaded for no reason.
        //
        // Measured, because the first guess at this was wrong in both directions. Starting the
        // ray exactly on the surface is not catastrophic — traversal mostly misses a triangle at
        // t = 0 — but it is not clean either: with the offset at zero this reads 4.4% against
        // 0.0% with it, and the low-sun figure above inflates from 17.0% to 23.5% with shade
        // that is not cast by anything. Hence the bar below is 2%, not the 10% first written,
        // which 4.4% walked straight through.
        {
            engine.TerrainOptions.LightAltitudeDegrees = 84;
            engine.Gpu.RayTracedShadows = 0f;
            var noonLit = ShotRt();
            engine.Gpu.RayTracedShadows = 0.85f;
            var noonShaded = ShotRt();
            long masked = 0, atNoon = 0;
            for (var i = 0; i < noonLit.Length; i += 4)
            {
                if (!receiveMask[i / 4]) continue;
                masked++;
                if (noonLit[i] - noonShaded[i] > 12) atNoon++;
            }
            noonSelfShadow = masked > 0 ? (double)atNoon / masked : 1;
            Console.WriteLine($"  with the sun overhead, {noonSelfShadow:P1} of the building pixels darken");
            SavePng(noonShaded, Width, Height, Path.Combine(outDir, "vk-buildings-noon.png"), flip: false);
            // 2%: it reads 0.0% with the offset and 4.4% without, so this is the one bar that
            // separates them. Not zero, because at 84 degrees a low block beside a tall one is
            // genuinely in its shade and should be.
            sunlitWallsStayLit = noonSelfShadow < 0.02;
            engine.TerrainOptions.LightAltitudeDegrees = 42;
        }

        // One wider frame to look at. The measurement above is deliberately close in, where a
        // tower fills half the view; this is the picture the feature is for.
        engine.Camera.Resolution *= 4;
        engine.Camera.Pitch = 55;
        engine.TerrainOptions.LightAzimuthDegrees = 215;
        engine.TerrainOptions.LightAltitudeDegrees = 34;
        engine.Gpu.BuildingFacades = 1f;
        engine.Gpu.RayTracedShadows = 0.8f;
        for (var warm = 0; warm < 8; warm++) { ShotRt(); Thread.Sleep(150); }
        SavePng(ShotRt(), Width, Height, Path.Combine(outDir, "vk-city-shadows.png"), flip: false);
        engine.Camera.Resolution /= 4;
        engine.Camera.Pitch = 62;

        engine.TerrainOptions.HillshadeStrength = shadeWas;
        engine.TerrainOptions.LightAzimuthDegrees = 315;
        engine.Gpu.RayTracedShadows = 0f;
    }

    // The two backends must still agree after dark, where the scene shader's night floor and
    // its lit windows live. Both are tied to the facade strength, so this runs with facades on.
    if (scene)
    {
        // Put back exactly where Configure left it. Everything above moves the camera — the
        // crawl test slides it a third of a pixel, the shadow test pulls out four times and
        // back — and the first version of this compared two different viewpoints and called the
        // 8.1% difference a shader divergence.
        engine.Camera.CenterX = manhattan.X;
        engine.Camera.CenterY = manhattan.Y;
        engine.Camera.Resolution = 0.5;
        engine.Camera.Pitch = 62;
        engine.Camera.Bearing = 25;
        // With facades on, so the lit windows and the brighter night floor — both tied to the
        // facade strength — are in the picture being compared rather than switched off.
        engine.Gpu.BuildingFacades = comparisonFacades;
        engine.Gpu.Reflections = comparisonFacades;
        engine.SetDaylightForTest(0f);
        // Settled until the picture stops moving. The shadow section above pulled the camera
        // out and back, so the tiles for this view have to come round again; thirty frames read
        // 8.1% different from OpenGL purely because they had not.
        var vkNight = new byte[Width * Height * 4];
        var nightPrev = new byte[Width * Height * 4];
        for (var attempt = 0; attempt < 50; attempt++)
        {
            for (var i = 0; i < 4; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
            device.Readback(vkNight);
            if (attempt > 0 && vkNight.AsSpan().SequenceEqual(nightPrev)) break;
            vkNight.CopyTo(nightPrev, 0);
            Thread.Sleep(40);
        }
        nightScene = vkNight;
        engine.SetDaylightForTest(null);
    }

    var pool = device.BufferPoolCounts;
    Console.WriteLine($"  buffer pool: {pool.Allocations} allocations, {pool.Reuses} reuses");
    engine.ShutdownGl();
}
// Destroying the device, here rather than when the using block at the top of the file ends.
// That is where the validation layer reports every object nobody freed, and reading the counts
// before it meant the one place leaks are named never reached them.
var errorsBeforeTeardown = context.ValidationErrors;
context.Dispose();
var leakErrors = context.ValidationErrors - errorsBeforeTeardown;
Console.WriteLine($"teardown: {leakErrors} validation error(s) while the device was destroyed");

Console.WriteLine(context.ValidationLayerMissing
    ? "validation: NOT RUN — VK_LAYER_KHRONOS_validation is not installed on this machine. "
      + "Install the Vulkan SDK to have the checks below actually mean something."
    : $"validation: {context.ValidationErrors} errors, {context.ValidationWarnings} warnings");
foreach (var m in context.ValidationMessages.Take(4)) Console.WriteLine("  " + m[..Math.Min(m.Length, 420)]);

if (!context.SupportsRayQuery)
    Console.WriteLine("  ray query is off on this device, so the shadow path was not exercised");

// ---- OpenGL, the oracle ----
Console.WriteLine();
Console.WriteLine("=== OpenGL ===");
var glPixels = new byte[Width * Height * 4];
{
    var options = Silk.NET.Windowing.WindowOptions.Default with
    {
        Size = new Silk.NET.Maths.Vector2D<int>(Width, Height),
        IsVisible = false,
        API = new Silk.NET.Windowing.GraphicsAPI(Silk.NET.Windowing.ContextAPI.OpenGL,
            Silk.NET.Windowing.ContextProfile.Core, Silk.NET.Windowing.ContextFlags.Default,
            new Silk.NET.Windowing.APIVersion(3, 3)),
        PreferredDepthBufferBits = 24,
    };
    using var window = Silk.NET.Windowing.Window.Create(options);
    window.Initialize();
    window.GLContext!.MakeCurrent();
    var gl = Silk.NET.OpenGL.GL.GetApi(window.GLContext);
    using var engine = new TileRidgeEngine();
    engine.InitializeGl(gl);
    Configure(engine);
    Settle(engine, Width, Height, 90);
    Console.WriteLine($"opengl frame: {engine.LastFrame}");
    glDrawn = engine.LastFrame.TilesDrawn;
    glSettled = engine.LastFrame.FrameMs;
    if (scene) Console.WriteLine($"  buildings {engine.BuildingTiles.BuildingCount} in {engine.BuildingTiles.ResidentTiles} tiles, markers {engine.Markers.Count}");
    if (movers)
    {
        Console.WriteLine($"  {engine.Scene?.CarCount} cars and {engine.Scene?.WalkerCount} on foot");
        SyncMovers(engine, Width, Height);
    }
    unsafe
    {
        gl.PixelStore(Silk.NET.OpenGL.PixelStoreParameter.PackAlignment, 1);
        fixed (byte* p = glPixels)
            gl.ReadPixels(0, 0, (uint)Width, (uint)Height, Silk.NET.OpenGL.PixelFormat.Rgba,
                Silk.NET.OpenGL.PixelType.UnsignedByte, p);
    }
    // The same frame after dark, to compare with Vulkan's. The scene shader's night floor is
    // the one place the two were allowed to drift.
    if (scene)
    {
        engine.SetDaylightForTest(0f);
        for (var i = 0; i < 30; i++) engine.RenderFrame(0, Width, Height, 1.0, 1 / 60.0);
        var raw = new byte[Width * Height * 4];
        unsafe
        {
            fixed (byte* p = raw)
                gl.ReadPixels(0, 0, (uint)Width, (uint)Height, Silk.NET.OpenGL.PixelFormat.Rgba,
                    Silk.NET.OpenGL.PixelType.UnsignedByte, p);
        }
        // GL reads bottom-up; the Vulkan readback is top-down.
        nightSceneGl = new byte[raw.Length];
        var rowBytes = Width * 4;
        for (var y = 0; y < Height; y++)
            Array.Copy(raw, (Height - 1 - y) * rowBytes, nightSceneGl, y * rowBytes, rowBytes);
        engine.SetDaylightForTest(null);
    }

    glPan = Pan(engine, Width, Height, 240);
    // GL reads bottom-up; the Vulkan readback is already top-down.
    SavePng(glPixels, Width, Height, Path.Combine(outDir, scene ? "gl-scene.png" : "gl.png"), flip: true);
}

// ---- compare ----
Console.WriteLine();
Console.WriteLine("=== Vulkan against OpenGL ===");
{
    var flipped = new byte[glPixels.Length];
    int stride = Width * 4;
    for (int y = 0; y < Height; y++) Array.Copy(glPixels, (Height - 1 - y) * stride, flipped, y * stride, stride);

    long sum = 0; long n = 0; int worst = 0; int worstX = 0, worstY = 0; long over8 = 0;
    for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            int i = (y * Width + x) * 4;
            for (int ch = 0; ch < 3; ch++)
            {
                int d = Math.Abs(vkPixels[i + ch] - flipped[i + ch]);
                sum += d; n++;
                if (d > worst) { worst = d; worstX = x; worstY = y; }
            }
            var dd = Math.Max(Math.Abs(vkPixels[i] - flipped[i]),
                     Math.Max(Math.Abs(vkPixels[i+1] - flipped[i+1]), Math.Abs(vkPixels[i+2] - flipped[i+2])));
            if (dd > 8) over8++;
        }
    meanDifference = (double)sum / n;
    overEightPercent = 100.0 * over8 / (Width * Height);
    Console.WriteLine($"  mean channel difference : {meanDifference:F3}");
    Console.WriteLine($"  worst pixel             : {worst} at ({worstX},{worstY})");
    Console.WriteLine($"  pixels differing by > 8 : {over8} of {Width * Height} ({100.0 * over8 / (Width * Height):F2}%)");

    // A difference image, amplified, so a structural mismatch is visible rather than averaged away.
    var diff = new byte[vkPixels.Length];
    for (int i = 0; i < vkPixels.Length; i += 4)
    {
        for (int ch = 0; ch < 3; ch++)
            diff[i + ch] = (byte)Math.Min(255, Math.Abs(vkPixels[i + ch] - flipped[i + ch]) * 8);
        diff[i + 3] = 255;
    }
    SavePng(diff, Width, Height, Path.Combine(outDir, scene ? "vk-gl-diff-scene.png" : "vk-gl-diff.png"), flip: false);
}

Console.WriteLine($"wrote the frames and their difference in {outDir}");

// ---- the checks ----
Console.WriteLine();
var failures = 0;
int Check(string what, bool ok, string detail)
{
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}  ({detail})");
    return ok ? 0 : 1;
}
// Said plainly rather than passed quietly: a validation check with no validation layer behind
// it is a check that cannot fail, which is worse than no check at all.
if (scene)
{
    failures += Check("facades put detail on a wall close up",
        facadesChangeTheWall, facadesChangeTheWall ? "the wall is no longer flat" : "nothing changed");
    failures += Check("facades do not shimmer once a window is smaller than a pixel",
        facadesFadeWithDistance,
        facadesFadeWithDistance
            ? "a distant wall is no more restless than a flat one"
            : "the pattern crawls when the camera moves a fraction of a pixel");
    failures += Check("windows light up at night, and not on the roofs",
        facadesLightUpAtNight, facadesLightUpAtNight ? "lit panes found" : "no lit windows");
    failures += Check("glass reflects something, so it brightens",
        reflectionsBrightenGlass,
        reflectionsBrightenGlass ? "panes catch the light" : "nothing brightened");
    failures += Check("and the reflection moves when what it reflects moves",
        reflectionsFollowTheSun,
        reflectionsFollowTheSun ? "crossing the sun over changes which glass catches it"
                                : "a flat tint: the picture does not follow the sun");
    failures += Check("glass reflects more at a grazing angle than face on",
        reflectionsVaryWithAngle,
        reflectionsVaryWithAngle ? "the strength varies with the angle, as Fresnel does"
                                 : "every pane reflects alike: the surface normal is inverted");
    failures += Check("reflections at zero leave the frame exactly as it was",
        reflectionsOffChangesNothing,
        reflectionsOffChangesNothing ? "bit for bit" : "the frame moved with the feature off");
    failures += Check("roofs are in sight from above and drawn by the facade shader",
        roofsAreInView, roofsAreInView ? "the picture changes when facades come on"
                                       : "nothing changed, so the check above measured nothing");
    failures += Check("no window light lands on a flat roof",
        roofsStayDark,
        roofsStayDark ? $"{warmerPixelsReported} lit pixels from straight above, a rounding error beside the tilted view"
                      : $"{warmerPixelsReported} lit pixels from straight above: roofs are glowing like walls");

    // Outside the ray-query gate on purpose: a device that cannot trace is the case where a
    // preset is most likely to ask for something and be refused, and TILERIDGE_VK_NO_RAYQUERY=1
    // is the only way to stand in front of one here.
    if (uploadsPerFrame > 0)
    {
        failures += Check("a still view fills in and then goes quiet, with uploads on the worker",
            stillViewCovered && stillViewIdled,
            stillViewCovered
                ? (stillViewIdled ? "fully covered, then idle" : "fully covered but still asking for frames")
                : "never reached full coverage");
        failures += Check("no tile is ever left undrawn for want of its texture",
            skippedTiles == 0,
            skippedTiles == 0 ? "every tile the engine chose was drawable"
                              : $"{skippedTiles} tile(s) had a handle this device did not know");
        Console.WriteLine($"  uploads inline {inlineFramePan:F2} ms a frame ({inlinePerTexture:F3} ms a texture),"
            + $" on the worker {queueFramePan:F2} ms ({queuePerTexture:F3} ms a texture)");
    }
    failures += Check("the capability record tells the truth about every feature",
        capabilityLies == 0,
        capabilityLies == 0 ? "what it claims is what asking gets" : $"{capabilityLies} feature(s) disagree");
    failures += Check("a preset asks this device for nothing it cannot give",
        presetRefusals == 0,
        presetRefusals == 0 ? "nothing was refused" : $"{presetRefusals} preset(s) were refused something");
    failures += Check("the balanced preset leaves ray tracing alone",
        !balancedTraces, !balancedTraces ? "shadows off" : "shadows were turned on by the balanced preset");

    if (context.SupportsRayQuery)
    {
        failures += Check("the quality preset reaches the ray tracing this device has",
            qualityTraces, qualityTraces ? "shadows on" : "shadows stayed off on a device that can trace");
        failures += Check("a preset turns on the facades this backend draws",
            presetDrawsFacades, presetDrawsFacades ? "facades on" : "facades stayed off on the backend that has them");
        failures += Check("the same city is standing with roofs on and off",
            roofSameCity, roofSameCity ? "building counts match" : "the city was still rebuilding when it was captured");
        failures += Check("pitched roofs change the shape of a street of houses",
            roofFraction > 0.02, $"{roofFraction:P1} of the frame changed");
        failures += Check("and cast ray-traced shadows without a validation message",
            roofShadowFraction > 0.01 && roofShadowsClean,
            roofShadowsClean ? $"{roofShadowFraction:P1} darkened, no messages" : "validation complained");
        failures += Check("colouring by what a building is for repaints a real part of the city",
            styleFraction > 0.03, $"{styleFraction:P1} of the frame changed");
        failures += Check("and gives it more than one colour, rather than one answer everywhere",
            styleColours >= 3, $"{styleColours} distinct shades");
        failures += Check("switching it off puts the city back as it was",
            styleReverts, styleReverts ? "identical again" : "the city stayed repainted");
        failures += Check("buildings cast ray-traced shadows on the ground",
            buildingsCastShadows, buildingsCastShadows ? "a real part of the street is in shade" : "nothing darkened");
        failures += Check("buildings are shadowed by the buildings next to them",
            buildingsReceiveShadows,
            buildingsReceiveShadows
                ? $"{receivedFraction:P1} of the building pixels darken"
                : $"only {receivedFraction:P1} of the building pixels darken: walls are not receiving");
        failures += Check("a sunlit wall does not shadow itself",
            sunlitWallsStayLit,
            sunlitWallsStayLit
                ? $"{noonSelfShadow:P1} darken with the sun overhead"
                : $"{noonSelfShadow:P1} darken with the sun overhead: the ray starts inside its own surface");
        if (nightScene is not null && nightSceneGl is not null)
    {
        long nightDiff = 0;
        for (var i = 0; i < nightScene.Length; i += 4)
            if (Math.Abs(nightScene[i] - nightSceneGl[i]) > 8) nightDiff++;
        var nightFraction = (double)nightDiff / (Width * Height);
        long nightSum = 0;
        for (var i = 0; i < nightScene.Length; i += 4)
            for (var c = 0; c < 3; c++) nightSum += Math.Abs(nightScene[i + c] - nightSceneGl[i + c]);
        var nightDiffImage = new byte[nightScene.Length];
        for (var i = 0; i < nightScene.Length; i += 4)
        {
            for (var c = 0; c < 3; c++)
                nightDiffImage[i + c] = (byte)Math.Min(255, Math.Abs(nightScene[i + c] - nightSceneGl[i + c]) * 12);
            nightDiffImage[i + 3] = 255;
        }
        SavePng(nightDiffImage, Width, Height, Path.Combine(outDir, "night-diff.png"), flip: false);
        SavePng(nightScene, Width, Height, Path.Combine(outDir, "night-vk.png"), flip: false);
        SavePng(nightSceneGl, Width, Height, Path.Combine(outDir, "night-gl.png"), flip: false);
        Console.WriteLine($"  the two backends after dark: {nightFraction:P2} of pixels differ,"
            + $" mean channel difference {(double)nightSum / (Width * Height * 3):F3} of 255");
        // 1.21% measured, against 13.72% when the pane hash was still built on sin() and the
        // two drivers disagreed about it. The residual is whole lit panes on a few buildings
        // in one part of the frame, not an edge effect, and it is not understood.
        failures += Check("the two backends agree after dark as well as by day",
            nightFraction < 0.02, $"{nightFraction:P2} of pixels differ at daylight 0");
    }

    failures += Check("shadows appear on a host that draws only when asked",
            shadowsArriveOnDemand,
            shadowsArriveOnDemand ? "the engine asked for the frames it needed" : "nothing happened without being kicked");
        failures += Check("building shadows move when the sun does",
            buildingShadowsFollowTheSun,
            buildingShadowsFollowTheSun
                ? "a good part of the shade moved with the sun"
                : "the shade barely depends on where the sun is");
    }
}

if (movers)
{
    failures += Check("the city's cars and people reach the Vulkan picture",
        moverPixelsPercent > 0.4,
        moverPixelsPercent < 0 ? "never measured"
            : $"{moverPixelsPercent:F2}% of the frame changes when the traffic is switched off");
}

failures += Check(context.ValidationLayerMissing
        ? "Vulkan draws the view (validation layer not installed, so nothing was validated)"
        : "Vulkan draws the view without a single validation message",
    context.ValidationErrors == 0 && context.ValidationWarnings == 0,
    $"{context.ValidationErrors} errors, {context.ValidationWarnings} warnings");
failures += Check("Vulkan draws every tile OpenGL draws",
    vkDrawn > 0 && vkDrawn == glDrawn, $"vulkan {vkDrawn}, opengl {glDrawn}");
// The threshold is what the two backends genuinely differ by: which side of an edge a pixel
// falls on. A flip, a winding error or a depth mistake would be orders of magnitude worse.
failures += Check("the two frames agree pixel for pixel, bar edge rounding",
    meanDifference < 1.5, $"mean channel difference {meanDifference:F3} of 255");
// Face-on, every tile sits between two mip levels and every label edge is razor sharp, so the
// one place the two backends genuinely differ shows up: OpenGL builds its mip chain with
// glGenerateMipmap and Vulkan with a chain of linear blits, and the drivers do not round them
// the same way. Measured at 3.2% of pixels, all of it label and contour edges, with a mean
// difference of 0.81 of 255 — invisible, but real. Clamping the Vulkan sampler to mip 0 makes
// the two frames bit-identical, which is how the cause was pinned down rather than guessed at.
// Tilted views filter that detail away and sit at 0.5%.
var structuralLimit = flat ? 5.0 : 3.0;
failures += Check("no part of the frame is structurally different",
    overEightPercent < structuralLimit,
    $"{overEightPercent:F2}% of pixels differ by more than 8"
    + (flat ? ", all of it mip-chain rounding on label edges" : ""));

Console.WriteLine();
Console.WriteLine("  frame time over a 240-frame travel pan, and settled:");
Console.WriteLine($"    vulkan  median {vkPan.Median,6:F2}  p99 {vkPan.P99,6:F2}  max {vkPan.Max,6:F2}  settled {vkSettled,6:F2}");
Console.WriteLine($"    opengl  median {glPan.Median,6:F2}  p99 {glPan.P99,6:F2}  max {glPan.Max,6:F2}  settled {glSettled,6:F2}");
Console.WriteLine("    (Vulkan's figure includes waiting for the previous frame's fence, which is");
Console.WriteLine("     the GPU catching up. OpenGL's does not: it queues and returns.)");

if (shadowedPercent >= 0)
{
    failures += Check("ray-traced shadows darken a meaningful part of a low-sun mountain view",
        shadowedPercent > 5.0, $"{shadowedPercent:F1}% of the frame");
    // 0.1%, because the fault it is there to catch reads 0.53% on this view and the fix reads
    // 0.00%. A looser bar passed both, which is to say it proved nothing; it was set by
    // guesswork first and by the two measurements afterwards.
    failures += Check("a mountain under an overhead sun does not shadow itself",
        overheadShadowPercent >= 0 && overheadShadowPercent < 0.1,
        $"{overheadShadowPercent:F2}% of the frame shaded with the sun 80 degrees up");
    failures += Check("the shadows move when the sun does, rather than merely darkening",
        shadowsMovedWithLight, shadowsMovedWithLight ? "more pixels changed sides than stayed" : "they did not move");
    failures += Check("the nightfall checks are actually looking at shadows",
        shadowsLiveInDuskSweep, shadowsLiveInDuskSweep ? "a real part of the view is in shadow" : "nothing was in shadow, so the check below proves nothing");
    failures += Check("nightfall never takes a pixel outside the range from full day to night",
        duskStaysInRange, duskStaysInRange ? "every reading stayed between its two ends" : "shading overshot part way down");
    failures += Check("at midnight the picture no longer depends on where the sun is",
        nightIsFlat, nightIsFlat ? "moving the sun under the horizon changes nothing" : "the ground is still lit from a direction after dark");
    failures += Check("panning with shadows on raises no validation error",
        shadowPanErrors == 0, $"{shadowPanErrors} errors while structures were rebuilt");
}

Console.WriteLine(failures == 0 ? "VULKAN MATCHES OPENGL" : $"{failures} CHECK(S) FAILED");
return failures == 0 ? 0 : 2;
