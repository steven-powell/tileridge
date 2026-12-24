using System.Diagnostics;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.Windowing;
using SkiaSharp;
using TileRidge;
using TileRidge.Camera;
using TileRidge.Geo;
using TileRidge.Gl;
using TileRidge.Interop;
using TileRidge.Render;
using TileRidge.Scene;
using TileRidge.Terrain;
using TileRidge.Tiles;
using TileRidge.Vulkan;

// Renders the map to a stream of frames that ffmpeg — or anything else — can turn into a video.
//
// Two rules hold the whole thing together.
//
// Frames go to standard output and every word of commentary to standard error. A single stray
// Console.WriteLine in the middle of a raw video stream is eight bytes of magenta across one
// scanline and an encoder that never says why.
//
// Nothing reads the clock. The sun, the traffic, the spin and the camera are all advanced by
// exactly one frame's worth of simulated time, so the same command run twice produces the same
// video, and a slow tile fetch changes how long the render takes rather than what is in it.

RenderOptions options;
try
{
    options = RenderOptions.Parse(args);
}
catch (RenderOptions.HelpRequested)
{
    Console.Error.WriteLine(RenderOptions.Usage);
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"TileRidge.Render: {ex.Message}");
    Console.Error.WriteLine();
    Console.Error.WriteLine(RenderOptions.Usage);
    return 2;
}

void Log(string message) => Console.Error.WriteLine($"[render] {message}");

string[]? firstPass = null;
string[]? coldPass = null;

// ---- the scene ---------------------------------------------------------------------------

IReadOnlyList<MapShape> shapes = [];
CameraTour? path = null;
if (options.PathFile is not null)
{
    if (!File.Exists(options.PathFile))
    {
        Console.Error.WriteLine($"TileRidge.Render: no such file: {options.PathFile}");
        return 2;
    }
    shapes = ShapeFile.Load(options.PathFile);
    try
    {
        path = options.AllLines
            ? CameraTour.AllLines(shapes, options.Seconds, options.Pitch, options.Resolution, options.Bearing)
            : CameraTour.Longest(shapes, options.Seconds, options.Pitch, options.Resolution, options.Bearing);
    }
    catch (ArgumentException ex)
    {
        Console.Error.WriteLine($"TileRidge.Render: {options.PathFile}: {ex.Message}");
        return 2;
    }
    if (path is null)
    {
        Console.Error.WriteLine($"TileRidge.Render: {options.PathFile} holds no line to fly along.");
        return 2;
    }
    var legs = path.LegCount == 1 ? "1 leg" : $"{path.LegCount} legs, cutting between them";
    Log($"{options.PathFile}: {shapes.Count} shapes; flying {legs}, {path.PointCount} points, "
      + $"{path.Length / MercatorElevation.UnitsPerMetre(path.At(0.5).Position.Y) / 1000:F1} km");

    // What each leg was understood to ask for, as numbers rather than as the words in the file.
    //
    // A tour file is written by hand and its camera directions live in a free-form properties
    // object, so a key that is misspelt, or spelt for a property that does not exist, is not an
    // error anywhere — it is simply a feature that does nothing. Printed like this, a leg that
    // was meant to tilt and does not shows up as a missing number before the render starts
    // rather than after it finishes.
    if (path.LegCount > 1 || !path.Legs[0].Directions.IsEmpty)
    {
        for (var i = 0; i < path.LegCount; i++)
        {
            var leg = path.Legs[i];
            var d = leg.Directions;
            var parts = new List<string> { $"{leg.Seconds:F1}s" };
            if (leg.Path is null) parts.Add("holding");
            if (d.Pitch is not null || d.PitchTo is not null)
                parts.Add(d.PitchTo is not null && d.PitchTo != d.Pitch
                    ? $"pitch {d.Pitch ?? options.Pitch:F0}->{d.PitchTo:F0}" : $"pitch {d.Pitch:F0}");
            if (d.MetresPerPixel is not null || d.MetresPerPixelTo is not null)
                parts.Add(d.MetresPerPixelTo is not null && d.MetresPerPixelTo != d.MetresPerPixel
                    ? $"{d.MetresPerPixel:F2}->{d.MetresPerPixelTo:F2} m/px" : $"{d.MetresPerPixel:F2} m/px");
            if (d.Bearing is not null) parts.Add($"bearing {d.Bearing:F0}");
            if (d.Spin != 0) parts.Add($"spin {d.Spin:F1}deg/s");
            if (d.Ease != Easing.Linear) parts.Add($"ease {d.Ease.ToString().ToLowerInvariant()}");
            if (d.Basemap is not null)
            {
                if (BasemapCatalog.Find(d.Basemap) is null)
                {
                    Console.Error.WriteLine(
                        $"TileRidge.Render: {options.PathFile}: leg {i + 1} asks for the '{d.Basemap}' "
                      + $"basemap, which is not one of: {BasemapCatalog.Keys}");
                    return 2;
                }
                parts.Add($"basemap {d.Basemap}");
            }
            if (d.Buildings is { } wants) parts.Add(wants ? "buildings on" : "buildings off");
            if (d.Weather is { } w) parts.Add(w == "none" ? "clear" : w);
            if (d.Title is not null && options.Titles) parts.Add($"title \"{d.Title}\" {d.TitleSeconds:F1}s");
            else if (d.Title is not null) parts.Add("title suppressed");
            Log($"  leg {i + 1}: {leg.Label ?? "(unnamed)"} - {string.Join(", ", parts)}");
        }
        if (Math.Abs(path.TotalSeconds - options.Seconds) > 0.05)
            Log($"  the legs' own lengths add up to {path.TotalSeconds:F1}s,"
              + $" so the video is that long rather than the {options.Seconds:F1}s of --seconds");
        if (path.Legs.Any(l => l.Directions.Title is not null) && options.Titles)
            Log($"  titles set in {TitleOverlay.FaceName}");
    }
}

// ---- the device ---------------------------------------------------------------------------
//
// Two backends, one engine, and one delegate that hands back a frame with its top row first.
//
// OpenGL goes through a hidden window because that is how Silk hands out a desktop context, and
// reads its pixels bottom row first. Vulkan needs no window, no surface and no swapchain at all:
// it renders into its own image and copies it back top row first, which is also why it is the
// one backend that still works on a machine whose compositor has stopped presenting anything.

IWindow? window = null;
GL? gl = null;
VulkanContext? vulkan = null;
VulkanGlDevice? vulkanDevice = null;
Action<byte[]> capture;

var engine = new TileRidgeEngine();

