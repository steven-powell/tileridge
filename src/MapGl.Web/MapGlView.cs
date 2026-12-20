using System.Runtime.InteropServices.JavaScript;
using MapGl.Camera;
using MapGl.Tiles;

namespace MapGl.Web;

/// <summary>
/// The embeddable map: a canvas in a page, driven by the same engine the desktop uses.
///
/// A host page needs three things — a canvas, the published static files, and a call to
/// <see cref="CreateAsync"/>. Nothing here depends on Avalonia, so it drops into a Razor page,
/// an MVC view or a plain HTML file.
/// </summary>
public sealed partial class MapGlView : IDisposable
{
    private static MapGlView? _current;   // the page hosts one map; JS callbacks route to it

    private readonly MapGlEngine _engine;
    private (double X, double Y)? _lastDrag;
    private bool _pressed;
    private double _pointerTravel;
    private (double X, double Y)? _lastRightDrag;
    private bool _disposed;

    private MapGlView(MapGlEngine engine) => _engine = engine;

    public MapGlEngine Engine => _engine;
    public MapCamera Camera => _engine.Camera;

    /// <summary>Zoom change for one wheel notch, matching the desktop controls.</summary>
    public double ZoomPerNotch { get; set; } = 1.3;

    /// <summary>
    /// <summary>
    /// While this is on, dragging with the left button no longer pans: a click puts a point on
    /// the ground instead.
    /// </summary>
    public bool DrawMode { get; set; }

    /// <summary>Screen x, screen y, and where that is on the ground; null past the horizon.</summary>
    public event Action<double, double, Mapsui.MPoint?>? PointerOverGround;

    /// <summary>A click on the ground while <see cref="DrawMode"/> is on.</summary>
    public event Action<Mapsui.MPoint>? GroundClicked;

    /// How far the pointer may travel between press and release and still count as a click rather
    /// than a pan, in CSS pixels.
    /// </summary>
    public double ClickSlopPixels { get; set; } = 4;

    /// <summary>
    /// Attaches the map to a canvas. Returns null when the browser has no WebGL2, which is the
    /// one failure a host has to decide what to do about.
    /// </summary>
    public static async Task<MapGlView?> CreateAsync(string canvasId, string userAgent = Basemaps.DefaultUserAgent)
    {
        await JSHost.ImportAsync("mapgl-host", ModulePath.Of("mapgl-host.js"));

        var device = await WebGlDevice.CreateAsync(canvasId);
        if (device is null) return null;

        var engine = new MapGlEngine();
        engine.Initialize(device);

        // Browser defaults, which are not the desktop's.
        //
        // The cache has to be comfortably larger than the number of tiles a frame selects. When
        // it is not, every frame evicts tiles the next frame immediately wants again, and the
        // map sits there re-uploading textures forever: a full-window canvas selected 272 tiles
        // against a 256-texture cache and never stopped decoding, at 128 ms a frame.
        //
        // So the budget comes down first and the cache sits above it. Decoding is also far more
        // expensive here than on the desktop — about 8 ms per tile through Skia on the single
        // browser thread — so fewer tiles are uploaded per frame to keep the page responsive
        // while they stream in.
        engine.TileOptions.MaxTiles = 100;
        engine.TileOptions.MaxBudgetScale = 1.5;      // at most 150 tiles on a large canvas

        // How far the view reaches towards the horizon. Turning on the spot sweeps a disc of
        // this radius, and its area grows with the square of it, so pulling the far edge in from
        // six screen-heights to four cuts the tiles a full revolution touches by more than half.
        // The distance fade already dims that band, so little of it is visible to begin with.
        engine.TileOptions.MaxGroundDistanceFactor = 4.0;

        // Cache ceilings, in tiles. Each 256-pixel RGBA texture with its mipmaps is about 350 KB,
        // so these two together top out near 220 MB of GPU memory — generous for a browser tab
        // but not reckless. The desktop allows far more.
        //
        // A full turn on the spot sweeps roughly five screenfuls, which these ceilings do not
        // quite cover, so spinning a complete circle here may still reload a little at the end.
        // Panning and tilting, which is what people actually do, stays inside them.
        engine.TextureCacheSize = 640;
        engine.OverlayCacheSize = 448;
        engine.TextureCacheSweepFactor = 5.0;

        engine.MaxUploadsPerFrame = 3;
        engine.MaxTerrainBuildsPerFrame = 6;

        var view = new MapGlView(engine);
        _current = view;
        engine.InvalidateRequested += Invalidate;

        // Hand JavaScript real delegates, so a host page wires nothing up itself.
        Host.Attach(canvasId, OnFrame, OnPointer, OnWheel, OnKey);
        return view;
    }

