using System.Diagnostics;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.Windowing;
using SkiaSharp;
using MapGl;
using MapGl.Camera;
using MapGl.Geo;
using MapGl.Interop;
using MapGl.Render;
using MapGl.Scene;
using MapGl.Terrain;
using MapGl.Tiles;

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
    Console.Error.WriteLine($"MapGl.Render: {ex.Message}");
    Console.Error.WriteLine();
    Console.Error.WriteLine(RenderOptions.Usage);
    return 2;
}

void Log(string message) => Console.Error.WriteLine($"[render] {message}");

string[]? firstPass = null;
string[]? coldPass = null;

// ---- the scene ---------------------------------------------------------------------------

IReadOnlyList<MapShape> shapes = [];
CameraPath? path = null;
if (options.PathFile is not null)
{
    if (!File.Exists(options.PathFile))
    {
        Console.Error.WriteLine($"MapGl.Render: no such file: {options.PathFile}");
        return 2;
    }
    shapes = ShapeFile.Load(options.PathFile);
    path = CameraPath.FromShapes(shapes);
    if (path is null)
    {
        Console.Error.WriteLine($"MapGl.Render: {options.PathFile} holds no line to fly along.");
        return 2;
    }
    Log($"{options.PathFile}: {shapes.Count} shapes; flying {path.PointCount} points, "
      + $"{path.Length / MercatorElevation.UnitsPerMetre(path.At(0.5).Position.Y) / 1000:F1} km");
}

var windowOptions = WindowOptions.Default with
{
    Size = new Vector2D<int>(options.Width, options.Height),
    IsVisible = false,
    Title = "MapGl.Render",
    API = new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.Default, new APIVersion(3, 3)),
    PreferredDepthBufferBits = 24,
};

using var window = Window.Create(windowOptions);
window.Initialize();
if (window.GLContext is null) { Console.Error.WriteLine("MapGl.Render: no OpenGL context"); return 3; }
window.GLContext.MakeCurrent();
var gl = GL.GetApi(window.GLContext);

using var engine = new MapGlEngine();
engine.InitializeGl(gl);
Log($"GL: {engine.Capabilities}");

engine.SetTileSource(Basemap(options.Basemap, options.UserAgent).WithDiskCache());
engine.SetTerrainSource(TerrainSource.AwsTerrarium(options.UserAgent).WithDiskCache());
engine.SetTerrainEnabled(options.Terrain);
engine.TerrainOptions.Exaggeration = options.Exaggeration;
engine.Camera.MaxPitch = 85;
engine.Camera.Projection = ProjectionMode.Perspective;
engine.Camera.Pitch = options.Pitch;
engine.Camera.Resolution = options.Resolution;

if (options.Buildings)
{
    var source = BuildingSources.OpenFreeMapAsync(options.UserAgent).GetAwaiter().GetResult();
    if (source is null) Log("the building tile URL would not resolve; carrying on without them");
    else { engine.SetBuildingSource(source.WithDiskCache()); Log("streamed buildings on"); }
}
engine.Traffic.Enabled = options.Traffic && engine.BuildingTiles.HasSource;

if (options.Shapes && shapes.Count > 0) engine.Shapes.AddRange(shapes);

if (path is null)
{
    // No path: sit still, and let --spin be the only motion.
    engine.Camera.CenterX = 0;
    engine.Camera.CenterY = 6_000_000;
}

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

// ---- the frames --------------------------------------------------------------------------

var frameCount = options.FrameCount;
var frameSeconds = 1.0 / options.Fps;
var pixels = new byte[options.Width * options.Height * 4];
var flipped = new byte[pixels.Length];