// One disposable for the whole teardown, in the order it has to happen, covering every way this
// program can return.
//
// ShutdownGl is the part that was missing. It releases the scene, the shapes, the pins, the tile
// textures and the elevation buffers through the device, and only then disposes the device
// itself — which is what the Avalonia control does and what this tool never did. Dispose alone
// calls Forget, which drops the handle maps without freeing anything, so the device's own
// objects were still alive when the context under them was destroyed. The driver tolerated it
// and the process exited zero, which is exactly what a validation layer is for.
using var backend = new ReleaseAtExit(() =>
{
    engine.ShutdownGl();
    engine.Dispose();
    vulkan?.Dispose();
    window?.Dispose();
});

try
{
    if (options.Backend == RenderBackend.Vulkan)
    {
        vulkan = VulkanContext.Create(null, null, validate: options.Validate);
        if (options.Validate && vulkan.ValidationLayerMissing)
            Log("the validation layer is not installed; carrying on without it");
        vulkanDevice = new VulkanGlDevice(vulkan, exportable: false);
        engine.Initialize(vulkanDevice);
        Log($"Vulkan: {vulkan.DeviceName}");
        Log($"  ray query {(vulkan.SupportsRayQuery ? "yes" : "no")}"
          + $", up to {vulkan.MaxSampleCount}x multisampling"
          + $", up to {vulkan.MaxAnisotropy:0.#}x anisotropy");
    }
    else
    {
        var windowOptions = WindowOptions.Default with
        {
            Size = new Vector2D<int>(options.Width, options.Height),
            IsVisible = false,
            Title = "TileRidge.Render",
            API = new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.Default, new APIVersion(3, 3)),
            PreferredDepthBufferBits = 24,
        };
        window = Window.Create(windowOptions);
        window.Initialize();
        if (window.GLContext is null) { Console.Error.WriteLine("TileRidge.Render: no OpenGL context"); return 3; }
        window.GLContext.MakeCurrent();
        gl = GL.GetApi(window.GLContext);
        engine.InitializeGl(gl);
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"TileRidge.Render: could not start the {options.Backend} backend: {ex.Message}");
    return 3;
}
Log($"caps: {engine.Capabilities}");

if (vulkanDevice is not null)
{
    var device = vulkanDevice;
    capture = buffer =>
    {
        // Already top row first, so no flip. Loud if the target does not match what was asked
        // for, rather than handing back the last frame again.
        if (device.Target.Width != options.Width || device.Target.Height != options.Height)
            throw new InvalidOperationException(
                $"the render target is {device.Target.Width}x{device.Target.Height}, not {options.Width}x{options.Height}");
        device.Readback(buffer);
    };
}
else
{
    var api = gl!;
    var bottomUp = new byte[options.Width * options.Height * 4];
    capture = buffer =>
    {
        ReadPixels(api, options.Width, options.Height, bottomUp);
        // OpenGL reads bottom row first; every consumer of a raw stream expects the top row first.
        FlipRows(bottomUp, buffer, options.Width, options.Height);
    };
}

// ---- the map ------------------------------------------------------------------------------

var choice = options.Choice;
engine.SetTileSource(CachedIf(choice.DiskCacheAllowed, choice.Make(options.UserAgent), choice.CacheExpiry));
if (options.Overlay)
{
    if (choice.MakeOverlay is null)
        Log($"the {choice.Key} basemap has no roads-and-labels overlay; carrying on without one");
    else
    {
        // The overlay's own licence, not the basemap's: Sentinel-2 may be cached and the only
        // lettering available over it is Esri's, which may not.
        engine.SetOverlaySource(CachedIf(choice.OverlayIsFree,
                                         choice.MakeOverlay(options.UserAgent), choice.CacheExpiry));
        engine.OverlayOpacity = (float)options.OverlayOpacity;
    }
}
engine.SetTerrainSource(TerrainSource.AwsTerrarium(options.UserAgent).WithDiskCache());
engine.SetTerrainEnabled(options.Terrain);
engine.TerrainOptions.Exaggeration = options.Exaggeration;
// The shading that suits this basemap unless a strength was given: photography already carries
// the sun's own shadows and double-darkens every slope if it is shaded again.
engine.HillshadeStrength = options.Hillshade ?? choice.Shade;
if (options.Light is { } light) engine.SetLight(light.Azimuth, light.Altitude);
engine.Camera.MaxPitch = 85;
engine.Camera.Projection = options.Orthographic ? ProjectionMode.Orthographic : ProjectionMode.Perspective;
engine.Camera.Pitch = options.Pitch;
engine.Camera.Resolution = options.Resolution;

engine.Gpu.Multisampling = options.Multisampling;
if (options.Anisotropy is { } aniso) engine.Gpu.Anisotropy = (float)aniso;
engine.Gpu.GpuTiming = options.GpuTiming;
engine.Gpu.BuildingFacades = (float)options.Facades;
// Glass reflects as hard as the samples have it unless the flag says otherwise. Left at the
// bare default a video of a glass city came out with no reflection in it at all, because
// nothing here had ever set this.
engine.Gpu.Reflections = (float)(options.Reflections ?? options.Facades * 0.7);
engine.Gpu.RayTracedShadows = (float)options.Shadows;

if (options.City is not null)
{
    var cityFile = ResolveCity(options.City);
    if (cityFile is null)
    {
        Console.Error.WriteLine($"TileRidge.Render: no such city: {options.City}");
        Console.Error.WriteLine($"  looked for a file, and for {options.City}.json under "
                              + Path.Combine(AppContext.BaseDirectory, "cities"));
        return 2;
    }
    engine.Scene = CityScene.TryLoad(cityFile);
    if (engine.Scene is null)
    {
        Console.Error.WriteLine($"TileRidge.Render: {cityFile} is not a baked city");
        return 2;
    }
    Log($"{Path.GetFileName(cityFile)}: {engine.Scene.CarCount} cars, {engine.Scene.WalkerCount} people");
    // The baked city is somewhere specific, and a video of it has to be pointed at it.
    if (path is null && options.At is null)
    {
        engine.Camera.CenterX = engine.Scene.Anchor.X;
        engine.Camera.CenterY = engine.Scene.Anchor.Y;
    }
}

if (options.Buildings)
{
    var source = BuildingSources.OpenFreeMapAsync(options.UserAgent).GetAwaiter().GetResult();
    if (source is null) Log("the building tile URL would not resolve; carrying on without them");
    else { engine.SetBuildingSource(source.WithDiskCache()); Log("streamed buildings on"); }
}
if (options.Trees > 0 && engine.BuildingTiles.HasSource)
{
    if (options.TreeModels is { } treeModelFolder)
    {
        var set = TileRidge.Scene.TreeModelSet.FromFiles(treeModelFolder, log: m => Log("  " + m));
        engine.Trees.Models = set;
        Log($"tree models: {set.Variants.Count} from {treeModelFolder}, {set.Slots} parts");
    }
    engine.Trees.Density = options.Trees;
    engine.Trees.Enabled = true;
    Log($"trees on at density {options.Trees:F2}");
}
engine.Traffic.Enabled = options.Traffic && engine.BuildingTiles.HasSource;