    /// <summary>
    /// Convenience: the default sources, all keyless and all CORS-enabled.
    ///
    /// The imagery is Sentinel-2 cloudless 2016, which is CC BY 4.0 and carries no commercial
    /// restriction, rather than Esri's — whose terms are narrower and whose tiles may not be kept
    /// on disk. Esri's aerial is sharper; it is one call away if you want it. Labels are off by
    /// default because the only global labels layer available here is Esri's.
    ///
    /// Show <see cref="Basemaps.Sentinel2CloudlessAttribution"/> wherever this draws.
    /// </summary>
    public void UseDefaultSources(string userAgent = Basemaps.DefaultUserAgent, bool roads = false, bool terrain = true)
    {
        // In a browser the request goes through fetch, which forbids setting User-Agent; the
        // argument is kept so the same call compiles against the desktop sources.
        _engine.SetTileSource(Basemaps.Sentinel2Cloudless(userAgent));
        if (roads) _engine.SetOverlaySource(Basemaps.EsriWorldTransportation(userAgent));
        if (terrain) _engine.SetTerrainSource(Terrain.TerrainSource.AwsTerrarium(userAgent));
    }

    /// <summary>
    /// Fetches a district baked by tools/MapGl.BakeCity and shows it. The counts are smaller than
    /// the desktop's: every instance is re-uploaded each frame, and in the browser that upload
    /// crosses the interop boundary.
    /// </summary>
    public async Task<bool> LoadCityAsync(string url, int cars = 160, int walkers = 120)
    {
        try
        {
            // Relative URLs have to be made absolute here: a HttpClient inside WebAssembly has
            // no base address and rejects them before any request is made.
            var absolute = Uri.TryCreate(url, UriKind.Absolute, out var abs)
                ? abs
                : new Uri(new Uri(Host.BaseUri()), url);

            // The whole file is buffered first: the browser's response stream does not support
            // the synchronous reads the JSON parser makes, and fails with
            // net_http_synchronous_reads_not_supported part way through.
            using var http = new HttpClient();
            var bytes = await http.GetByteArrayAsync(absolute);
            using var stream = new MemoryStream(bytes, writable: false);
            _engine.Scene = Scene.CityScene.Load(stream, cars, walkers);
            Invalidate();
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"could not load the city from {url}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Whether the vehicles and pedestrians move and draw.</summary>
    public bool ShowMovers
    {
        get => _engine.ShowMovers;
        set { _engine.ShowMovers = value; Invalidate(); }
    }

    public void GoTo(double centerX, double centerY, double resolution, double pitch = 0)
    {
        Camera.CenterX = centerX;
        Camera.CenterY = centerY;
        Camera.Resolution = resolution;
        Camera.Pitch = Math.Clamp(pitch, 0, Camera.MaxPitch);
        Camera.Projection = pitch > 0 ? ProjectionMode.Perspective : ProjectionMode.Orthographic;
        Invalidate();
    }

    private static void Invalidate() => Host.Invalidate();

    // ---- callbacks from the page ------------------------------------------------

    private static void OnFrame(int pixelWidth, int pixelHeight, double deltaSeconds)
    {
        var v = _current;
        if (v is null || v._disposed) return;
        // Device pixel ratio is fetched rather than passed: marshalled callbacks take at most
        // three arguments, and one extra crossing per frame is nothing next to the draw.
        var stats = v._engine.RenderFrame(0, pixelWidth, pixelHeight, Host.DevicePixelRatio(), deltaSeconds);
        var b = v._engine.BaseLayer;
        var o = v._engine.OverlayLayer;
        Host.SetStatus($"{stats}  |  {stats.Phases}  |  queued {b.PendingDecoded}/{o.PendingDecoded}  " +
                       $"requested {b.RequestCount}/{o.RequestCount}");
    }

    /// <param name="packed">Phase in the low byte, button in the next — three arguments is the limit.</param>
    private static void OnPointer(int packed, double x, double y)
    {
        var v = _current;
        if (v is null || v._disposed) return;

        int phase = packed & 0xFF, button = (packed >> 8) & 0xFF;
        const int Down = 0, Move = 1, Up = 2;

        // Where the pointer is on the ground, for a page that wants to show it. Only when
        // something is listening: this runs on every move, and ray-marching the terrain for a
        // readout nobody asked for would be work for nothing on the browser's single thread.
        if (phase == Move && v.PointerOverGround is { } listener)
            listener(x, y, v._engine.ScreenToGround(x, y));

        switch (phase)
        {
            case Down when button == 0:
                v._lastDrag = (x, y);
                v._pressed = true;
                v._pointerTravel = 0;
                break;
            case Down when button == 2: v._lastRightDrag = (x, y); break;
            case Move when v._lastDrag is { } from:
                v._pointerTravel += Math.Sqrt((x - from.X) * (x - from.X) + (y - from.Y) * (y - from.Y));
                // Drawing takes the drag: panning while placing points would move the map out
                // from under the path being drawn.
                if (!v.DrawMode) v._engine.Drag(from, (x, y));
                v._lastDrag = (x, y);
                break;
            case Move when v._lastRightDrag is { } rfrom:
                // Right-drag tilts and rotates, as on the desktop.
                v._engine.SetPitch(v.Camera.Pitch + (rfrom.Y - y) * 0.25);
                v._engine.SetBearing(v.Camera.Bearing + (x - rfrom.X) * 0.3);
                v._lastRightDrag = (x, y);
                break;
            case Up:
                // A press that barely moved is a click, not the end of a pan.
                if (v._pressed && v._pointerTravel <= v.ClickSlopPixels)
                {
                    if (v.DrawMode)
                    {
                        if (v._engine.ScreenToGround(x, y) is { } ground) v.GroundClicked?.Invoke(ground);
                    }
                    else v._engine.ClickAt(x, y);
                }
                v._pressed = false;
                v._lastDrag = null;
                v._lastRightDrag = null;
                break;
        }
    }

    private static void OnWheel(double x, double y, double notches)
    {
        var v = _current;
        if (v is null || v._disposed) return;
        var clamped = Math.Clamp(notches, -10, 10);
        v._engine.ZoomAt(Math.Pow(v.ZoomPerNotch, clamped), x, y);
    }

    /// <summary>Returns true when the key was handled, so the page can stop the browser acting on it.</summary>
    private static bool OnKey(string key)
    {
        var v = _current;
        if (v is null || v._disposed) return false;
        switch (key)
        {
            case "2": v._engine.SetPerspective(MapPerspective.TopDown2D); return true;
            case "3": v._engine.SetPerspective(MapPerspective.Tilted45); return true;
            case "PageUp": v._engine.SetPitch(v.Camera.Pitch + 5); return true;
            case "PageDown": v._engine.SetPitch(v.Camera.Pitch - 5); return true;
            case "ArrowLeft": v._engine.SetBearing(v.Camera.Bearing - 5); return true;
            case "ArrowRight": v._engine.SetBearing(v.Camera.Bearing + 5); return true;
            case "t": case "T":
                v._engine.SetTerrainEnabled(!v._engine.TerrainOptions.Enabled); return true;
            case "h": case "H":
                v._engine.HillshadeStrength = v._engine.HillshadeStrength > 0 ? 0 : 0.7; return true;
            default: return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Host.Stop();
        _engine.ShutdownGl();
        _engine.Dispose();
        if (ReferenceEquals(_current, this)) _current = null;
    }
}

/// <summary>Calls out to mapgl-host.js.</summary>
internal static partial class Host
{
    [JSImport("attach", "mapgl-host")]
    internal static partial int Attach(string canvasId,
        [JSMarshalAs<JSType.Function<JSType.Number, JSType.Number, JSType.Number>>]
        Action<int, int, double> onFrame,
        [JSMarshalAs<JSType.Function<JSType.Number, JSType.Number, JSType.Number>>]
        Action<int, double, double> onPointer,
        [JSMarshalAs<JSType.Function<JSType.Number, JSType.Number, JSType.Number>>]
        Action<double, double, double> onWheel,
        [JSMarshalAs<JSType.Function<JSType.String, JSType.Boolean>>]
        Func<string, bool> onKey);

    [JSImport("devicePixelRatio", "mapgl-host")] internal static partial double DevicePixelRatio();
    [JSImport("baseUri", "mapgl-host")] internal static partial string BaseUri();
    [JSImport("invalidate", "mapgl-host")] internal static partial void Invalidate();
    [JSImport("stop", "mapgl-host")] internal static partial void Stop();
    [JSImport("setStatus", "mapgl-host")] internal static partial void SetStatus(string text);
}