var toStdout = options.Output == "-";
Stream? stdout = null;
if (toStdout)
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
if (path is not null && options.Shapes && shapes.Count > 0)
{
    var steps = Math.Min(32, Math.Max(8, frameCount / 4));
    Log($"warm-up: flying the path once in {steps} steps to load the ground under it");
    for (var i = 0; i < steps; i++)
    {
        // The same frames the recording will take, sampled. Flying the path with its own
        // bearing while the recording spins means the warm-up never looks where the recording
        // looks, and the first pass loads that ground as it goes — which is exactly what the
        // self test caught: --spin alone made two warm passes differ on six frames of eight.
        var frame = (int)Math.Round(i * (frameCount - 1) / (double)Math.Max(steps - 1, 1));
        var (position, bearing) = path.At(frameCount == 1 ? 0 : frame / (double)(frameCount - 1));
        engine.Camera.CenterX = position.X;
        engine.Camera.CenterY = position.Y;
        engine.Camera.Bearing = options.Bearing ?? bearing;
        if (options.SpinDegreesPerSecond != 0)
            engine.Camera.Bearing = (engine.Camera.Bearing
                                   + options.SpinDegreesPerSecond * frameSeconds * frame) % 360;
        Settle(engine, options);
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
for (var frame = 0; frame < frameCount; frame++)
{
    var t = frameCount == 1 ? 0 : frame / (double)(frameCount - 1);

    if (path is not null)
    {
        var (position, bearing) = path.At(t);
        engine.Camera.CenterX = position.X;
        engine.Camera.CenterY = position.Y;
        engine.Camera.Bearing = options.Bearing ?? bearing;
    }
    // Added to whatever the path asked for, not to the previous frame's bearing: the path
    // overwrites the bearing every frame, so accumulating onto it gave a constant offset and
    // no spin at all.
    if (options.SpinDegreesPerSecond != 0)
        engine.Camera.Bearing = (engine.Camera.Bearing
                               + options.SpinDegreesPerSecond * frameSeconds * frame) % 360;
    if (options.Sun)
        engine.Sun.SetTime(sunStart + TimeSpan.FromSeconds(frame * frameSeconds * options.SunSpeed));

    // Settling draws as many frames as it takes for the tiles to arrive, and that number
    // depends on the network. Simulated time must not advance through any of them, or the
    // traffic runs several times too fast and at a speed that depends on the connection. One
    // step of exactly one frame, taken once the view has settled.
    var settled = Settle(engine, options);
    engine.RenderFrame(0, options.Width, options.Height, 1.0, frameSeconds);
    if (settled) settledFrames++; else impatientFrames++;

    ReadPixels(gl, options.Width, options.Height, pixels);
    // OpenGL reads bottom row first; every consumer of a raw stream expects the top row first.
    FlipRows(pixels, flipped, options.Width, options.Height);

    if (options.SelfTest)
    {
        hashes.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(flipped))[..16]);
    }
    else if (stdout is not null) stdout.Write(flipped, 0, flipped.Length);
    else SavePng(flipped, options.Width, options.Height,
                 Path.Combine(options.Output, $"frame{frame:D5}.png"));

    if (frame % options.Fps == 0 || frame == frameCount - 1)
        Log($"frame {frame + 1}/{frameCount}  {engine.LastFrame}  {clock.Elapsed.TotalSeconds:F1}s elapsed");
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
    if (same)
    {
        for (var i = 0; i < hashes.Count; i++)
            if (firstPass![i] != hashes[i])
            {
                if (firstDifference < 0) firstDifference = i;
                differing++;
            }
        same = differing == 0;
    }
    if (!same && firstDifference >= 0)
        Log($"  {differing} of {hashes.Count} frames differ, from frame {firstDifference}");

    var moved = hashes.Count > 1 && hashes[0] != hashes[^1];
    Log($"self test: {hashes.Count} frames");
    Log($"  two warm passes identical: {(same ? "yes" : $"NO, first differing frame {firstDifference}")}");
    Log($"  the view actually moves: {(moved ? "yes" : "NO, the first and last frames are the same")}");
    if (!same || !moved)
    {
        Console.Error.WriteLine("MapGl.Render: SELF TEST FAILED");
        return 1;
    }
    Console.Error.WriteLine("MapGl.Render: self test passed");
    return 0;
}

stdout?.Flush();
stdout?.Dispose();
Log($"done: {frameCount} frames in {clock.Elapsed.TotalSeconds:F1}s"
  + $" ({settledFrames} settled, {impatientFrames} drawn before their tiles had all arrived)");
return 0;

// ---- helpers -----------------------------------------------------------------------------

// Renders until the tiles for this frame have all arrived, or the patience runs out.
//
// Every render frame is advanced by the same simulated step whatever happens here, so waiting
// for tiles changes how long the render takes and never what the video shows.
static bool Settle(MapGlEngine engine, RenderOptions options)
{
    var clock = Stopwatch.StartNew();
    var quiet = 0;
    var lastHeightVersion = -1L;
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
        // Everything, not only the imagery. A first pass that drew before the elevation landed
        // put a draped line a few metres from where the second pass put it, and the self test
        // found the two runs differing on frame zero.
        if (s.TilesInFlight == 0 && s.TilesUploaded == 0 && s.TilesSelected > 0
            && s.TilesDrawn >= s.TilesSelected
            && !engine.BuildingTiles.WorkRemaining
            && engine.Terrain.InFlight == 0
            && engine.Shapes.GroundFullyResolved
            && engine.TerrainMeshCount >= s.TilesSelected)
        {
            if (++quiet > 3) return true;
        }
        else quiet = 0;
        Thread.Sleep(4);
    }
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

static ITileByteSource Basemap(string name, string userAgent) => name.ToLowerInvariant() switch
{
    "osm" => MapsuiInterop.OpenStreetMapSource(userAgent),
    "topo" => Basemaps.UsgsTopo(userAgent),
    "canada" => Basemaps.CanadaBaseMap(userAgent),
    "usgs" => Basemaps.UsgsImagery(userAgent),
    _ => Basemaps.Sentinel2Cloudless(userAgent),
};