engine.Sky.Enabled = options.Sky;
engine.Sky.Haze = options.SkyHaze;

if (options.Weather is { } weatherKind && weatherKind != "none")
{
    engine.Weather.Kind = weatherKind == "snow" ? WeatherKind.Snow : WeatherKind.Rain;
    engine.Weather.Intensity = options.WeatherIntensity;
    Log($"weather: {engine.Weather}");
}

// ---- models the file asks to be stood on the map -------------------------------------------
if (shapes.Count > 0 && options.Models && options.PathFile is not null)
{
    try
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(options.PathFile)) ?? ".";
        var requests = ModelPlacements.Find(shapes, folder);
        if (requests.Count > 0)
        {
            Log($"models: {requests.Count} to stand on the map");
            engine.PlacedModels.AddRange(ModelPlacements.Load(requests, Log));
        }
    }
    catch (Exception ex) when (ex is FileNotFoundException or ArgumentException
                                  or NotSupportedException or InvalidDataException
                                  or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"TileRidge.Render: {ex.Message}");
        return 2;
    }
}

if (shapes.Count > 0)
{
    // Points become standing pins when asked, and flat discs otherwise. A pin is a different
    // draw path, and it is the one the samples' Markers checkbox turns on.
    //
    // --no-shapes silences the lines and polygons, not the pins. It means "do not draw the path
    // I am flying along", and somebody who asked for pins by name has not asked to lose them.
    var pinned = 0;
    foreach (var shape in shapes)
    {
        if (options.Markers && shape.Kind == ShapeKind.Point && shape.Points.Count > 0)
        {
            var p = shape.Points[0];
            engine.Markers.Add(new MapMarker(p.X, p.Y, shape.Id ?? $"pin{pinned}",
                                            (1f, 0.25f, 0.2f)));
            pinned++;
        }
        else if (options.Shapes) engine.Shapes.Add(shape);
    }
    if (options.Markers)
    {
        Log($"{pinned} of {shapes.Count} shapes drawn as standing pins");
        if (pinned == 0) Log("  --markers was given but the file holds no Point features");
    }
}

if (options.At is { } aim)
{
    var centre = GeoJson.ToMercator(aim.Lon, aim.Lat);
    engine.Camera.CenterX = centre.X;
    engine.Camera.CenterY = centre.Y;
}
else if (path is null && options.City is null)
{
    // No path and nowhere named: sit still, and let --spin be the only motion.
    engine.Camera.CenterX = 0;
    engine.Camera.CenterY = 6_000_000;
}

// Required wherever this draws, and a video carries none of it: the only place it can go is
// here, where whoever runs the render can read it and put it in their credits.
var credits = string.Join("  |  ", Attribution(
    engine, choice, options,
    path?.Legs.Select(l => l.Directions.Basemap).Where(b => b is not null).Select(b => b!)));
Log("attribution: " + credits);

// Mid-morning where the flight is, unless a time was given. See RenderOptions.LocalMorningAt.
var sunStart = options.SunStartGiven || path is null
    ? options.SunStart
    : options.LocalMorningAt(GeoJson.ToLonLat(path.At(0).Position.X, path.At(0).Position.Y).Lon);

if (options.Sun)
{
    Log($"sun starts at {sunStart:yyyy-MM-dd HH:mm} UTC, {options.SunSpeed:N0}x");
    engine.Sun.Enabled = true;
    engine.Sun.SetTime(sunStart);
    // The clock is driven by hand below, one frame at a time. Left to run on its own it would
    // follow the wall clock, and a render that takes four minutes would see four minutes of sun
    // however many frames came out of it.
    engine.Sun.TimeScale = 0;
}

// Whether the last frame drew without occluder geometry it wanted. Shadows are built a few
// structures a frame so that switching them on does not stall, which is right for a window and
// wrong for a recorder: a frame taken mid-backlog keeps its missing shadows forever, and how
// many frames that happens to depends on how fast the tiles arrived.
// True once a frame has drawn roads and labels over the basemap, for the rest of the run.
//
// A precaution rather than a fix, and said plainly because it was nearly written up as a fix.
// The overlay is a second quadtree fetched per drawn tile, so it is always behind the basemap,
// and a frame recorded before it arrives has no lettering on it at all. That turns out to be
// already covered: the engine folds the overlay layer's in-flight count into the frame's, so
// the existing wait caught it. Tried deliberately with a warm basemap and an overlay that is
// never cached to disk, the frame came out fully lettered with this condition taken out.
//
// It stays because it states the requirement instead of inheriting it from how one counter
// happens to be summed, and because the "lettered N/N" line it carries is worth having. It is
// remembered rather than simply required, because an overlay can be a regional service: NRCan's
// lettering stops at the Canadian border, and insisting on it outside would spend the whole
// settle budget on every frame of the video.
var overlayHasDrawn = false;

var vkShadows = vulkanDevice;
Func<bool> occludersPending = vkShadows is null
    ? static () => false
    : () => vkShadows.OccluderBuildsPending;

// ---- the frames --------------------------------------------------------------------------

// A tour whose legs name their own lengths is as long as they add up to, so the frame count
// comes from the tour rather than from --seconds. With no lengths named the tour is exactly as
// long as --seconds asked for, and this is the same number as before.
var frameCount = path is null
    ? options.FrameCount
    : Math.Max(1, (int)Math.Round(options.Fps * path.TotalSeconds));
var frameSeconds = 1.0 / options.Fps;

// ---- where the camera points --------------------------------------------------------------
//
// The bearing a given frame is drawn at, worked out from the frame number alone and never from
// what the last frame left behind.
//
// Both of the ways it can go wrong were in here. The spin used to be added to the camera's
// current bearing: with a path that is harmless, because the path overwrites the bearing every
// frame, but with nothing to overwrite it the offsets compound — frame n lands at the sum of
// every step before it, so the view accelerates through the video and a second pass starts
// wherever the first one stopped. And --bearing was only read inside the path branch, so a
// render pointed somewhere with --at ignored it altogether.
var startBearing = options.Bearing ?? engine.Camera.Bearing;
if (path is null) engine.Camera.Bearing = startBearing;

double BearingAt(int frame)
{
    var basis = path is null ? startBearing : StateAt(frame).BearingDegrees;
    return FlightBearing.At(frame, basis, options.SpinDegreesPerSecond, frameSeconds);
}

TourState StateAt(int frame) =>
    path!.StateAt(frameCount == 1 ? 0 : frame / (double)(frameCount - 1));

// Everything a frame's camera does, in one place, called by the warm-up and by the recording
// alike.
//
// The warm-up used to set only the centre and the heading. That was already enough to break a
// spin — the two warm passes of a self test differed on six frames of eight, because the warm-up
// was loading ground the recording never looked at — and a tour that changes its tilt or its
// scale from leg to leg makes it worse: the warm-up would load what a 55-degree view of a city
// needs and the recording would then ask for a near-vertical view of a glacier.
AltitudeProfile? altitude = null;
var basemapNow = options.Basemap;

// What a leg asks for that belongs to the map rather than to the camera.
//
// Applied when the flight reaches the leg, not when the file is read, and only when it differs
// from what is already set: swapping a tile source throws away every texture, and doing that on
// a frame that did not need it is a second of blank map for nothing.
void ApplyLegLook(LegDirections directions)
{
    // What falls over this leg, which a flight crossing the mountains needs to vary: snow
    // belongs over the alpine and not in the valley eight hundred metres below it.
    var wantWeather = directions.Weather ?? options.Weather;
    engine.Weather.Kind = wantWeather switch
    {
        "rain" => WeatherKind.Rain,
        "snow" => WeatherKind.Snow,
        _ => WeatherKind.None,
    };
    engine.Weather.Intensity = directions.WeatherIntensity ?? options.WeatherIntensity;

    var wantBuildings = directions.Buildings ?? options.Buildings;
    engine.BuildingTiles.Visible = wantBuildings;
    engine.Traffic.Enabled = options.Traffic && engine.BuildingTiles.HasSource && wantBuildings;

    var want = directions.Basemap ?? options.Basemap;
    if (string.Equals(want, basemapNow, StringComparison.OrdinalIgnoreCase)) return;
    if (BasemapCatalog.Find(want) is not { } next) return;

    engine.SetTileSource(CachedIf(next.DiskCacheAllowed, next.Make(options.UserAgent), next.CacheExpiry));
    if (options.Overlay && next.MakeOverlay is not null)
        engine.SetOverlaySource(CachedIf(next.OverlayIsFree,
                                         next.MakeOverlay(options.UserAgent), next.CacheExpiry));
    engine.HillshadeStrength = options.Hillshade ?? next.Shade;
    basemapNow = want;
}

void AimCamera(int frame)
{
    if (path is null) { engine.Camera.Bearing = BearingAt(frame); return; }
    var state = StateAt(frame);
    ApplyLegLook(path.Legs[state.LegIndex].Directions);
    engine.CameraTargetHeightMetres = altitude?.At(
        frameCount == 1 ? 0 : frame / (double)(frameCount - 1));
    engine.Camera.CenterX = state.Position.X;
    engine.Camera.CenterY = state.Position.Y;
    engine.Camera.Bearing = FlightBearing.At(
        frame, state.BearingDegrees, options.SpinDegreesPerSecond, frameSeconds);
    if (state.PitchDegrees is { } pitch) engine.Camera.Pitch = pitch;
    if (state.ResolutionUnits is { } resolution) engine.Camera.Resolution = resolution;
}

// One buffer, filled by whichever backend is running, top row first either way.
var frameBytes = new byte[options.Width * options.Height * 4];

// Two more for the dissolve at a cut: the frame before this one, and once a cut has been
// crossed, the last frame of the leg that was left.
byte[]? previousFrame = null;
byte[]? heldFrame = null;
var previousLeg = -1;
var heldLeg = -1;

ContactSheet? sheet = options.SheetPerLeg > 0 ? new ContactSheet() : null;
var sheetPath = options.Output == "-" ? "sheet.png" : options.Output;

var toStdout = sheet is null && options.Output == "-";
Stream? stdout = null;
if (sheet is not null)
{
    Log($"writing one sheet to {Path.GetFullPath(sheetPath)}");
}
else if (toStdout)
{
    stdout = Console.OpenStandardOutput();
    Log($"writing {frameCount} raw RGBA frames of {options.Width}x{options.Height} to standard output");
    Log($"  ffmpeg -f rawvideo -pixel_format rgba -video_size {options.Width}x{options.Height}"
      + $" -framerate {options.Fps} -i - -c:v libx264 -pix_fmt yuv420p out.mp4");
}
else
{
    Directory.CreateDirectory(options.Output);
    Log($"writing {frameCount} PNGs into {options.Output}");
}

// ---- the warm-up -------------------------------------------------------------------------
//
// Fly the path once, writing nothing, before recording it.
//
// A line draped on the terrain is built from the elevation that has arrived, and elevation only
// arrives for what the camera has looked at. Without this, the first seconds of a flight show a
// path draped on half-loaded ground and the rest of it draped properly — and worse, the result
// depends on how fast the tiles came, so the same command gives a different video each time.
// The self test below is what found that; it failed on frame zero.
// Whenever there is a path, not only when the path is being drawn. The warm-up loads the ground
// the flight passes over, which the camera needs whether or not a line is painted on it: with
// --no-shapes it was skipped, and the two warm passes of a self test then disagreed on every
// frame. Flying it costs a few seconds and buys a video that is the same every time.
void WarmUp(string why)
{
    if (path is null) return;
    var steps = Math.Min(32, Math.Max(8, frameCount / 4));
    Log($"warm-up: flying the path in {steps} steps {why}");
    for (var i = 0; i < steps; i++)
    {
        // The same frames the recording will take, sampled. Flying the path with its own
        // bearing while the recording spins means the warm-up never looks where the recording
        // looks, and the first pass loads that ground as it goes — which is exactly what the
        // self test caught: --spin alone made two warm passes differ on six frames of eight.
        var frame = (int)Math.Round(i * (frameCount - 1) / (double)Math.Max(steps - 1, 1));
        AimCamera(frame);
        Settle(engine, options, occludersPending);
    }
}

WarmUp("to load the ground under it");

// ---- the line the camera flies along ------------------------------------------------------
//
// Worked out once, here, from elevation the warm-up has already loaded, and then never
// recomputed. It has to be a function of how far through the flight we are and nothing else:
// built frame by frame as the recording went, it would depend on how much elevation had arrived
// by each frame, and two runs of the same command would not agree.
if (path is not null && options.SmoothAltitude && options.Terrain)
{
    AltitudeProfile.Demand SampleDemand(int leg, double u)
    {
        var state = path.StateAt(path.FractionOf(leg, u));
        // Put the camera where it will be, so its distance from the ground and the place its
        // eye sits — which on a tilted view is a long way behind the point it looks at — are
        // the ones the recording will actually use.
        engine.Camera.CenterX = state.Position.X;
        engine.Camera.CenterY = state.Position.Y;
        engine.Camera.Bearing = state.BearingDegrees;
        if (state.PitchDegrees is { } pitch) engine.Camera.Pitch = pitch;
        if (state.ResolutionUnits is { } resolution) engine.Camera.Resolution = resolution;

        var (eyeX, eyeY, _) = engine.Camera.Eye;
        var lookAt = engine.Terrain.SampleHeightMetres(state.Position.X, state.Position.Y) ?? 0;
        var underEye = engine.Terrain.SampleHeightMetres(eyeX, eyeY) ?? lookAt;
        var units = MercatorElevation.UnitsPerMetre(state.Position.Y) * options.Exaggeration;
        var above = engine.Camera.Distance * Math.Cos(engine.Camera.Pitch * Math.PI / 180) / units;
        return new AltitudeProfile.Demand(lookAt, underEye, above);
    }

    altitude = AltitudeProfile.Build(
        path, path.LegMetres(), SampleDemand,
        climbGradient: options.AltitudeClimb,
        smoothingMetres: options.AltitudeSmoothing,
        clearanceMetres: options.AltitudeClearance);

    Log($"altitude: a smoothed line with {options.AltitudeClearance:F0} m of clearance, "
      + $"rising at most {options.AltitudeClimb:F2} m a metre, smoothed over {options.AltitudeSmoothing:F0} m");
    for (var i = 0; i < path.LegCount; i++)
    {
        const int steps = 120;
        var onTheGround = new double[steps + 1];
        var flown = new double[steps + 1];
        for (var s = 0; s <= steps; s++)
        {
            var u = s / (double)steps;
            onTheGround[s] = AltitudeProfile.Lowest(SampleDemand(i, u), options.AltitudeClearance);
            flown[s] = altitude.At(path.FractionOf(i, u));
        }
        // How often the height stops rising and starts falling, or the other way about. That is
        // the complaint this answers: a camera on the ground goes up, down a little, up again,
        // and the whole view pumps with it.
        Log($"  leg {i + 1}: flown at {flown.Min():F0}-{flown.Max():F0} m over ground "
          + $"{onTheGround.Min():F0}-{onTheGround.Max():F0} m; "
          + $"the ground changes direction {Reversals(onTheGround)} times, the line {Reversals(flown)}");
    }

    static int Reversals(double[] values)
    {
        var count = 0; var sign = 0;
        for (var i = 1; i < values.Length; i++)
        {
            var step = values[i] - values[i - 1];
            if (Math.Abs(step) < 1e-6) continue;
            var now = Math.Sign(step);
            if (sign != 0 && now != sign) count++;
            sign = now;
        }
        return count;
    }

    // Flown again, because the first pass loaded the ground for a camera that was sitting on it
    // and the recording's camera is somewhere else.
    WarmUp("again, now that it knows what height to fly at");
}

// ---- which frames are being kept ----------------------------------------------------------
//
// The flight is always flown in full. Everything the camera does is worked out from the frame
// number, so the frames that are skipped cost nothing but the traffic's own clock, which is
// stepped on so that what is kept shows the cars where they would have been.
//
// Addressing by leg is the one that gets used. Composing a flight is a loop of aim, render,
// look, adjust, and re-rendering a whole tour to judge one place's framing is most of the cost.
HashSet<int>? keptFrames = null;
int[]? sheetFrames = null;

if (options.OnlyLeg is { } onlyLeg)
{
    if (path is null)
    {
        Console.Error.WriteLine("TileRidge.Render: --leg needs a --path to take legs from.");
        return 2;
    }
    if (onlyLeg < 1 || onlyLeg > path.LegCount)
    {
        Console.Error.WriteLine(
            $"TileRidge.Render: --leg {onlyLeg}: this flight has {path.LegCount} legs.");
        return 2;
    }
    var (first, last) = path.FrameRangeOf(onlyLeg - 1, frameCount);
    keptFrames = [.. Enumerable.Range(first, last - first + 1)];
    Log($"--leg {onlyLeg}: frames {first}-{last} of {frameCount}");
}

if (options.FromFrame is not null || options.ToFrame is not null)
{
    var first = Math.Clamp(options.FromFrame ?? 0, 0, frameCount - 1);
    var last = Math.Clamp(options.ToFrame ?? frameCount - 1, first, frameCount - 1);
    keptFrames = [.. Enumerable.Range(first, last - first + 1)];
    Log($"keeping frames {first}-{last} of {frameCount}");
}

if (options.SheetPerLeg > 0)
{
    // A sheet of whatever is already being kept, so --leg 9 --sheet 3 is three frames of that
    // leg rather than three of each of thirteen.
    var only = keptFrames;
    var legs = path?.LegCount ?? 1;
    var picks = new List<int>();
    for (var leg = 0; leg < legs; leg++)
        for (var i = 0; i < options.SheetPerLeg; i++)
        {
            // Just inside each end rather than on it: the first and last frames of a leg are
            // the least representative ones, and on a tour the very last is a different place.
            var u = options.SheetPerLeg == 1 ? 0.5 : 0.04 + 0.92 * i / (options.SheetPerLeg - 1);
            var fraction = path is null ? u : path.FractionOf(leg, u);
            picks.Add((int)Math.Round(fraction * (frameCount - 1)));
        }
    if (only is not null)
    {
        picks.RemoveAll(f => !only.Contains(f));
        // A leg narrower than the spacing can lose every pick; keep its ends rather than nothing.
        if (picks.Count == 0) picks.AddRange([only.Min(), only.Max()]);
    }
    sheetFrames = [.. picks.Distinct().Order()];
    keptFrames = [.. sheetFrames];
    Log($"sheet: {sheetFrames.Length} frames, {options.SheetPerLeg} of each of {legs} legs");
}

// What a kept frame is, and is not, the same as.
//
// Everything the camera does comes from the frame number, so a frame drawn on its own is the
// frame a full render would have drawn — measured, byte for byte, over a leg of the Canada tour.
// Streamed traffic is the exception: its cars live on whichever roads were resident when the
// scene was last built, and the flight rebuilds it several times on the way, so skipping the
// frames in between puts them somewhere else. Measured over Toronto: 7 frames of 13 differ, by
// 293 pixels of 57,600 and a mean of 0.1 of 255 — the cars, and nothing else.
if (keptFrames is not null && (options.Traffic || options.City is not null))
    Log("  note: streamed traffic will not be where a full render would put it; "
      + "everything else will be");

// ---- what the card could actually do -----------------------------------------------------
//
// Every backend reports a feature it could not provide, with a reason, rather than quietly
// ignoring it. Interactively that report is on screen beside the switch. Here it would scroll
// past on standard error, so a render asked for shadows and given none would be four hundred
// frames of wasted work and a video that looks like the feature does nothing.
//
// After a settle, not after a frame. Ray-traced shadows have nothing to trace against until
// terrain has arrived and been built into acceleration structures, so one frame in they
// truthfully report "off: no occluders built yet" — which is a statement about the second that
// has passed, not about the card. Checked a frame in, every shadowed render stopped.

Settle(engine, options, occludersPending);
{
    var disappointed = engine.GpuFeatures.Features.Where(f => f.Disappointed).ToList();
    foreach (var feature in engine.GpuFeatures.Features.Where(f => f.IsOn || f.Disappointed))
        Log($"  {feature}");
    if (disappointed.Count > 0 && !options.BestEffort)
    {
        Console.Error.WriteLine("TileRidge.Render: the graphics card could not do what was asked:");
        foreach (var feature in disappointed) Console.Error.WriteLine($"  {feature}");
        Console.Error.WriteLine("  pass --best-effort to render anyway.");
        return 4;
    }
}

var clock = Stopwatch.StartNew();
long settledFrames = 0, impatientFrames = 0;

// For --selftest: a hash per frame, so two runs can be compared without holding a video in
// memory. The whole frame goes in, so a single pixel out of place shows.
var hashes = new List<string>(frameCount);
var pass = options.SelfTest ? 1 : 0;

while (true)
{
// Every pass opens from the same view, drawn and thrown away.
//
// Frame zero does not follow nothing: it follows the warm-up on the first pass and the last
// frame of the pass before on the others, and those are different places. Streaming takes a
// few frames to catch up with a jump that big, which is why two warm passes of a short render
// used to disagree on exactly their first three frames and agree on everything after — and why
// the disagreement went away as soon as the render was long enough for the cache to converge
// before the pass ended. Settling here, where the recording is about to start, makes the state
// the first real frame is drawn from the same every time.
for (var i = 0; i < 4; i++)
{
    AimCamera(0);
    Settle(engine, options, occludersPending);
    engine.RenderFrame(0, options.Width, options.Height, 1.0, 0);
}

for (var frame = 0; frame < frameCount; frame++)
{
    if (keptFrames is not null && !keptFrames.Contains(frame))
    {
        // Not kept, so not drawn — but the traffic's own clock is stepped on, because what is
        // kept has to show the cars where a full render would have put them.
        engine.Scene?.Advance(frameSeconds);
        engine.Traffic.Scene?.Advance(frameSeconds);
        continue;
    }

    AimCamera(frame);
    if (options.Sun)
        engine.Sun.SetTime(sunStart + TimeSpan.FromSeconds(frame * frameSeconds * options.SunSpeed));

    // Settling draws as many frames as it takes for the tiles to arrive, and that number
    // depends on the network. Simulated time must not advance through any of them, or the
    // traffic runs several times too fast and at a speed that depends on the connection. One
    // step of exactly one frame, taken once the view has settled.
    var settled = Settle(engine, options, occludersPending);
    engine.RenderFrame(0, options.Width, options.Height, 1.0, frameSeconds);
    if (settled) settledFrames++; else impatientFrames++;

    capture(frameBytes);

    // Everything that happens to a frame after the card hands it back, in the order it has to
    // happen: the dissolve mixes two pictures, the credits and the title are written on top of
    // whatever came out of that, and all of it is done before anything reads the frame — the
    // hash a self test takes, the raw stream and the PNGs all see the same pixels. Drawing any
    // of it later would letter the video and not the self test, which is the one place a mistake
    // in it would be caught.
    if (path is not null)
    {
        var state = StateAt(frame);

        if (state.LegIndex != previousLeg && previousFrame is not null)
        {
            // A cut: the frame before this one was the last of the leg being left.
            heldFrame = previousFrame;
            heldLeg = previousLeg;
            previousFrame = null;
        }

        if (options.Crossfade > 0 && heldFrame is not null && heldLeg != state.LegIndex)
        {
            var amount = 1 - state.SecondsIntoLeg / options.Crossfade;
            if (amount > 0) TitleOverlay.Dissolve(frameBytes, heldFrame, amount);
        }

        previousFrame ??= new byte[frameBytes.Length];
        frameBytes.CopyTo(previousFrame, 0);
        previousLeg = state.LegIndex;

        if (options.Credits) TitleOverlay.DrawCredits(frameBytes, options.Width, options.Height, credits);
        if (options.Titles)
            TitleOverlay.Draw(frameBytes, options.Width, options.Height,
                              state.Title, state.TitleOpacity, state.TitleSize);
    }
    else if (options.Credits)
    {
        TitleOverlay.DrawCredits(frameBytes, options.Width, options.Height, credits);
    }

    if (options.SelfTest)
    {
        hashes.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(frameBytes))[..16]);
    }
    else if (sheet is not null) sheet.Add(frameBytes, options.Width, options.Height, $"frame {frame}");
    else if (stdout is not null) stdout.Write(frameBytes, 0, frameBytes.Length);
    else SavePng(frameBytes, options.Width, options.Height,
                 Path.Combine(options.Output, $"frame{frame:D5}.png"));

    if (frame % options.Fps == 0 || frame == frameCount - 1)
    {
        // How many of the drawn tiles carry lettering, which the frame line does not say: the
        // count beside "ov" is textures held, and a cache full of overlay tiles that are not
        // being composited looks exactly the same from there.
        var lettered = engine.HasOverlay
            ? $"  lettered {engine.LastFrame.TilesWithOverlay}/{engine.LastFrame.TilesSelected}" : "";
        Log($"frame {frame + 1}/{frameCount}  {engine.LastFrame}{lettered}  {clock.Elapsed.TotalSeconds:F1}s elapsed");
    }
}

    if (!options.SelfTest) break;
    if (pass < 3)
    {
        // Three passes, and the comparison is between the last two.
        //
        // The first pass starts with an empty cache, and what it draws genuinely depends on how
        // much elevation had arrived by each frame: a terrain mesh is replaced the moment a
        // finer elevation tile lands, and a line draped on the ground is built from whatever had
        // landed under it. Measured here, the first and second passes differ on six frames of
        // eight. That is streaming, not a clock being read, and it is why a flight worth keeping
        // is worth rendering twice.
        //
        // What must hold is that two passes over the same warm cache are identical to the byte.
        // If anything in the renderer read the wall clock — the sun, the traffic, the spin, the
        // camera — passes two and three would differ, because they take different amounts of
        // time.
        if (pass == 1) coldPass = hashes.ToArray();
        else
        {
            if (coldPass is not null)
            {
                var coldDifferences = 0;
                for (var i = 0; i < Math.Min(coldPass.Length, hashes.Count); i++)
                    if (coldPass[i] != hashes[i]) coldDifferences++;
                Log($"  pass 1 (cold) against pass 2 (warm): {coldDifferences} of {hashes.Count} frames differ");
            }
            firstPass = hashes.ToArray();
        }
        hashes.Clear();
        if (options.Sun) engine.Sun.SetTime(sunStart);
        // The streamed traffic has to be rebuilt, not merely rewound: its scene is made from
        // whichever roads were resident when it was last built, and the flight rebuilds it
        // several times on the way.
        engine.Traffic.Invalidate();
        engine.Traffic.Scene?.ResetMovers();
        engine.Scene?.ResetMovers();
        // And the dissolve forgets what it was holding, or the second pass opens by mixing in
        // the last frame of the first — which a single render, the thing being tested, does not.
        previousFrame = null; heldFrame = null; previousLeg = -1; heldLeg = -1;
        pass++;
        Log($"pass {pass} of 3");
        continue;
    }
    break;
}

if (options.SelfTest)
{
    var same = firstPass is not null && firstPass.Length == hashes.Count;
    var firstDifference = -1;
    var differing = 0;
    var differingFrames = new List<int>();
    if (same)
    {
        for (var i = 0; i < hashes.Count; i++)
            if (firstPass![i] != hashes[i])
            {
                if (firstDifference < 0) firstDifference = i;
                differing++;
                if (differingFrames.Count < 12) differingFrames.Add(i);
            }
        same = differing == 0;
    }
    if (!same && firstDifference >= 0)
        Log($"  {differing} of {hashes.Count} frames differ: "
          + string.Join(", ", differingFrames) + (differing > differingFrames.Count ? ", ..." : ""));

    var moved = hashes.Count > 1 && hashes[0] != hashes[^1];
    Log($"self test: {hashes.Count} frames");
    Log($"  two warm passes identical: {(same ? "yes" : $"NO, first differing frame {firstDifference}")}");
    Log($"  the view actually moves: {(moved ? "yes" : "NO, the first and last frames are the same")}");
    if (!same || !moved)
    {
        Console.Error.WriteLine("TileRidge.Render: SELF TEST FAILED");
        return Finish(1);
    }
    Console.Error.WriteLine("TileRidge.Render: self test passed");
    return Finish(0);
}

if (sheet is not null)
{
    if (sheet.Save(sheetPath)) Log($"sheet: {sheet.Count} frames in {Path.GetFullPath(sheetPath)}");
    else Console.Error.WriteLine("TileRidge.Render: no frames were kept, so no sheet was written.");
    sheet.Dispose();
}

stdout?.Flush();
stdout?.Dispose();
Log($"done: {frameCount} frames in {clock.Elapsed.TotalSeconds:F1}s"
  + $" ({settledFrames} settled, {impatientFrames} drawn before their tiles had all arrived)");
return Finish(0);

/// <summary>
/// Reports whatever the Vulkan validation layer said, and fails the run if it found errors.
///
/// Without this `--validate` only means "load the layer": its messages go to the debug callback
/// and nowhere a caller can see, so a render that broke every rule in the specification still
/// exited zero. A video that comes out looking right on this driver and wrong on another is the
/// thing the layer exists to catch, and it can only catch it if somebody reads it.
/// </summary>
int Finish(int code)
{
    // The teardown first, and that ordering is the whole point. Destroying the device is where
    // the validation layer reports objects that were never freed, so counting its messages
    // before the teardown runs is counting them before the interesting part has happened —
    // which is what this did, and what made an earlier "zero either way" comparison of the two
    // teardown orders worthless. ReleaseAtExit is idempotent, so the `using` that follows every
    // other way out of this program is harmless after it.
    backend.Dispose();

    if (vulkan is null || !options.Validate) return code;
    foreach (var message in vulkan.ValidationMessages.Take(40))
        Console.Error.WriteLine($"[validation] {message}");
    if (vulkan.ValidationMessages.Count > 40)
        Console.Error.WriteLine($"[validation] ... and {vulkan.ValidationMessages.Count - 40} more");
    Log($"validation: {vulkan.ValidationErrors} errors, {vulkan.ValidationWarnings} warnings");
    return vulkan.ValidationErrors > 0 ? 5 : code;
}

// ---- helpers -----------------------------------------------------------------------------

// Renders until the tiles for this frame have all arrived, or the patience runs out.
//
// Every render frame is advanced by the same simulated step whatever happens here, so waiting
// for tiles changes how long the render takes and never what the video shows.
bool Settle(TileRidgeEngine engine, RenderOptions options, Func<bool> occludersPending)
{
    var clock = Stopwatch.StartNew();
    var quiet = 0;
    var lastHeightVersion = -1L;
    var lastOverlayCount = -1;
    while (clock.Elapsed.TotalSeconds < options.SettleSeconds)
    {
        // Zero delta: nothing that moves may move while this is waiting.
        var s = engine.RenderFrame(0, options.Width, options.Height, 1.0, 0);
        // Elevation arriving bumps this. A terrain mesh built from a coarse tile is replaced the
        // moment a finer one lands, so a frame drawn while the version is still moving shows
        // whatever had arrived by then — which is a question about the network, not about the
        // flight. Waiting for it to hold still is what makes two runs agree.
        var heightVersion = engine.Terrain.Version;
        if (heightVersion != lastHeightVersion) { lastHeightVersion = heightVersion; quiet = 0; continue; }
        // The same argument for the overlay: it arrives tile by tile like everything else, and
        // a frame drawn while the count is still climbing shows part of the lettering.
        if (engine.HasOverlay)
        {
            if (s.TilesWithOverlay > 0) overlayHasDrawn = true;
            if (s.TilesWithOverlay != lastOverlayCount)
            {
                lastOverlayCount = s.TilesWithOverlay;
                quiet = 0;
                continue;
            }
        }
        // Everything, not only the imagery. A first pass that drew before the elevation landed
        // put a draped line a few metres from where the second pass put it, and the self test
        // found the two runs differing on frame zero.
        if (s.TilesInFlight == 0 && s.TilesUploaded == 0 && s.TilesSelected > 0
            && s.TilesDrawn >= s.TilesSelected
            && !engine.BuildingTiles.WorkRemaining
            && engine.Terrain.InFlight == 0
            && engine.Shapes.GroundFullyResolved
            // Only when there is terrain to mesh. With --no-terrain the ground is one flat
            // plane and no tile ever gets a mesh, so this could never be satisfied: every frame
            // of a flat render spent the whole settle budget and was then drawn anyway.
            && (!engine.TerrainOptions.Enabled || engine.TerrainMeshCount >= s.TilesSelected)
            // Ray-traced shadows: the structures this frame wanted and did not get.
            && !occludersPending()
            && (!engine.HasOverlay || !overlayHasDrawn || s.TilesWithOverlay > 0))
        {
            if (++quiet > 3) return true;
        }
        else quiet = 0;
        Thread.Sleep(4);
    }

    // Which condition ran out of patience, rather than only that one did. "Drawn before its
    // tiles had arrived" says nothing about whether the network was slow or the renderer is
    // waiting for something that will never happen, and those want opposite responses.
    var last = engine.LastFrame;
    var waitingFor = new List<string>();
    if (last.TilesInFlight > 0) waitingFor.Add($"{last.TilesInFlight} tiles in flight");
    if (last.TilesUploaded > 0) waitingFor.Add($"{last.TilesUploaded} tiles still uploading");
    if (last.TilesSelected == 0) waitingFor.Add("no tiles selected at all");
    if (last.TilesDrawn < last.TilesSelected)
        waitingFor.Add($"{last.TilesDrawn} of {last.TilesSelected} tiles drawn");
    if (engine.BuildingTiles.WorkRemaining) waitingFor.Add("building tiles");
    if (engine.Terrain.InFlight > 0) waitingFor.Add($"{engine.Terrain.InFlight} elevation tiles in flight");
    if (!engine.Shapes.GroundFullyResolved) waitingFor.Add("the ground under the drawn shapes");
    if (engine.TerrainOptions.Enabled && engine.TerrainMeshCount < last.TilesSelected)
        waitingFor.Add($"{engine.TerrainMeshCount} terrain meshes for {last.TilesSelected} tiles");
    if (occludersPending()) waitingFor.Add("shadow occluders");
    if (engine.HasOverlay && overlayHasDrawn && last.TilesWithOverlay == 0)
        waitingFor.Add("the roads and labels overlay");
    if (waitingFor.Count > 0)
        Console.Error.WriteLine($"[render] still waiting for {string.Join(", ", waitingFor)}"
                              + $" after {options.SettleSeconds:0.#}s");
    return false;
}

static unsafe void ReadPixels(GL gl, int width, int height, byte[] into)
{
    gl.PixelStore(PixelStoreParameter.PackAlignment, 1);
    fixed (byte* p = into)
        gl.ReadPixels(0, 0, (uint)width, (uint)height, PixelFormat.Rgba, PixelType.UnsignedByte, p);
}

static void FlipRows(byte[] source, byte[] into, int width, int height)
{
    var stride = width * 4;
    for (var y = 0; y < height; y++)
        Array.Copy(source, (height - 1 - y) * stride, into, y * stride, stride);
}

static void SavePng(byte[] rgba, int width, int height, string path)
{
    var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
    var handle = System.Runtime.InteropServices.GCHandle.Alloc(rgba, System.Runtime.InteropServices.GCHandleType.Pinned);
    try
    {
        using var bitmap = new SKBitmap();
        bitmap.InstallPixels(info, handle.AddrOfPinnedObject(), width * 4);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 95);
        using var file = File.Create(path);
        data.SaveTo(file);
    }
    finally { handle.Free(); }
}

/// <summary>
/// Wraps a source in the disk cache, where its terms of use allow it.
///
/// The Esri services reserve caching, so nothing they serve is written to disk; every other
/// source in the catalogue may be. Which is which is settled in the catalogue rather than here,
/// because this used to be a separate judgement in each of five places.
/// </summary>
static ITileByteSource CachedIf(bool allowed, ITileByteSource source, TimeSpan? expiry) =>
    allowed ? source.WithDiskCache(expiry: expiry) : source;

/// <summary>A baked city: a path as given, or a name under the <c>cities</c> folder beside this.</summary>
static string? ResolveCity(string nameOrPath)
{
    if (File.Exists(nameOrPath)) return nameOrPath;
    var beside = Path.Combine(AppContext.BaseDirectory, "cities",
                              Path.HasExtension(nameOrPath) ? nameOrPath : nameOrPath + ".json");
    return File.Exists(beside) ? beside : null;
}

/// <summary>
/// Everything that has to be credited for this render.
///
/// A video carries no attribution of its own, and nothing downstream of a raw frame stream can
/// add any, so the only place it can go is standard error where whoever runs the render sees it.
/// </summary>
static List<string> Attribution(
    TileRidgeEngine engine, BasemapChoice choice, RenderOptions options,
    IEnumerable<string>? alsoUsed = null)
{
    var parts = new List<string> { choice.Attribution };
    // Every basemap any leg asks for, not only the one the command line named: a tour that draws
    // one place on OpenStreetMap owes OpenStreetMap a credit whatever the rest of it is on.
    foreach (var key in alsoUsed ?? [])
        if (BasemapCatalog.Find(key) is { } other && !parts.Contains(other.Attribution))
            parts.Add(other.Attribution);
    if (options.Overlay && choice.MakeOverlay is not null
        && choice.OverlayAttribution.Length > 0
        && choice.OverlayAttribution != choice.Attribution)
        parts.Add(choice.OverlayAttribution);
    if (options.Terrain) parts.Add("Elevation: AWS Terrain Tiles");
    // Required whenever the streamed buildings are on screen: the footprints are
    // OpenStreetMap's, under ODbL, served by OpenFreeMap.
    if (engine.BuildingTiles.HasSource) parts.Add(BuildingSources.OpenFreeMapAttribution);
    // A baked district is OpenStreetMap's too, under the same licence.
    else if (engine.Scene is not null) parts.Add(TileRidge.Scene.OverpassCity.Attribution);
    // Whatever the tree models ask for. Most free model packs are CC BY, which wants the author
    // named wherever the work is shown — and a frame with a thousand of their trees in it is
    // the work being shown. Taken from each file's own asset.copyright.
    if (engine.Trees.Enabled && engine.Trees.Models.Attribution is { } treeCredit
        && !parts.Contains(treeCredit))
        parts.Add("Trees: " + treeCredit);
    return parts;
}

/// <summary>Runs an action when the scope ends, so declaration order decides teardown order.</summary>
sealed class ReleaseAtExit(Action release) : IDisposable
{
    private bool _released;

    /// <summary>Runs the action once, however many times this is called.</summary>
    public void Dispose()
    {
        if (_released) return;
        _released = true;
        release();
    }
}
