using BruTile;
using Mapsui;
using Silk.NET.OpenGL;
using TileRidge.Camera;
using TileRidge.Data;
using TileRidge.Gl;
using TileRidge.Rendering;
using TileRidge.ModelFiles;
using TileRidge.Scene;
using TileRidge.Terrain;
using TileRidge.Sun;
using TileRidge.Tiles;

namespace TileRidge;

/// <summary>Per-frame numbers, useful for an on-screen overlay and for tests.</summary>
public readonly record struct FrameStats(
    int TilesSelected, int TilesDrawn, int TilesUploaded, int TilesInFlight, int TexturesCached, double FrameMs,
    int OverlayTexturesCached = 0, int TilesWithOverlay = 0, FramePhases Phases = default,
    int SceneInstancesDrawn = 0, int MarkersDrawn = 0, double? GpuMs = null,
    int VectorTexturesCached = 0, int TilesWithVector = 0)
{
    public override string ToString()
    {
        var overlay = OverlayTexturesCached > 0 ? $" ov {OverlayTexturesCached}" : "";
        var vector = VectorTexturesCached > 0 ? $" vec {VectorTexturesCached}" : "";
        var scene = SceneInstancesDrawn > 0 ? $" obj {SceneInstancesDrawn}" : "";
        var pins = MarkersDrawn > 0 ? $" pin {MarkersDrawn}" : "";
        // Every other number here is CPU time. The GPU figure is shown separately, and only when
        // it was actually measured, so the two are never mistaken for each other.
        var gpu = GpuMs is { } g ? $" gpu {g:F1}ms" : "";
        return $"sel {TilesSelected} drawn {TilesDrawn} up {TilesUploaded} fly {TilesInFlight} tex {TexturesCached}{overlay}{vector}{scene}{pins} {FrameMs:F1}ms{gpu}";
    }
}

/// <summary>
/// Where a frame's time went. Worth having separately from the total: on the desktop a frame is
/// dominated by drawing, and in the browser it is not, so "the map is slow" has different answers
/// on each and guessing between them wastes effort.
/// </summary>
public readonly record struct FramePhases(
    double SelectMs, double UploadMs, double TerrainMs, double RequestMs, double BuildMs, double DrawMs,
    double SceneMs = 0)
{
    public override string ToString() =>
        $"select {SelectMs:F1} upload {UploadMs:F1} terrain {TerrainMs:F1} request {RequestMs:F1} " +
        $"build {BuildMs:F1} draw {DrawMs:F1} scene {SceneMs:F1}";
}

/// <summary>
/// The host-agnostic map engine: camera, tile selection, loading and GL drawing.
/// Avalonia and WPF controls are thin shells over this, so the rendering behaviour is identical
/// on both and can be exercised without a UI.
/// </summary>
public sealed class TileRidgeEngine : IDisposable
{
    private IGlDevice? _device;
    private TileHeightBuffers? _heights;
    private TerrainGrid? _grid;
    private double _groundHeightMetres;
    private bool _hasGroundHeight;
    private bool _terrainActive;

    private readonly List<SceneDrawRecord> _moverDraws = new();
    private readonly List<SceneDrawRecord> _buildingDraws = new();
    private readonly List<SceneDrawRecord> _roadDraws = new();
    private readonly List<SceneInstance> _markerInstances = new();
    private readonly List<SceneDrawRecord> _markerDraws = new();
    private uint _pinMesh, _pinBuffer;
    /// <summary>One mesh per part of the set in use; see <see cref="TreeModelSet.Parts"/>.</summary>
    private uint[]? _treeMeshes;
    private bool _treeMeshesStale;
    private readonly List<SceneDrawRecord> _treeDraws = [];
    private readonly List<BuildingTileLayer.TreeTile> _treeTiles = [];
    private readonly Dictionary<ModelPart, uint> _modelMeshes = [];
    private readonly Dictionary<ModelPart, uint> _modelBuffers = [];
    private readonly Dictionary<ModelPart, List<SceneInstance>> _modelBatches = [];
    private readonly List<SceneDrawRecord> _modelDraws = [];
    private bool _modelGroundStale;
    private bool _markerGroundStale = true;
    private int _depthBits = -1;
    private float? _appliedSeaLevelClamp;
    private bool _seaLevelClampInitialised;
    private readonly RasterLayer _base;
    private readonly RasterLayer _overlay;
    private readonly RasterLayer _vector;
    private readonly RasterLayer _night;
    private readonly RasterLayer _data;
    private MapDataLayer? _activeData;
    private int _dataGeneration = -1;
    private int _dataVersion = -1;
    private IReadOnlyList<SelectedTile> _selected = [];
    private SelectionKey _selectionKey;
    private bool _hasSelection;
    private bool _disposed;
    private bool _heightClearPending;

    public MapCamera Camera { get; } = new();
    public CameraAnimator Animator { get; } = new();
    public TileSelectionOptions TileOptions { get; } = new();

    /// <summary>Terrain settings. Setting a terrain source turns <see cref="TerrainOptions.Enabled"/> on.</summary>
    public TerrainOptions TerrainOptions { get; } = new();

    private readonly TerrainProvider _terrainProvider;

    /// <summary>Elevation data, when a terrain source has been set.</summary>
    public TerrainProvider Terrain => _terrainProvider;

    /// <summary>Whether a sky is drawn behind the map, and what the air is like. Off by default.</summary>
    public SkyOptions Sky { get; } = new();

    /// <summary>Whether the ground curves onto a globe when the camera pulls back. Off by default.</summary>
    public GlobeOptions Globe { get; } = new();

    private TileRidge.Geo.MapBody _body = TileRidge.Geo.MapBody.Earth;

    /// <summary>
    /// Which world this is a map of. The earth unless you say otherwise.
    ///
    /// <para>It changes one thing: what a metre means. The map space is the same size for every
    /// body, so a tile pyramid, a camera and a globe carry over unchanged - see
    /// <see cref="TileRidge.Geo.MapBody"/> - and what a smaller world needs is more of its own
    /// metres to the map unit. Set it before loading a planetary basemap, or a scale bar, a
    /// camera height and any elevation will be read in earth metres.</para>
    ///
    /// <para>Setting it does not change the tile source, and nothing checks that the two agree:
    /// the body is a property of the <i>map</i>, and which imagery is painted on it is a
    /// separate question. <c>TileRidge.Planets</c> sets both together.</para>
    /// </summary>
    public TileRidge.Geo.MapBody Body
    {
        get => _body;
        set
        {
            var body = value ?? TileRidge.Geo.MapBody.Earth;
            if (ReferenceEquals(body, _body)) return;
            _body = body;
            Camera.Orbit(body);
            InvalidateRequested?.Invoke();
        }
    }

    /// <summary>
    /// Fields of data drawn over the map: weather, or anything else with a value everywhere.
    ///
    /// <para>Register as many as you like and show one. See <see cref="DataLayerCollection"/>
    /// for why one, and <see cref="MapDataLayer"/> for the two ways to build them.</para>
    /// </summary>
    public DataLayerCollection DataLayers { get; } = new();

    /// <summary>
    /// Whether the last frame actually drew a sky. Not the same as <c>Sky.Enabled</c>: the pass
    /// stands down in orthographic and at zero tilt, where there is no horizon to put one above.
    /// </summary>
    public bool SkyDrawn { get; private set; }

    /// <summary>
    /// Where the eye is, in the space a scene vertex is drawn in: map units from the render
    /// origin, which is the point the camera is centred on.
    ///
    /// Worked out here rather than in each pass, because a reflection computed against the
    /// wrong eye looks plausible and is wrong, which is the hardest kind of fault to see.
    /// </summary>
    private (float X, float Y, float Z) EyeInSceneSpace()
    {
        var (ex, ey, ez) = Camera.Eye;
        return ((float)(ex - Camera.CenterX), (float)(ey - Camera.CenterY), (float)ez);
    }

    /// <summary>Background colour, shown where no tile covers the view (sky, world edge).</summary>
    public (float R, float G, float B, float A) BackgroundColor { get; set; } = (0.09f, 0.11f, 0.14f, 1f);

    /// <summary>
    /// Ceiling on the basemap texture cache, in tiles.
    ///
    /// The cache actually used is sized from the tile budget — see
    /// <see cref="TextureCacheSweepFactor"/> — and capped here, so a small window does not hold
    /// textures it will never want while a large one still gets enough.
    /// </summary>
    public int TextureCacheSize { get; set; } = 1024;

    /// <summary>
    /// How many basemap tiles the cache is actually holding room for, as of the last frame.
    ///
    /// The outcome rather than the setting: it is the smaller of what a full turn of this
    /// viewport needs and the ceiling in force, and the ceiling itself moves when
    /// <see cref="GpuOptions.SizeCachesFromVideoMemory"/> is on.
    /// </summary>
    public int BaseLayerCapacity => _base.Capacity;

    /// <summary>
    /// How many screenfuls of tiles to keep, as a multiple of the per-frame budget.
    ///
    /// Turning on the spot is the demanding case: the camera sweeps a disc while a single frame
    /// only ever shows a wedge of it. Measured over a full revolution with terrain and roads on,
    /// the view touched 612 distinct tiles against a budget of about 130 a frame — a little under
    /// five screenfuls. A cache smaller than that evicts exactly the tiles the next part of the
    /// turn is about to ask for, so the map reloads itself forever.
    /// </summary>
    public double TextureCacheSweepFactor { get; set; } = 5.0;

    /// <summary>
    /// Texture cache size for the overlay, in tiles. Smaller than the basemap's by default:
    /// an overlay is mostly transparent and a second full-size cache doubles GPU memory for little
    /// benefit.
    /// </summary>
    public int OverlayCacheSize { get; set; } = 768;

    /// <summary>
    /// Drawn alpha of the overlay, 0..1. Fades roads out without unloading them: this is a
    /// draw-time uniform, so changing it never refetches a tile.
    /// </summary>
    public float OverlayOpacity
    {
        get => _overlay.Opacity;
        set
        {
            var v = Math.Clamp(value, 0f, 1f);
            if (Math.Abs(v - _overlay.Opacity) < 1e-6f) return;
            _overlay.Opacity = v;
            // Both hosts draw on demand, so without this the new opacity would not appear until
            // something else happened to request a frame.
            InvalidateRequested?.Invoke();
        }
    }

    /// <summary>True when an overlay source is set.</summary>
    public bool HasOverlay => _overlay.HasSource;

    /// <summary>
    /// Texture cache size for the Mapsui vector layer, in tiles. Smaller again than the overlay's:
    /// every one of these tiles costs a Skia render rather than a fetch, so far fewer are asked for.
    /// </summary>
    public int VectorCacheSize { get; set; } = 256;

    /// <summary>Drawn alpha of the Mapsui vector layer, 0..1, on the same terms as the overlay.</summary>
    public float VectorOpacity
    {
        get => _vector.Opacity;
        set
        {
            var v = Math.Clamp(value, 0f, 1f);
            if (Math.Abs(v - _vector.Opacity) < 1e-6f) return;
            _vector.Opacity = v;
            InvalidateRequested?.Invoke();
        }
    }

    /// <summary>True when a Mapsui vector source is set.</summary>
    public bool HasVectorLayer => _vector.HasSource;

    /// <summary>Cap on texture uploads per frame, so an arrival burst cannot stall a frame.</summary>
    public int MaxUploadsPerFrame { get; set; } = 8;

    public GlCapabilities? Capabilities => _device?.Capabilities;

    /// <summary>
    /// Textures handed to the backend whose pixels have not reached the card yet. Zero on a
    /// backend that uploads inline.
    ///
    /// Worth asking before taking a picture: a view can look settled — every tile selected is
    /// drawn, because one whose upload is still in flight goes on borrowing its coarser
    /// ancestor — while the picture is still about to change.
    /// </summary>
    public int TextureUploadsPending => _device?.TextureUploadsPending ?? 0;

    /// <summary>The backend in use: Silk.NET on the desktop, WebGL in the browser.</summary>
    public IGlDevice? Device => _device;

    /// <summary>The tiles chosen for the last frame, nearest first.</summary>
    public IReadOnlyList<SelectedTile> SelectedTiles => _selected;

    /// <summary>Tiles that currently have a built terrain mesh. Compare with tiles selected.</summary>
    public int TerrainMeshCount => _heights?.Count ?? 0;

    /// <summary>Depth bits of the host's framebuffer, probed on the first frame. 0 means no depth buffer.</summary>
    public int DepthBits => _depthBits;
    public FrameStats LastFrame { get; private set; }
    public bool IsInitialized => _device is not null;

    /// <summary>Raised when something off-thread (a loaded tile) means the view should be redrawn.</summary>
    public event Action? InvalidateRequested;

    /// <summary>
    /// A district of buildings with traffic in it, or null. Set it before the first frame, or
    /// from the render thread: the meshes are uploaded on the GL thread like everything else.
    /// </summary>
    public CityScene? Scene
    {
        get => _scene;
        set
        {
            _scene = value;
            // The district borrows the engine's roof rule rather than owning one, so the switch
            // that puts roofs on the streamed world puts them on a fetched district too.
            if (value is not null) value.Roofs = BuildingTiles.Roofs;
        }
    }
    private CityScene? _scene;

    /// <summary>
    /// Cars and people on the roads that come with the streamed buildings, anywhere in the world.
    ///
    /// Switching it on also switches on reading the roads out of each vector tile, which is not
    /// free; see <see cref="BuildingTileLayer.KeepStreets"/>. It needs a building source set, and
    /// it replaces <see cref="Scene"/> while it is running, so the baked district and this are
    /// one or the other rather than both.
    /// </summary>
    public StreetTraffic Traffic { get; } = new();

    /// <summary>
    /// The pins on the map. Add to this and the next frame draws them; use
    /// <see cref="MarkerAt"/> to turn a click into one.
    /// </summary>
    public MarkerLayer Markers { get; } = new();

    /// <summary>
    /// Models read from files, standing on the map at a real size.
    ///
    /// Not the same thing as the streamed buildings, which are extruded footprints with no shape
    /// above their outline, nor as the markers, which are sized in pixels to stay legible. A
    /// model here is a thing in the world and gets bigger as you fly towards it.
    /// </summary>
    public ModelLayer PlacedModels { get; } = new();

    /// <summary>
    /// Meshes drawn many times over, for a caller that keeps its own positions: crowds, traffic,
    /// a radar picture. Empty until something is added to it.
    /// </summary>
    public InstanceLayer Instances { get; } = new();

    /// <summary>
    /// Lines, rings, circles and rectangles a consumer of the library draws on the map. Empty
    /// until something is put in it, and it costs nothing while it is empty.
    /// </summary>
    public ShapeLayer Shapes { get; } = new();

    /// <summary>
    /// 3D buildings streamed as vector tiles, so they exist wherever the source has data rather
    /// than only in the one baked district. Null source until <see cref="SetBuildingSource"/>.
    /// </summary>
    public BuildingTileLayer BuildingTiles { get; }

    /// <summary>Whether the vehicles and pedestrians move and draw. Buildings stay either way.</summary>
    public bool ShowMovers { get; set; } = true;

    /// <summary>
    /// Height in metres over which a wall darkens towards its foot, which is what stops a district
    /// of flat extrusions reading as cut cardboard. Zero switches it off.
    ///
    /// Four metres is about one storey, which is the scale at which the effect reads as shading
    /// rather than as a gradient painted up the side of a building.
    /// </summary>
    public double BuildingBaseShadeMetres { get; set; } = 4.0;

    /// <summary>
    /// Below this many pixels a car is not worth drawing. It also stops a zoomed-out page from
    /// requesting a frame for ever to animate traffic nobody can see, and keeps distant models
    /// out of a 16-bit depth buffer where they would z-fight with the ground.
    /// </summary>
    public double MinModelPixels { get; set; } = 1.5;

    private readonly List<SceneDrawRecord> _sceneDraws = new();

    /// <summary>Raised once the GL context is up, carrying what the driver actually reported.</summary>
    public event Action<GlCapabilities>? Initialized;

    /// <summary>Raised when a click lands on a marker. Hosts raise this through <see cref="MarkerAt"/>.</summary>
    public event Action<MapMarker>? MarkerClicked;

    /// <summary>
    /// Raised once a frame, after it is drawn, whenever the view has moved since the last time
    /// it was raised.
    ///
    /// Every way the camera can move ends up here: a drag, the wheel, an animation part way
    /// through, a window resize, a bounds clamp, and a caller setting
    /// <see cref="MapCamera.CenterX"/> by hand. That is why it is a frame-by-frame comparison
    /// rather than a notification on each method - there is no single door the camera moves
    /// through, and an application keeping its own drawing in step needs to hear about all of
    /// them or none.
    ///
    /// Sub-pixel movement does not raise it; see <see cref="CameraView.DiffersFrom"/>.
    /// </summary>
    public event Action<CameraView>? ViewChanged;

    private CameraView _lastRaisedView;
    private bool _viewRaised;

    /// <summary>Where the camera is now, as a value.</summary>
    public CameraView View => CameraView.Of(Camera);

    // ---- pointer -------------------------------------------------------------

    /// <summary>
    /// A single click anywhere on the map, with any button.
    ///
    /// Everything the host knows is on the event: where on the ground, which shape and which
    /// marker are under it, which button, and the modifier keys. Setting
    /// <see cref="MapPointerEventArgs.Handled"/> stops the map acting on it itself.
    /// </summary>
    public event Action<MapPointerEventArgs>? Clicked;

    /// <summary>A double click. <see cref="Clicked"/> is not raised for it.</summary>
    public event Action<MapPointerEventArgs>? DoubleClicked;

    /// <summary>
    /// The pointer moved. Raised on every move, so the hit tests on the event are worked out
    /// only if they are read.
    /// </summary>
    public event Action<MapPointerEventArgs>? PointerMoved;

    /// <summary>A button went down.</summary>
    public event Action<MapPointerEventArgs>? PointerPressed;

    /// <summary>A button came up.</summary>
    public event Action<MapPointerEventArgs>? PointerReleased;

    /// <summary>
    /// The topmost shape at a screen position, or null.
    ///
    /// Tested against the ground, so it is exact for a shape lying on the terrain and reports
    /// the footprint of one that has been lifted or extruded. See <see cref="ShapeHitTest"/>.
    /// </summary>
    /// <param name="tolerancePixels">
    /// How near an outline counts as on it. A three-pixel line is hard to hit exactly, so the
    /// default allows a few pixels either side.
    /// </param>
    public MapShape? ShapeAt(double screenX, double screenY, double tolerancePixels = 6)
    {
        if (Shapes.Count == 0 || GlobeBlendNow() > 0) return null;
        if (ScreenToGround(screenX, screenY) is not { } ground) return null;
        return ShapeHitTest.At(Shapes.Shapes, ground, ToleranceUnits(ground, tolerancePixels), Body.UnitScale);
    }

    /// <summary>Every shape at a screen position, topmost first.</summary>
    public IReadOnlyList<MapShape> ShapesAt(double screenX, double screenY, double tolerancePixels = 6)
    {
        if (Shapes.Count == 0 || GlobeBlendNow() > 0) return [];
        if (ScreenToGround(screenX, screenY) is not { } ground) return [];
        return ShapeHitTest.AllAt(Shapes.Shapes, ground, ToleranceUnits(ground, tolerancePixels), Body.UnitScale);
    }

    /// <summary>
    /// The building under a screen position, or null.
    ///
    /// <para>A ray against the buildings themselves, not a test of which footprint the ground
    /// point falls in. At any tilt those differ for most of the pixels a tall building covers: a
    /// click halfway up a tower's wall has its ground point behind the tower, often in the next
    /// street, so a footprint test answers with the wrong building or with none.</para>
    ///
    /// <para>Ground in front of a building hides it: the terrain is picked first and a building
    /// further along the ray than the hillside is not reported.</para>
    ///
    /// <para>Only buildings from the vector tiles are in this. A baked district
    /// (<see cref="CityScene"/>) and anything in <see cref="PlacedModels"/> or
    /// <see cref="Instances"/> are not, and a pitched roof is picked as if it were flat - the
    /// reported roof is the eaves, which is where something standing on the roof belongs.</para>
    /// </summary>
    public MapBuildingHit? BuildingAt(double screenX, double screenY)
    {
        var tiles = BuildingTiles.PickTiles;
        if (tiles.Count == 0) return null;

        var ray = Camera.ScreenToRay(screenX, screenY);
        // How far along the ray is worth looking: as far as the ground, or as far as the march
        // would have gone if it found none. Picking the ground first is what makes a hillside
        // hide the buildings behind it.
        var maxT = BuildingRayLimit(ray, screenX, screenY);
        if (maxT <= 0) return null;

        // Exactly the GroundUnitsPerMetre the scene pass hands the shader - the camera's
        // latitude, not each tile's, because one uniform scales every tile's ground channel.
        var exaggerationNow = TerrainOptions.Enabled ? TerrainOptions.Exaggeration : 0.0;
        return BuildingPicker.At(tiles, ray, maxT,
            Camera.UnitsPerMetreAt(Camera.CenterY) * exaggerationNow);
    }

    /// <summary>
    /// Where the ground stops a building ray, in ray units.
    ///
    /// With no terrain hit the ray still has to stop somewhere, or a grazing ray picks a building
    /// on the far side of the city.
    /// </summary>
    private double BuildingRayLimit(CameraGeometry.Ray ray, double screenX, double screenY)
    {
        var horizontal = Math.Sqrt(ray.Direction.X * ray.Direction.X + ray.Direction.Y * ray.Direction.Y);
        var cap = horizontal > 1e-12 ? MaxPickDistance() / horizontal : double.MaxValue;

        if (ScreenToSurface(screenX, screenY) is not { } hit) return cap;
        // The hit is a point, and what the picker wants is how far along the ray it sits. The
        // horizontal distance divided by the horizontal speed, because a near-vertical ray makes
        // the vertical one ill-conditioned and a near-horizontal one makes it the other way.
        var dx = hit.Point.X - ray.Origin.X;
        var dy = hit.Point.Y - ray.Origin.Y;
        if (horizontal > 1e-12) return Math.Min(Math.Sqrt(dx * dx + dy * dy) / horizontal, cap);
        return Math.Abs(ray.Direction.Z) > 1e-12
            ? Math.Abs((hit.HeightUnits - ray.Origin.Z) / ray.Direction.Z)
            : cap;
    }

    /// <summary>
    /// A pixel's worth of map units where the pointer is standing. On a tilted view that is not
    /// the camera resolution: ground near the horizon covers far more per pixel than ground at
    /// the bottom of the window, and a tolerance taken from the camera alone would be far too
    /// tight up there and about right down here.
    /// </summary>
    private double ToleranceUnits(MPoint ground, double pixels)
        => Math.Max(pixels, 0) * Camera.GroundResolutionAt(ground.X, ground.Y);

    private MapPointerEventArgs PointerArgs(double x, double y, MapPointerButton button,
                                            int clickCount, MapModifierKeys modifiers)
    {
        // One ground pick for the event, however many of its hit tests get read. ScreenToGround
        // knows which surface is drawn; a wrong latitude is worse than none, and an application
        // acting on Clicked would act on it.
        var onGlobe = GlobeBlendNow() > 0;
        var ground = ScreenToGround(x, y);
        return new MapPointerEventArgs(
            x, y, ground, button, clickCount, modifiers,
            // Shapes are not drawn on the globe, so they are not hit on it either - and this
            // reaches ShapeHitTest directly rather than through ShapeAt, so it needs its own
            // guard. At a full blend ground is a real point and the test would have answered.
            shape: ground is null || Shapes.Count == 0 || onGlobe
                ? null
                : () => ShapeHitTest.At(Shapes.Shapes, ground, ToleranceUnits(ground, 6), Body.UnitScale),
            marker: () => MarkerAt(x, y),
            // Buildings are never drawn at a resolution the globe runs at - they stop at 12
            // metres a pixel and the morph starts at 2,000 - so a hit here would be a prism
            // tested against a ray through a plane that is not on screen.
            building: onGlobe ? () => null : () => BuildingAt(x, y));
    }

    /// <summary>
    /// Reports a click from a host and returns the event, so the host can see whether the
    /// application handled it.
    /// </summary>
    public MapPointerEventArgs RaiseClick(double screenX, double screenY,
                                          MapPointerButton button = MapPointerButton.Left,
                                          int clickCount = 1,
                                          MapModifierKeys modifiers = MapModifierKeys.None)
    {
        var args = PointerArgs(screenX, screenY, button, clickCount, modifiers);
        if (clickCount >= 2) DoubleClicked?.Invoke(args);
        else Clicked?.Invoke(args);
        return args;
    }

    /// <summary>Reports a pointer move from a host. Cheap when nothing is listening.</summary>
    public MapPointerEventArgs? RaisePointerMoved(double screenX, double screenY,
                                                  MapModifierKeys modifiers = MapModifierKeys.None)
    {
        if (PointerMoved is not { } handler) return null;
        var args = PointerArgs(screenX, screenY, MapPointerButton.None, 0, modifiers);
        handler(args);
        return args;
    }

    /// <summary>Reports a button going down. Cheap when nothing is listening.</summary>
    public MapPointerEventArgs? RaisePointerPressed(double screenX, double screenY,
                                                    MapPointerButton button,
                                                    MapModifierKeys modifiers = MapModifierKeys.None)
    {
        if (PointerPressed is not { } handler) return null;
        var args = PointerArgs(screenX, screenY, button, 0, modifiers);
        handler(args);
        return args;
    }

    /// <summary>Reports a button coming up. Cheap when nothing is listening.</summary>
    public MapPointerEventArgs? RaisePointerReleased(double screenX, double screenY,
                                                     MapPointerButton button,
                                                     MapModifierKeys modifiers = MapModifierKeys.None)
    {
        if (PointerReleased is not { } handler) return null;
        var args = PointerArgs(screenX, screenY, button, 0, modifiers);
        handler(args);
        return args;
    }

    /// <summary>
    /// Reports a click at a screen position. Returns the marker hit, or null. Hosts call this
    /// rather than hit-testing themselves, so the event fires from one place on every host.
    /// </summary>
    public MapMarker? ClickAt(double screenX, double screenY)
    {
        var marker = MarkerAt(screenX, screenY);
        if (marker is not null) MarkerClicked?.Invoke(marker);
        return marker;
    }

    public TileRidgeEngine()
    {
        // The camera works out its own levelling from these, so that it stays right between
        // frames - inside a drag, and inside ZoomAt, which changes the resolution and then
        // re-casts the cursor in the same call.
        Camera.CurveOnto(Globe);
        // Changing any graphics-card switch asks for a frame, or on an on-demand host the change
        // would not appear until something else happened to redraw.
        Gpu = new GpuOptions
        {
            Changed = () =>
            {
                // Multisampling draws into our own framebuffer, which has its own depth
                // precision. _depthBits is cached from the first frame, so it has to be asked
                // again or the near plane stays set for the host's buffer rather than ours.
                _depthBits = -1;
                InvalidateRequested?.Invoke();
            },
        };
        _base = new RasterLayer(ImageTileDecoder.Decode, OnTileReady);
        // Overlay tiles are premultiplied on decode: linear filtering and mipmapping of straight
        // alpha drags antialiased road edges towards the RGB stored under the clear pixels.
        _overlay = new RasterLayer(ImageTileDecoder.DecodePremultiplied, OnTileReady) { Capacity = 256 };
        // Mapsui's vector tiles are transparent PNGs like the overlay's, so premultiplied for the
        // same reason: a label's antialiased edge otherwise drags towards whatever RGB sits under
        // its clear pixels.
        // City lights. Opaque, like imagery rather than like an overlay: the source's own black
        // sea IS the absence of light, and the shader adds the sample rather than compositing it,
        // so there is nothing for an alpha channel to say. Small, because the data stops at level
        // 8 -- the whole world at that level is a few hundred tiles, and at any deeper zoom every
        // key clamps to the same handful.
        _night = new RasterLayer(ImageTileDecoder.Decode, OnTileReady) { Capacity = 96 };
        // One raster layer for whichever data field is on screen. The decoder takes either a
        // PNG from a weather service or pixels a grid rendered here, so switching between the
        // two kinds needs no rebuilding.
        _data = new RasterLayer(GridFieldSource.Decode, OnTileReady) { Capacity = 160 };
        // Only a redraw. Forgetting which layer was active looks tidier and is wrong:
        // UpdateDataLayer would then take the swap branch, and RasterLayer.SetSource returns
        // early when handed the source it already has - so the generation would be marked read
        // without the clear that goes with it, and a new forecast would never replace the
        // tiles already on screen.
        DataLayers.Changed = () => InvalidateRequested?.Invoke();
        _vector = new RasterLayer(ImageTileDecoder.DecodePremultiplied, OnTileReady)
        {
            Capacity = 128,
            // Drawn content, not photographed. Two levels of borrowing is a four-fold blur in the
            // right place, which carries the layer across a zoom rather than letting it blink out;
            // the eight-level stand-in imagery falls back to would put a polygon's outline
            // hundreds of metres from the polygon.
            MaxBorrowLevels = 2,
            RequestsCoarseCoverage = false,
        };
        _terrainProvider = new TerrainProvider(TerrainOptions);
        Camera.BoundsChanged = () => InvalidateRequested?.Invoke();
        BuildingTiles = new BuildingTileLayer(OnTileReady);
        // A roof is geometry, so a tile already built has the wrong one. Dropped and rebuilt
        // from the disk cache, the way turning the colouring on does.
        // A light changing is a uniform and nothing else -- no tile is rebuilt and no mesh is
        // remade -- so a frame is the whole of what it needs. Without this a lamp added or
        // aimed from code would not appear until something else asked for a frame, which the
        // samples hid by calling InvalidateNow themselves.
        Lights.Changed = () => InvalidateRequested?.Invoke();
        Sky.Changed = () => InvalidateRequested?.Invoke();

        BuildingTiles.Roofs.Changed = () =>
        {
            BuildingTiles.Clear();
            // A baked or fetched district is built once and kept, so it has to be told as well,
            // or the switch would reach the streamed world and leave the district alone.
            _scene?.RebuildForRoofChange();
            InvalidateRequested?.Invoke();
        };
        // Trees are planted while a tile is decoded, so turning them on cannot reach the tiles
        // already resident. They are dropped and come back from the disk cache planted, the same
        // way a roof or a building colour does. Turning them off needs no such thing: the draw
        // is skipped and the instances are thrown away with the tile when it is evicted.
        BuildingTiles.Trees.Changed = () =>
        {
            if (BuildingTiles.Trees.Enabled) BuildingTiles.Clear();
            InvalidateRequested?.Invoke();
        };
        BuildingTiles.Trees.Replant = () =>
        {
            if (BuildingTiles.Trees.Enabled) BuildingTiles.Clear();
            InvalidateRequested?.Invoke();
        };
        // A new set is different meshes, and there may be a different number of them. Density
        // and bushes are not: they change what is planted, not what it is drawn from.
        BuildingTiles.Trees.ModelsReplaced = () => Volatile.Write(ref _treeMeshesStale, true);
        // Roads are meshed while a tile is decoded, so turning them on cannot reach the tiles
        // already resident — the same as the trees, and dealt with the same way. Turning them off
        // only skips the draw, so nothing is dropped and coming back is immediate.
        BuildingTiles.Roads.Changed = () =>
        {
            if (BuildingTiles.Roads.Enabled) BuildingTiles.Clear();
            InvalidateRequested?.Invoke();
        };
        Weather.Changed = () => InvalidateRequested?.Invoke();
        // After BuildingTiles, because the handler below reaches into it. Written the other way
        // round the compiler says so, and a colour set during construction would have thrown.
        // Built, then given its handler, rather than both at once: the handler reads the
        // palette it belongs to, and inside an object initialiser that property is not assigned
        // yet.
        var palette = new BuildingPalette();
        // The palette lives on the card, not in the meshes, so moving a colour is a buffer
        // write rather than a rebuild of every resident tile.
        palette.Changed = () =>
        {
            _palettePending = true;
            // Turning colouring on has to make the tiles carry a style, and they only get one
            // while they are decoded. Tiles already resident were decoded without it, so they
            // are dropped and come back from the disk cache with styles in them.
            if (palette.Enabled && !BuildingTiles.ClassifyBuildings)
            {
                BuildingTiles.ClassifyBuildings = true;
                BuildingTiles.Clear();
            }
            InvalidateRequested?.Invoke();
        };
        BuildingColours = palette;
        _terrainProvider.HeightsChanged += OnTileReady;
        Sun.Moved += OnSunChanged;
        // New elevation can move a pin, so re-resolve the ground under every one of them.
        _terrainProvider.HeightsChanged += () => _markerGroundStale = true;
        // Adding or removing a pin needs a frame; nothing else about markers ever asks for one.
        Markers.Changed += () =>
        {
            _markerGroundStale = true;
            InvalidateRequested?.Invoke();
        };
        // A model that is added, removed or moved needs a frame too. Without this a track moved
        // by a feed sat at its old spot until something else happened to ask for one, and in a
        // browser, where nothing polls, until the user touched the map.
        PlacedModels.Changed += () => InvalidateRequested?.Invoke();
        Instances.Changed += () => InvalidateRequested?.Invoke();
        // New elevation can raise the ground under a model placed over a coarse tile. A flag
        // rather than the work, so a burst of arriving tiles costs one pass, not one each.
        _terrainProvider.HeightsChanged += () => _modelGroundStale = true;
        // The same for a drawn shape, and new elevation re-drapes whatever is on the ground.
        Shapes.Changed += () => InvalidateRequested?.Invoke();
        _terrainProvider.HeightsChanged += () => { if (Shapes.Count > 0) Shapes.Invalidate(); };
    }

    /// <summary>The basemap layer: aerial imagery, OSM, or any other raster quadtree.</summary>
    public RasterLayer BaseLayer => _base;

    /// <summary>The transparent layer drawn over the basemap, when one is set.</summary>
    public RasterLayer OverlayLayer => _overlay;

    /// <summary>Mapsui's own vector layers, rendered into tiles, when a source is set.</summary>
    public RasterLayer VectorLayer => _vector;

    /// <summary>The city-lights layer, for a host that wants to see what it is doing.</summary>
    public RasterLayer NightLightsLayer => _night;

    /// <summary>
    /// How brightly the cities burn on the night side: 0 is off, which is the default, and 1 is
    /// the source's own brightness.
    ///
    /// Added to the ground rather than mixed into it, because that is what a light does to the
    /// surface it stands on. Only the night side is affected, so leaving this on by day costs a
    /// multiply by zero.
    /// </summary>
    public float NightLightsOpacity
    {
        get => _night.Opacity;
        set
        {
            var v = Math.Clamp(value, 0f, 4f);
            if (Math.Abs(v - _night.Opacity) < 1e-6f) return;
            _night.Opacity = v;
            InvalidateRequested?.Invoke();
        }
    }

    /// <summary>Whether a city-lights source has been given.</summary>
    public bool HasNightLights => _night.HasSource;

    /// <summary>
    /// Where the city lights come from. Null turns them off and forgets the tiles.
    ///
    /// A source rather than a built-in endpoint, for the reason the terrain is one: the library
    /// does not choose anybody's data for them, and whoever does choose owes the attribution.
    /// </summary>
    public void SetNightLightsSource(ITileByteSource? source)
    {
        _night.SetSource(source);
        InvalidateRequested?.Invoke();
    }

    /// <summary>
    /// Supplies elevation and switches the ground from a plane to a displaced mesh.
    /// Imagery is never held back for elevation: tiles draw flat until their heights arrive.
    /// </summary>
    public void SetTerrainSource(
        ITileByteSource source, Func<TileKey, byte[], Terrain.HeightTile?>? decoder = null)
    {
        _terrainProvider.SetSource(source, decoder);
        TerrainOptions.Enabled = true;
        _heightClearPending = true;
        InvalidateRequested?.Invoke();
    }

    /// <summary>Turns displacement off without discarding the elevation already loaded.</summary>
    public void SetTerrainEnabled(bool enabled)
    {
        // Height buffers are kept: they store metres, and exaggeration is a draw-time uniform.
        // Clearing here would discard every mesh on each slider tick, and with on-demand
        // rendering only a handful would ever be rebuilt.
        TerrainOptions.Enabled = enabled;
        // Pins resolved while terrain was off, or against a different exaggeration, have to be
        // re-read against what the tiles will now draw.
        _markerGroundStale = true;
        InvalidateRequested?.Invoke();
    }

    /// <summary>
    /// Points the streamed building layer at a source, or clears it with null.
    ///
    /// Ground sampling is attached here rather than inside the layer so it reads exactly the
    /// elevation the tiles are drawn at, through the same provider.
    /// </summary>
    public void SetBuildingSource(ITileByteSource? source)
    {
        BuildingTiles.SetSource(source);
        BuildingTiles.SetGroundSampler(source is null
            ? null
            : (x, y) => TerrainOptions.Enabled ? _terrainProvider.SampleHeightMetres(x, y) : 0f);
        // Terrain off is a settled state of its own: the sampler answers 0 for everything, so a
        // tile waiting for ground must still be allowed one attempt and then left alone. Folding
        // the flag into the version does that without a second code path.
        BuildingTiles.GroundVersion = source is null
            ? null
            : () => _terrainProvider.Version * 2 + (TerrainOptions.Enabled ? 1 : 0);
        // Which level the ground came from, so a tile baked against a coarse elevation tile is
        // rebuilt when a finer one lands rather than keeping the coarse one's shape for ever.
        // With terrain off the answer is the finest level there is: nothing better is coming,
        // so the tile settles after one attempt exactly as it did before.
        BuildingTiles.GroundFinestLevel = _terrainProvider.FinestLevel;
        BuildingTiles.GroundLevelAt = source is null
            ? null
            : (x, y) => TerrainOptions.Enabled
                ? _terrainProvider.FinestLevelAt(x, y)
                : _terrainProvider.FinestLevel;
        InvalidateRequested?.Invoke();
    }

    public void SetTileSource(ITileByteSource source)
    {
        // The texture clear this schedules is deferred: the GL context is not current here, and
        // deleting textures off the GL thread corrupts driver state. RenderFrame performs it.
        _base.SetSource(source);
        InvalidateRequested?.Invoke();
    }

    /// <summary>
    /// Sets a transparent layer drawn over the basemap — roads, labels, boundaries. It is
    /// composited in the same pass as the imagery, so it costs no extra geometry and follows the
    /// terrain exactly.
    ///
    /// Selection runs against the basemap's schema, so the overlay must share its quadtree. Where
    /// the overlay stops shallower than the basemap (Esri's roads end at level 19), its deepest
    /// tile is stretched rather than dropped.
    /// </summary>
    public void SetOverlaySource(ITileByteSource? source)
    {
        _overlay.SetSource(source);
        InvalidateRequested?.Invoke();
    }

    /// <summary>Removes the overlay. Its textures are released on the next frame.</summary>
    public void ClearOverlaySource() => SetOverlaySource(null);

    /// <summary>
    /// Draws Mapsui's own vector layers — geometry, labels, symbols — over the map, as a third
    /// raster layer composited in the same pass. Pass a
    /// <see cref="Interop.MapsuiVectorSource"/> built from the Mapsui map whose layers they are.
    ///
    /// It is a slot of its own rather than the overlay's, so a map can show streamed road labels
    /// and the caller's own vector layers at once. Selection still runs against the basemap, so
    /// this source has to share the basemap's quadtree.
    /// </summary>
    public void SetVectorSource(ITileByteSource? source)
    {
        if (_vectorChanges is not null) { _vectorChanges.Changed -= RefreshVectorLayer; _vectorChanges = null; }
        _vector.SetSource(source);
        // A source whose content lives in memory - ground images, a Mapsui map being edited -
        // says when it changes. Subscribing here is what makes adding a picture show up without
        // the caller having to remember to ask for it.
        if (source is ITileSourceChanges changing)
        {
            _vectorChanges = changing;
            changing.Changed += RefreshVectorLayer;
        }
        InvalidateRequested?.Invoke();
    }

    private ITileSourceChanges? _vectorChanges;

    /// <summary>Removes the vector layer. Its textures are released on the next frame.</summary>
    public void ClearVectorSource() => SetVectorSource(null);

    /// <summary>
    /// Draws the vector layer again from scratch, after the Mapsui layers behind it have changed.
    ///
    /// A rendered tile is cached like any other, and a tile the source found nothing in is
    /// recorded as a dead end so it is never rendered twice — which is what makes a mostly empty
    /// layer cheap, and what means a feature added to the map afterwards would never appear.
    /// Call this when the geometry, the styles or the layer list change.
    /// </summary>
    public void RefreshVectorLayer()
    {
        if (!_vector.HasSource) return;
        _vector.RequestClear();
        _vector.Loader?.ClearFailures();
        InvalidateRequested?.Invoke();
    }

    private void OnTileReady() => InvalidateRequested?.Invoke();

    /// <summary>
    /// Advances and draws the city, if there is one and it is close enough to be worth it.
    /// Returns the number of instances drawn.
    /// </summary>
    // Buildings, trees, traffic and imported models. The tile-streamed ones stop at resolutions
    // two orders of magnitude finer than the morph begins at, so for them the guard below is
    // belt and braces - but an InstanceLayer a caller fills has no resolution limit at all, so
    // for placed models, radar tracks and anything else an application puts on the map, the
    // guard genuinely fires and they disappear on the globe. Placing them on the sphere means
    // the same warp in the scene shader, on three backends, and the ground channel there is in
    // different units; it has not been done.
    private int DrawSceneIfVisible(IGlDevice device, double deltaSeconds,
                                   float lx, float ly, float lz, double maxGround)
    {
        if (GlobeBlendNow() > 0) return 0;

        // Traffic streamed with the tiles, where it is switched on. It stands in for the baked
        // district rather than adding to it, so the one scene path below serves both.
        if (Traffic.Enabled != BuildingTiles.KeepStreets)
        {
            BuildingTiles.KeepStreets = Traffic.Enabled;
            // Tiles already decoded were decoded without their roads, or with roads nobody
            // wanted. Either way what is resident no longer matches what was asked for.
            if (Traffic.Enabled) BuildingTiles.Reload();
            Traffic.Invalidate();
        }
        if (Traffic.Enabled || Traffic.Scene is not null)
        {
            // Half the screen's diagonal on the ground: enough that the traffic reaches the
            // edges of the view and not so much that most of it is simulated out of sight.
            var viewRadius = Math.Sqrt(Camera.Width * Camera.Width + Camera.Height * Camera.Height)
                           * 0.5 * Camera.Resolution / Camera.UnitsPerMetreAt(Camera.CenterY);
            if (Traffic.Update((Camera.CenterX, Camera.CenterY),
                               BuildingTiles.ResidentStreets, BuildingTiles.StreetTileCount, viewRadius)
                && _trafficOnDevice is not null)
            {
                _trafficOnDevice.ReleaseResources(device);
                _trafficOnDevice = null;
            }
            _trafficOnDevice = Traffic.Scene;
        }

        var scene = Traffic.Scene ?? Scene;
        if (scene is null) return 0;

        // Nothing of the district is on screen when the camera is somewhere else entirely, and
        // without this the traffic would keep stepping and asking for another frame from the far
        // side of the world - so a page sitting over New York would never go quiet.
        var dx = scene.Anchor.X - Camera.CenterX;
        var dy = scene.Anchor.Y - Camera.CenterY;
        var distance = Math.Sqrt(dx * dx + dy * dy) - scene.RadiusMetres * scene.UnitsPerMetre;
        if (distance > maxGround) return 0;

        // A car is about 4.4 m long; below a pixel or two it is a flicker of noise, and animating
        // it would keep asking for frames with nothing to show for them.
        var metresPerPixel = Camera.Resolution / Camera.UnitsPerMetreAt(Camera.CenterY);
        var carPixels = 4.4 / Math.Max(metresPerPixel, 1e-9);
        var moversVisible = ShowMovers && carPixels >= MinModelPixels;

        // Stand everything on the ground the tiles actually drew. The district's own elevation
        // spans several metres - more than the height of a car - so this is resolved per street
        // vertex and per building rather than once for the whole district. It is retried each
        // frame until the elevation tiles it needs have arrived.
        scene.GroundMetres = (float)(_terrainProvider.SampleHeightMetres(scene.Anchor.X, scene.Anchor.Y)
                                     ?? _groundHeightMetres);
        if (TerrainOptions.Enabled)
            scene.ResolveGround((x, y) => _terrainProvider.SampleHeightMetres(x, y));

        scene.CreateResources(device);

        if (moversVisible && scene.Advance(deltaSeconds))
            InvalidateRequested?.Invoke();          // traffic only keeps moving if we ask again

        _sceneDraws.Clear();
        // The baked district's buildings are skipped once streamed ones are actually on screen:
        // over a baked district the two sets are the same buildings from the same OpenStreetMap
        // data, and drawing both puts two sets of coincident walls in the depth buffer, which
        // flicker against each other as the camera moves. The streets, traffic and pedestrians
        // are unaffected — those exist only in the baked file.
        var streamedBuildingsCover = BuildingTiles.HasSource && BuildingTiles.ResidentTiles > 0;
        if (!streamedBuildingsCover) scene.BuildBuildingDrawList(_sceneDraws);
        _moverDraws.Clear();
        if (moversVisible) scene.BuildMoverDrawList(device, _moverDraws);
        if (_sceneDraws.Count == 0 && _moverDraws.Count == 0) return 0;

        // The same factor the tiles use, so the city sits on the ground the tiles drew rather
        // than near it. With terrain off that factor is zero and everything is flat at flat zero.
        var exaggerationNow = TerrainOptions.Enabled ? TerrainOptions.Exaggeration : 0.0;
        // The district's own coordinates were divided by the stretch at its anchor, so they have
        // to be multiplied back by the same one - not by whatever the camera happens to be over.
        var units = scene.UnitsPerMetre;
        var eye = EyeInSceneSpace();
        var frame = new SceneFrameUniforms(
            Camera.GetViewProjection((Camera.CenterX, Camera.CenterY)),
            AnchorX: (float)(scene.Anchor.X - Camera.CenterX),
            AnchorY: (float)(scene.Anchor.Y - Camera.CenterY),
            UnitsPerMetre: (float)units,
            GroundUnitsPerMetre: (float)(units * exaggerationNow),
            LightX: lx, LightY: ly, LightZ: lz,
            FadeStart: (float)(maxGround * 0.65), FadeEnd: (float)maxGround,
            BaseShadeMetres: (float)BuildingBaseShadeMetres,
            Daylight: Daylight,
            StyleColouring: BuildingColours.Enabled ? 1f : 0f,
            EyeX: eye.X, EyeY: eye.Y, EyeZ: eye.Z,
            Reflections: Gpu.Reflections,
            SkyR: BackgroundColor.R, SkyG: BackgroundColor.G, SkyB: BackgroundColor.B);

        var drawn = _sceneDraws.Count > 0
            ? DrawSceneWithSky(device, frame, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_sceneDraws))
            : 0;

        if (_moverDraws.Count > 0)
        {
            // Same uniforms but no wall shading: see CityScene.BuildBuildingDrawList.
            var moverFrame = frame with { BaseShadeMetres = 0f };
            drawn += DrawSceneWithSky(device, moverFrame,
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_moverDraws));
        }
        return drawn;
    }

    /// <summary>
    /// Draws the streamed building tiles: one call each, because the scene uniforms carry a single
    /// anchor and every tile's mesh is relative to its own corner.
    ///
    /// Positions are already map units, so horizontal scale stays at one. Ground height is the
    /// only thing still in metres, and it carries the exaggeration so the terrain slider moves the
    /// buildings with the ground under them without rebuilding a single mesh.
    /// </summary>
    private int DrawBuildingTiles(IGlDevice device, float lx, float ly, float lz, double maxGround)
    {
        // Build first and unconditionally. Clearing the source only schedules the release — the
        // meshes can be deleted on the GL thread and nowhere else — so returning early here left
        // every tile resident and still drawn after the source was cleared.
        BuildingTiles.Build(device);
        if (!BuildingTiles.HasSource) return 0;

        // Asked for before the visibility check, and asked for when the buildings are hidden but
        // the trees are not: the trees are planted out of these same tiles, so a view with
        // buildings off and trees on has to go on fetching them or the wood never arrives.
        if (BuildingTiles.Visible || Trees.Enabled)
        {
            var wanted = Camera.GetVisibleExtent(maxGround);
            BuildingTiles.Request(new MRectLike(wanted.MinX, wanted.MinY, wanted.MaxX, wanted.MaxY));
        }
        // Hidden rather than unloaded: the meshes stay built, so turning them back on costs a
        // frame rather than a minute of fetching.
        if (!BuildingTiles.Visible)
        {
            if (BuildingTiles.WorkRemaining) InvalidateRequested?.Invoke();
            return 0;
        }

        // Deliberately not built a second time here. A request made above cannot have arrived by
        // the next line anyway, and the second call doubled the per-frame cap: MaxBuildsPerFrame
        // of 2 became four mesh builds, on the thread that has to finish the frame.

        var exaggerationNow = TerrainOptions.Enabled ? TerrainOptions.Exaggeration : 0.0;
        var groundUnits = Camera.UnitsPerMetreAt(Camera.CenterY) * exaggerationNow;

        int drawn = 0;
        var eye = EyeInSceneSpace();

        // Water goes under the roads, because a bridge crosses it and because its own surface is
        // translucent: it reads the depth buffer without writing to it, so anything drawn after
        // it still shows through. Reflections are passed at full strength whatever the graphics
        // settings say about glass - a lake that does not reflect is not a lake, where a tower
        // that does not is merely a plainer tower.
        if (Water.Enabled && Camera.Resolution <= Water.MaxResolution)
        {
            foreach (var (draw, anchorX, anchorY) in BuildingTiles.WaterDraws())
            {
                _roadDraws.Clear();
                _roadDraws.Add(draw);
                var waterFrame = new SceneFrameUniforms(
                    Camera.GetViewProjection((Camera.CenterX, Camera.CenterY)),
                    AnchorX: (float)(anchorX - Camera.CenterX),
                    AnchorY: (float)(anchorY - Camera.CenterY),
                    UnitsPerMetre: 1f,
                    GroundUnitsPerMetre: (float)groundUnits,
                    LightX: lx, LightY: ly, LightZ: lz,
                    FadeStart: (float)(maxGround * 0.65), FadeEnd: (float)maxGround,
                    BaseShadeMetres: 0f,
                    Daylight: Daylight,
                    StyleColouring: 0f,
                    EyeX: eye.X, EyeY: eye.Y, EyeZ: eye.Z,
                    Reflections: 1f,
                    SkyR: BackgroundColor.R, SkyG: BackgroundColor.G, SkyB: BackgroundColor.B);
                drawn += DrawSceneWithSky(device, waterFrame,
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_roadDraws));
            }
        }

        // Under the buildings, because that is where the ground is. Drawn with no base shading:
        // that term darkens a surface towards the foot of its own object, and a road is all foot,
        // so leaving it on paints every road black.
        if (Roads.Enabled && Camera.Resolution <= Roads.MaxResolution)
        {
            foreach (var (draw, anchorX, anchorY) in BuildingTiles.RoadDraws())
            {
                _roadDraws.Clear();
                _roadDraws.Add(draw);
                var roadFrame = new SceneFrameUniforms(
                    Camera.GetViewProjection((Camera.CenterX, Camera.CenterY)),
                    AnchorX: (float)(anchorX - Camera.CenterX),
                    AnchorY: (float)(anchorY - Camera.CenterY),
                    UnitsPerMetre: 1f,
                    GroundUnitsPerMetre: (float)groundUnits,
                    LightX: lx, LightY: ly, LightZ: lz,
                    FadeStart: (float)(maxGround * 0.65), FadeEnd: (float)maxGround,
                    BaseShadeMetres: 0f,
                    Daylight: Daylight,
                    StyleColouring: 0f,
                    EyeX: eye.X, EyeY: eye.Y, EyeZ: eye.Z,
                    Reflections: 0f,
                    SkyR: BackgroundColor.R, SkyG: BackgroundColor.G, SkyB: BackgroundColor.B);
                drawn += DrawSceneWithSky(device, roadFrame,
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_roadDraws));
            }
        }

        foreach (var (draw, anchorX, anchorY) in BuildingTiles.Draws())
        {
            _buildingDraws.Clear();
            _buildingDraws.Add(draw);
            var frame = new SceneFrameUniforms(
                Camera.GetViewProjection((Camera.CenterX, Camera.CenterY)),
                AnchorX: (float)(anchorX - Camera.CenterX),
                AnchorY: (float)(anchorY - Camera.CenterY),
                UnitsPerMetre: 1f,
                GroundUnitsPerMetre: (float)groundUnits,
                LightX: lx, LightY: ly, LightZ: lz,
                FadeStart: (float)(maxGround * 0.65), FadeEnd: (float)maxGround,
                BaseShadeMetres: (float)BuildingBaseShadeMetres,
                Daylight: Daylight,
                StyleColouring: BuildingColours.Enabled ? 1f : 0f,
            EyeX: eye.X, EyeY: eye.Y, EyeZ: eye.Z,
            Reflections: Gpu.Reflections,
            SkyR: BackgroundColor.R, SkyG: BackgroundColor.G, SkyB: BackgroundColor.B);
            drawn += DrawSceneWithSky(device, frame,
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_buildingDraws));
        }

        // Decoded tiles waiting to be built need another frame, or an on-demand host stops here
        // with part of the district missing and nothing to prompt it.
        if (BuildingTiles.WorkRemaining) InvalidateRequested?.Invoke();
        return drawn;
    }

    /// <summary>
    /// Draws the trees of every resident tile.
    ///
    /// One draw per slot per tile: the canopies of each species and the trunks under them are
    /// separate meshes, because an instance carries exactly one colour and a tree needs two.
    /// Most tiles use two or three of the seven slots — a wood is rarely more than a couple of
    /// species — so a tile usually costs two or three calls rather than seven.
    ///
    /// Facades are switched off for this pass by passing a base-shade height of zero, which is
    /// the same gate traffic, people and markers use: without it the shaders would try to put
    /// windows on a canopy.
    /// </summary>
    private int DrawTreeTiles(IGlDevice device, float lx, float ly, float lz, double maxGround)
    {
        // Before the gates below, not after them. The set may have been swapped from another
        // thread, and its meshes are this thread's to delete because the context is current
        // here; left until the first frame that actually draws a tree, a set swapped while the
        // trees were switched off would hold the old meshes on the card until they came back.
        if (Volatile.Read(ref _treeMeshesStale))
        {
            if (_treeMeshes is { } stale)
                foreach (var mesh in stale) if (mesh != 0) device.DeleteMesh(mesh);
            _treeMeshes = null;
            Volatile.Write(ref _treeMeshesStale, false);
        }

        // Not gated on the buildings being visible. Trees are their own layer with their own
        // switch; a view of a wooded valley with the buildings turned off is a reasonable thing
        // to want, and the tiles are requested for it in DrawBuildingTiles above.
        if (!Trees.Enabled || !BuildingTiles.HasSource) return 0;
        // A tree below about a pixel adds noise and costs a draw call. The gate is in ground
        // metres to the pixel rather than in zoom, so it means the same thing at every latitude.
        if (View.MetresPerPixel > Trees.MaxMetresPerPixel) return 0;

        _treeTiles.Clear();
        foreach (var tile in BuildingTiles.TreeTiles()) _treeTiles.Add(tile);
        if (_treeTiles.Count == 0) return 0;

        if (_treeMeshes is null)
        {
            var parts = Trees.Models.Parts;
            var meshes = new uint[parts.Count];
            for (var slot = 0; slot < meshes.Length; slot++)
                meshes[slot] = device.CreateMesh(parts[slot].Vertices, parts[slot].Indices);
            _treeMeshes = meshes;
        }

        // One thinning level for the whole frame, chosen from what is planted across all of it.
        //
        // Spending the budget tile by tile and stopping when it runs out looks worse than it
        // sounds: in continuous forest the wood ends on a tile boundary, in a straight line, and
        // the tiles beyond it are bare. Thinning everything by the same amount instead puts the
        // loss where nobody looks — between the trees — and a level is a threshold on each tree's
        // hashed order, so the same subset is drawn in every slot and no trunk is left bare.
        //
        // If even the thinnest level is over budget the thinnest level is what is drawn. Going a
        // little over is better than a frame with a hard edge across it, and the per-tile cap
        // already bounds how far over it can go.
        //
        // Counted two ways, because neither alone is the cost. A number of trees says nothing
        // about the work when one model is eighty triangles and another seven hundred, and a
        // number of triangles says nothing about the instance buffers and draws. Whichever
        // ceiling bites first decides the level.
        var totalTrees = 0;
        foreach (var tile in _treeTiles) totalTrees += tile.Count;
        var treeBudget = Math.Max(Trees.MaxInstances, 0);
        var triangleBudget = Math.Max(Trees.MaxTriangles, 0);
        var level = TreeScatter.Levels - 1;
        while (level > 0)
        {
            if (totalTrees * (level + 1) / TreeScatter.Levels > treeBudget) { level--; continue; }
            var tris = 0;
            foreach (var tile in _treeTiles)
                if (level < tile.Triangles.Length) tris += tile.Triangles[level];
            if (tris > triangleBudget) { level--; continue; }
            break;
        }

        var exaggerationNow = TerrainOptions.Enabled ? TerrainOptions.Exaggeration : 0.0;
        var groundUnits = Camera.UnitsPerMetreAt(Camera.CenterY) * exaggerationNow;
        var eye = EyeInSceneSpace();
        var drawn = 0;

        foreach (var tile in _treeTiles)
        {
            _treeDraws.Clear();
            var slotCount = Math.Min(tile.Buffers.Length, _treeMeshes.Length);
            for (var slot = 0; slot < slotCount; slot++)
            {
                if (tile.Buffers[slot] == 0) continue;
                var count = tile.Prefix[slot * TreeScatter.Levels + level];
                if (count > 0)
                    _treeDraws.Add(new SceneDrawRecord(_treeMeshes[slot], tile.Buffers[slot], count));
            }
            if (_treeDraws.Count == 0) continue;

            var frame = new SceneFrameUniforms(
                Camera.GetViewProjection((Camera.CenterX, Camera.CenterY)),
                AnchorX: (float)(tile.AnchorX - Camera.CenterX),
                AnchorY: (float)(tile.AnchorY - Camera.CenterY),
                UnitsPerMetre: 1f,
                GroundUnitsPerMetre: (float)groundUnits,
                LightX: lx, LightY: ly, LightZ: lz,
                FadeStart: (float)(maxGround * 0.65), FadeEnd: (float)maxGround,
                // Zero, which is what switches the procedural facades off: a canopy with windows
                // in it is the one way this pass can go obviously wrong.
                BaseShadeMetres: 0f,
                Daylight: Daylight,
                StyleColouring: 0f,
                EyeX: eye.X, EyeY: eye.Y, EyeZ: eye.Z,
                Reflections: 0f,
                SkyR: BackgroundColor.R, SkyG: BackgroundColor.G, SkyB: BackgroundColor.B);
            drawn += DrawSceneWithSky(device, frame,
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_treeDraws));
        }
        return drawn;
    }

    /// <summary>
    /// Draws whatever is in <see cref="Shapes"/>.
    ///
    /// The geometry is built in map units around the layer's own anchor, so panning does not
    /// rebuild it; only a change to the shapes, a material change of zoom (a stroke measured in
    /// pixels has to become a new width on the ground) or elevation still arriving does that.
    /// </summary>
    private int DrawShapes(IGlDevice device, float lx, float ly, float lz, double maxGround)
    {
        // Drawn on the plane, which is no longer where the ground is. See GlobeBlendNow.
        if (GlobeBlendNow() > 0) return 0;
        var eyeHere = EyeInSceneSpace();
        if (Shapes.Count == 0)
        {
            if (_shapeDraws.Count > 0) { Shapes.ReleaseResources(device); _shapeDraws.Clear(); }
            return 0;
        }

        // The finest elevation in the cache, deliberately — the same rule the terrain mesh
        // follows, which builds each tile from the best elevation tile it has rather than from
        // one chosen level. Pinning this to the level the camera implies was tried, to make a
        // recorded render reproducible; it put the line somewhere the ground was not, and the
        // drape check fell from 1,850 drawn pixels to 72.
        Shapes.Rebuild(Camera.Resolution,
            (x, y) => _terrainProvider.SampleHeightMetres(x, y)
                      ?? (TerrainOptions.Enabled ? null : (float?)_groundHeightMetres),
            TerrainStepUnits(),
            Body.UnitScale);

        // Elevation arrives a tile at a time, so geometry draped before it landed is provisional.
        // Another frame, and the layer re-drapes whatever has since turned up.
        if (!Shapes.GroundResolved) InvalidateRequested?.Invoke();

        _shapeDraws.Clear();
        Shapes.BuildDrawList(device, _shapeDraws, out var anchor);
        if (_shapeDraws.Count == 0) return 0;

        var exaggerationNow = TerrainOptions.Enabled ? TerrainOptions.Exaggeration : 0.0;
        var frame = new SceneFrameUniforms(
            Camera.GetViewProjection((Camera.CenterX, Camera.CenterY)),
            AnchorX: (float)(anchor.X - Camera.CenterX),
            AnchorY: (float)(anchor.Y - Camera.CenterY),
            UnitsPerMetre: 1f,              // the geometry is already in map units
            GroundUnitsPerMetre: (float)exaggerationNow,
            LightX: lx, LightY: ly, LightZ: lz,
            // A drawn shape is an annotation: it must stay the colour it was given however far
            // away it is, and whatever the hour.
            FadeStart: (float)(maxGround * 1e6), FadeEnd: (float)(maxGround * 1e6 + 1),
            BaseShadeMetres: 0f,
            Daylight: 1f,
            // Frame-wide: on Vulkan every scene pass writes these into one buffer that the card
            // reads when the frame runs, so a pass that leaves them at zero switches them off
            // for the pass that needed them. Colouring is safe to send from here because the
            // shader gates it on the vertex's own style, and nothing but a building has one.
            StyleColouring: BuildingColours.Enabled ? 1f : 0f,
            EyeX: eyeHere.X, EyeY: eyeHere.Y, EyeZ: eyeHere.Z,
            Reflections: Gpu.Reflections,
            SkyR: BackgroundColor.R, SkyG: BackgroundColor.G, SkyB: BackgroundColor.B,
            // A drawn shape is an annotation, so a lamp does not fall on it either. This one is
            // safe to send per pass, unlike the three above it: it rides in the push block's one
            // spare float rather than the frame-wide buffer.
            LitByLamps: 0f);

        return DrawSceneWithSky(device, frame, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_shapeDraws));
    }

    private readonly List<SceneDrawRecord> _shapeDraws = new();

    /// <summary>The streamed-traffic scene whose GL objects are live, so they can be released.</summary>
    private CityScene? _trafficOnDevice;

    /// <summary>
    /// Draws the markers.
    ///
    /// This is a second <c>DrawScene</c> call rather than extra instances in the city's: the city
    /// anchors at a single latitude and sizes everything in metres, and a pin needs neither. The
    /// uniforms here put the anchor at the render origin and leave horizontal scale at one, so an
    /// instance's position is simply map units from the camera centre and each pin can carry the
    /// stretch at its own latitude.
    ///
    /// Nothing in here ever asks for another frame. Markers do not move, and a page with pins on
    /// it must still go quiet.
    /// </summary>
    /// <summary>
    /// Draws the models read from files: one call per material, because the scene shader takes a
    /// colour from the instance and a model's materials are what give it more than one.
    ///
    /// Positions are metres from the camera, converted with the stretch at the camera's own
    /// latitude. That is self-consistent because the conversion and its use are the same frame,
    /// unlike a district baked at its own anchor, which has to keep the stretch it was baked at.
    /// </summary>
    private int DrawPlacedModels(IGlDevice device, float lx, float ly, float lz, double maxGround)
    {
        var eyeHere = EyeInSceneSpace();
        if (PlacedModels.Count == 0) return 0;
        ResolveModelGround();

        var exaggerationNow = TerrainOptions.Enabled ? TerrainOptions.Exaggeration : 0.0;
        var units = Camera.UnitsPerMetreAt(Camera.CenterY);

        // For the symbol floor below. Asked of the projection at each model's own spot rather
        // than taken from the camera's resolution, which is one number for the middle of the
        // view: in a tilted view the far edge of the frame is several times further away, and a
        // floor set from the centre would leave anything up there below it.
        var minPixels = PlacedModels.MinimumPixels;
        GroundProjector? projector = minPixels > 0 ? new GroundProjector(Camera) : null;

        _modelBatches.Clear();
        foreach (var placement in PlacedModels.Placements)
        {
            // Nothing is drawn until the ground under it is known. A model dropped at sea level
            // under a mountain and corrected a second later is worse than one that waits.
            if (placement.GroundMetres is not { } ground) continue;
            var yaw = (float)(placement.YawDegrees * Math.PI / 180);

            // The exaggeration is applied here rather than in the shader, which is what lets a
            // height above the ground be a real height. The shader scales this whole term by the
            // ground scale; this pass hands it the plain one, so the stretch reaches the ground
            // and stops there. Terrain off means an exaggeration of zero, which flattens the
            // ground to nothing and would have taken anything flying with it.
            var lift = (float)(ground * exaggerationNow + placement.MetresAboveGround);
            var scale = 1f;
            if (projector is { } p)
            {
                // Null past the horizon, where there is no sensible pixel size: left at its own
                // size rather than dropped, since someone put it there on purpose.
                var unitsPerPixel = p.UnitsPerHorizontalPixelAt(
                    placement.X, placement.Y, lift * units);
                if (unitsPerPixel is { } upp) scale = SymbolScale(placement.Mesh, minPixels, upp, units);
            }

            foreach (var part in placement.Mesh.Parts)
            {
                if (part.Indices.Length == 0) continue;
                var colour = placement.Tint ?? part.Colour;
                if (!_modelBatches.TryGetValue(part, out var instances))
                    _modelBatches[part] = instances = [];
                instances.Add(new SceneInstance
                {
                    EastMetres = (float)((placement.X - Camera.CenterX) / units),
                    NorthMetres = (float)((placement.Y - Camera.CenterY) / units),
                    UpMetres = lift,
                    YawRadians = yaw,
                    Scale = scale,
                    Red = colour.R, Green = colour.G, Blue = colour.B,
                });
            }
        }
        if (_modelBatches.Count == 0) return 0;

        var frame = new SceneFrameUniforms(
            Camera.GetViewProjection((Camera.CenterX, Camera.CenterY)),
            AnchorX: 0f, AnchorY: 0f,
            UnitsPerMetre: (float)units,
            // Not stretched: the instance's own height already carries the exaggeration, applied
            // to the ground part of it alone.
            GroundUnitsPerMetre: (float)units,
            LightX: lx, LightY: ly, LightZ: lz,
            FadeStart: (float)(maxGround * 0.65), FadeEnd: (float)maxGround,
            // No base darkening: that ramp exists to ground an extruded footprint, and a model
            // has a shape of its own at its base.
            BaseShadeMetres: 0f,
            Daylight: Daylight,
            StyleColouring: BuildingColours.Enabled ? 1f : 0f,
            EyeX: eyeHere.X, EyeY: eyeHere.Y, EyeZ: eyeHere.Z,
            Reflections: Gpu.Reflections,
            SkyR: BackgroundColor.R, SkyG: BackgroundColor.G, SkyB: BackgroundColor.B);

        _modelDraws.Clear();
        foreach (var (part, instances) in _modelBatches)
        {
            if (instances.Count == 0) continue;
            if (!_modelMeshes.TryGetValue(part, out var mesh))
                _modelMeshes[part] = mesh = device.CreateMesh(part.Vertices, part.Indices);

            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(instances);
            if (!_modelBuffers.TryGetValue(part, out var buffer))
                _modelBuffers[part] = buffer = device.CreateInstanceBuffer(span);
            else device.UpdateInstanceBuffer(buffer, span);

            _modelDraws.Add(new SceneDrawRecord(mesh, buffer, instances.Count));
        }
        if (_modelDraws.Count == 0) return 0;
        return DrawSceneWithSky(device, frame,
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_modelDraws));
    }

    /// <summary>
    /// Draws the sets a caller hands over in bulk.
    ///
    /// Anchored on each set's own middle rather than on the camera, which is the whole point of
    /// it: the positions a caller gives are turned into metres from that anchor once, and panning
    /// the map changes only one uniform. A set that holds still is uploaded once and then costs
    /// nothing on the processor. The placement layer cannot do that - its positions are relative
    /// to the camera, so they are rebuilt whenever the camera moves, which is every frame.
    ///
    /// The stretch is the anchor's own, so a set covers a place rather than a hemisphere: Web
    /// Mercator stretches with latitude, and one number for it is right near the anchor and
    /// progressively wrong away from it. A city, a port, a radar's range: those are the shape of
    /// thing this is for.
    /// </summary>
    private int DrawInstanceSets(IGlDevice device, float lx, float ly, float lz, double maxGround)
    {
        // Buffers belonging to sets the caller has removed. Freed here because this is the only
        // place with both a device and a thread entitled to use it.
        if (Instances.Retired.Count > 0)
        {
            foreach (var retired in Instances.Retired) ReleaseInstanceSet(device, retired);
            Instances.Retired.Clear();
        }
        if (Instances.Count == 0) return 0;

        var exaggerationNow = TerrainOptions.Enabled ? TerrainOptions.Exaggeration : 0.0;
        var minPixels = Instances.MinimumPixels;
        GroundProjector? projector = minPixels > 0 ? new GroundProjector(Camera) : null;
        var eyeHere = EyeInSceneSpace();
        var drawn = 0;

        foreach (var set in Instances.Sets)
        {
            if (!set.Visible || set.Count == 0) continue;
            if (!_instanceState.TryGetValue(set, out var state)) _instanceState[set] = state = new();

            var copies = set.Copies;
            // Rebuilt when the caller refills the set, when the terrain stretch changes, and when
            // a symbol floor is on, because that depends on where the camera is.
            var stale = state.Revision != set.Revision
                     || state.Exaggeration != exaggerationNow
                     || minPixels > 0;
            if (stale)
            {
                double sumX = 0, sumY = 0;
                for (var i = 0; i < copies.Length; i++) { sumX += copies[i].X; sumY += copies[i].Y; }
                state.AnchorX = sumX / copies.Length;
                state.AnchorY = sumY / copies.Length;
                state.Units = Camera.UnitsPerMetreAt(state.AnchorY);

                state.Built.Clear();
                var units = state.Units;
                for (var i = 0; i < copies.Length; i++)
                {
                    ref readonly var copy = ref copies[i];
                    var scale = copy.Scale;
                    if (projector is { } p && scale > 0)
                    {
                        var lifted = copy.GroundMetres * exaggerationNow + copy.MetresAboveGround;
                        var unitsPerPixel = p.UnitsPerHorizontalPixelAt(copy.X, copy.Y, lifted * units);
                        if (unitsPerPixel is { } upp)
                            scale *= SymbolScale(set.Mesh, minPixels, upp, units);
                    }
                    state.Built.Add(new SceneInstance
                    {
                        EastMetres = (float)((copy.X - state.AnchorX) / units),
                        NorthMetres = (float)((copy.Y - state.AnchorY) / units),
                        UpMetres = (float)(copy.GroundMetres * exaggerationNow + copy.MetresAboveGround),
                        YawRadians = (float)(copy.YawDegrees * Math.PI / 180),
                        Scale = scale,
                        // The copy's own colour. Each part multiplies its material into this
                        // below, so white here leaves the mesh looking like itself.
                        Red = copy.Colour.R, Green = copy.Colour.G, Blue = copy.Colour.B,
                        Alpha = copy.Colour.A,
                    });
                }
                state.Revision = set.Revision;
                state.Exaggeration = exaggerationNow;
                state.Uploaded = false;
            }

            if (state.Built.Count == 0) continue;
            var built = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(state.Built);

            var frame = new SceneFrameUniforms(
                Camera.GetViewProjection((Camera.CenterX, Camera.CenterY)),
                AnchorX: (float)(state.AnchorX - Camera.CenterX),
                AnchorY: (float)(state.AnchorY - Camera.CenterY),
                UnitsPerMetre: (float)state.Units,
                // Plain, as for a placed model: the height already carries the exaggeration,
                // applied to the ground part of it alone.
                GroundUnitsPerMetre: (float)state.Units,
                LightX: lx, LightY: ly, LightZ: lz,
                FadeStart: (float)(maxGround * 0.65), FadeEnd: (float)maxGround,
                BaseShadeMetres: 0f,
                Daylight: Daylight,
                StyleColouring: BuildingColours.Enabled ? 1f : 0f,
                EyeX: eyeHere.X, EyeY: eyeHere.Y, EyeZ: eyeHere.Z,
                Reflections: Gpu.Reflections,
                SkyR: BackgroundColor.R, SkyG: BackgroundColor.G, SkyB: BackgroundColor.B);

            _instanceDraws.Clear();
            foreach (var part in set.Mesh.Parts)
            {
                if (part.Indices.Length == 0) continue;
                if (!state.Meshes.TryGetValue(part, out var mesh))
                    state.Meshes[part] = mesh = device.CreateMesh(part.Vertices, part.Indices);

                // A buffer per part, carrying that part's own material multiplied into each
                // copy's colour. The parts are what give a model more than one colour - a car is
                // red bodywork, black tyres and grey glass - and a shader that reads its colour
                // from the instance has nowhere else to get them from. White on the copy
                // therefore means the part as its material paints it, and a colour on the copy
                // tints the whole model.
                //
                // It is the one place a set pays for its mesh having many parts: twelve parts of
                // a thousand copies is twelve thousand instances built rather than a thousand.
                // A tree or a car shape, which is what most sets hold, is one part and one copy.
                var tinted = built;
                var material = part.Colour;
                if (material.R < 0.999f || material.G < 0.999f || material.B < 0.999f)
                {
                    if (!state.PartInstances.TryGetValue(part, out var forPart))
                        state.PartInstances[part] = forPart = [];
                    if (!state.Uploaded || forPart.Count != built.Length)
                    {
                        forPart.Clear();
                        for (var i = 0; i < built.Length; i++)
                        {
                            var one = built[i];
                            one.Red *= material.R;
                            one.Green *= material.G;
                            one.Blue *= material.B;
                            forPart.Add(one);
                        }
                    }
                    tinted = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(forPart);
                }

                if (!state.Buffers.TryGetValue(part, out var buffer))
                {
                    state.Buffers[part] = device.CreateInstanceBuffer(tinted);
                }
                else if (!state.Uploaded)
                {
                    device.UpdateInstanceBuffer(buffer, tinted);
                }
                _instanceDraws.Add(new SceneDrawRecord(mesh, state.Buffers[part], tinted.Length));
            }
            state.Uploaded = true;
            if (_instanceDraws.Count == 0) continue;
            drawn += DrawSceneWithSky(device, frame,
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_instanceDraws));
        }
        return drawn;
    }

    private void ReleaseInstanceSet(IGlDevice device, InstanceSet set)
    {
        if (!_instanceState.Remove(set, out var state)) return;
        foreach (var mesh in state.Meshes.Values) device.DeleteMesh(mesh);
        foreach (var buffer in state.Buffers.Values) device.DeleteInstanceBuffer(buffer);
    }

    /// <summary>What the renderer keeps for one set between frames.</summary>
    private sealed class InstanceSetState
    {
        public double AnchorX, AnchorY, Units = 1;
        public double Exaggeration = double.NaN;
        public int Revision = -1;
        public bool Uploaded;
        public readonly List<SceneInstance> Built = [];
        public readonly Dictionary<ModelPart, uint> Meshes = [];
        public readonly Dictionary<ModelPart, uint> Buffers = [];
        public readonly Dictionary<ModelPart, List<SceneInstance>> PartInstances = [];
    }

    private readonly Dictionary<InstanceSet, InstanceSetState> _instanceState = [];
    private readonly List<SceneDrawRecord> _instanceDraws = [];

    /// <summary>
    /// How much to blow a model up so it stays visible, or 1 to leave it the size it is.
    ///
    /// A thing in the world shrinks with distance, and past a point it is smaller than a pixel
    /// and simply absent. A tracking display cannot have its tracks disappear, so below the
    /// floor the model stops being a scale model and becomes a symbol of itself. Scaling about
    /// the origin, which for an imported model is the middle of its base, grows it upwards from
    /// the ground rather than sinking it.
    /// </summary>
    private static float SymbolScale(
        ModelMesh mesh, double minPixels, double unitsPerPixel, double unitsPerMetre)
    {
        if (unitsPerMetre <= 0) return 1f;
        var size = mesh.Size;
        var across = Math.Max(Math.Abs(size.X), Math.Abs(size.Y));
        if (across <= 1e-6) return 1f;
        var wanted = minPixels * unitsPerPixel;          // map units the symbol should cover
        var actual = across * unitsPerMetre;             // map units the real thing covers
        return wanted > actual ? (float)(wanted / actual) : 1f;
    }

    /// <summary>
    /// A model this size across or less is treated as standing on one spot.
    ///
    /// The nine samples below exist for a thing the size of a pyramid. For a car they are nine
    /// lookups within two metres of each other, which land in the same height texel and cost
    /// eight times what one would, and a feed of thousands of moving things pays that eight
    /// times over on every one of them, every tick.
    /// </summary>
    private const double SpotFootprintMetres = 20;

    /// <summary>
    /// Puts each model on the ground the tiles drew, once elevation for its spot has arrived.
    ///
    /// On the highest ground it covers, not the ground under its middle. A model is a solid with
    /// one base, and the terrain under a hundred metres of it is not level — stood on its centre
    /// it is half buried, with the hillside cutting up through its faces in a shape that looks
    /// like a fault in the renderer rather than like ground. Standing it on the highest point
    /// leaves a gap under one corner instead, which reads as a thing on a slope.
    /// </summary>
    private void ResolveModelGround()
    {
        if (_modelGroundStale)
        {
            _modelGroundStale = false;
            // Only the ones this put on the ground itself. A caller who set the height has said
            // it knows better than the terrain, and finer elevation does not change that.
            PlacedModels.InvalidateTerrainGround();
        }
        if (!PlacedModels.AwaitingGround) return;
        foreach (var placement in PlacedModels.Placements)
        {
            if (!placement.NeedsGround) continue;
            if (!TerrainOptions.Enabled) { PlacedModels.GroundResolved(placement, 0f); continue; }

            var size = placement.Mesh.Size;
            float? highest;
            if (Math.Abs(size.X) <= SpotFootprintMetres && Math.Abs(size.Y) <= SpotFootprintMetres)
            {
                highest = _terrainProvider.SampleHeightMetres(placement.X, placement.Y);
            }
            else
            {
                var units = Camera.UnitsPerMetreAt(placement.Y);
                var halfX = Math.Abs(size.X) * 0.5 * units;
                var halfY = Math.Abs(size.Y) * 0.5 * units;
                highest = null;
                for (var dx = -1; dx <= 1; dx++)
                    for (var dy = -1; dy <= 1; dy++)
                    {
                        var sample = _terrainProvider.SampleHeightMetres(
                            placement.X + dx * halfX, placement.Y + dy * halfY);
                        if (sample is { } metres && (highest is null || metres > highest))
                            highest = metres;
                    }
            }
            if (highest is not null) PlacedModels.GroundResolved(placement, highest.Value);
        }
    }

    private int DrawMarkers(IGlDevice device, float lx, float ly, float lz, double maxGround)
    {
        // As the shapes: pinned to the plane, so above the plane they would hang beside the
        // planet rather than stand on it.
        if (GlobeBlendNow() > 0) return 0;
        var eyeHere = EyeInSceneSpace();
        if (Markers.Count == 0) return 0;

        ResolveMarkerGround();

        if (_pinMesh == 0)
        {
            var pin = Models.Pin();
            _pinMesh = device.CreateMesh(pin.Vertices, pin.Indices);
        }

        var exaggerationNow = TerrainOptions.Enabled ? TerrainOptions.Exaggeration : 0.0;
        var projector = new GroundProjector(Camera);

        _markerInstances.Clear();
        foreach (var marker in Markers.Markers)
        {
            var heightUnits = MarkerLayer.GroundUnits(marker, Body.UnitScale) * exaggerationNow;

            // Sized from the projection itself, so a pin covers the same pixels at any zoom,
            // bearing or tilt. Null means the pin is at or past the horizon: drop it.
            var unitsPerPixel = projector.UnitsPerHorizontalPixelAt(marker.X, marker.Y, heightUnits);
            if (unitsPerPixel is not { } upp) continue;

            var colour = marker.Colour ?? Models.MarkerColour;
            _markerInstances.Add(new SceneInstance
            {
                EastMetres = (float)(marker.X - Camera.CenterX),
                NorthMetres = (float)(marker.Y - Camera.CenterY),
                // Scaled by the exaggeration in the shader, so the slider needs no re-upload.
                UpMetres = (float)MarkerLayer.GroundUnits(marker, Body.UnitScale),
                YawRadians = 0f,                       // a surface of revolution; yaw is immaterial
                Scale = (float)(Markers.PixelHeight * upp),
                Red = colour.R, Green = colour.G, Blue = colour.B,
            });
        }

        if (_markerInstances.Count == 0) return 0;
        var instances = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_markerInstances);

        if (_pinBuffer == 0) _pinBuffer = device.CreateInstanceBuffer(instances);
        else device.UpdateInstanceBuffer(_pinBuffer, instances);

        var frame = new SceneFrameUniforms(
            Camera.GetViewProjection((Camera.CenterX, Camera.CenterY)),
            AnchorX: 0f, AnchorY: 0f,
            UnitsPerMetre: 1f,                          // positions are already map units
            GroundUnitsPerMetre: (float)exaggerationNow,
            LightX: lx, LightY: ly, LightZ: lz,
            // Pins must stay solid wherever they are; the distance fade is for traffic.
            FadeStart: (float)(maxGround * 1e6), FadeEnd: (float)(maxGround * 1e6 + 1),
            // No base shading: a pin is sized in map units rather than metres, so the ramp would
            // mean something different at every zoom, and a pin should stay the colour it was given.
            BaseShadeMetres: 0f,
            // Markers deliberately keep their colour after dark: a pin is a label, not a thing
            // the sun is shining on.
            Daylight: 1f,
            // And for the same reason they are not shadowed. A pin is sized in pixels so that it
            // stays legible; one that goes dark because a tower is between it and the sun reads
            // as a fault rather than as light.
            ReceivesShadows: 0f,
            StyleColouring: BuildingColours.Enabled ? 1f : 0f,
            EyeX: eyeHere.X, EyeY: eyeHere.Y, EyeZ: eyeHere.Z,
            Reflections: Gpu.Reflections,
            SkyR: BackgroundColor.R, SkyG: BackgroundColor.G, SkyB: BackgroundColor.B,
            // And not lit by a lamp either, for the reason directly above.
            LitByLamps: 0f);

        _markerDraws.Clear();
        _markerDraws.Add(new SceneDrawRecord(_pinMesh, _pinBuffer, _markerInstances.Count));
        return DrawSceneWithSky(device, frame, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_markerDraws));
    }

    /// <summary>
    /// Puts each pin on the ground the tiles drew. Retried while elevation is still arriving, and
    /// redone whenever new heights land, but never from inside the draw in a way that asks for
    /// another frame.
    /// </summary>
    private void ResolveMarkerGround()
    {
        // No zeroing branch for terrain-off. Writing 0 then skipping non-null values on re-enable
        // left every pin buried at sea level until something else happened to invalidate them, and
        // with elevation already cached nothing does. Exaggeration is zero with terrain off, which
        // flattens drawing and hit-testing alike, so the heights can simply stay as they were.
        if (!TerrainOptions.Enabled) return;

        foreach (var marker in Markers.Markers)
        {
            if (marker.GroundMetres is not null && !_markerGroundStale) continue;
            marker.GroundMetres = _terrainProvider.SampleHeightMetres(marker.X, marker.Y)
                                  ?? (float)_groundHeightMetres;
        }
        _markerGroundStale = false;
    }

    /// <summary>
    /// The marker under a screen position, or null. Pins hidden behind terrain are rejected: the
    /// depth buffer already hides one behind a ridge, and a pin you cannot see should not answer
    /// a click either.
    /// </summary>
    public MapMarker? MarkerAt(double screenX, double screenY)
    {
        // Nothing that is not drawn may be hit. The markers, the shapes and the scene stand down
        // on the globe, and a pin that answers a click from where it would have been on a plane
        // that is not on screen is worse than one that does not answer at all.
        if (GlobeBlendNow() > 0) return null;

        if (Markers.Count == 0) return null;
        var exaggerationNow = TerrainOptions.Enabled ? TerrainOptions.Exaggeration : 0.0;

        return Markers.HitTest(
            Camera, screenX, screenY,
            exaggeration: exaggerationNow,
            isVisible: _terrainActive ? MarkerIsInFront : null);

        // A pin is in front if the ground struck along that pixel is no nearer to the eye than the
        // pin is. Distances are measured in three dimensions from the eye, not from the view
        // centre: two points equally far from the centre can be on opposite sides of the view, so
        // comparing against the centre rejected pins that were in plain sight.
        bool MarkerIsInFront(MapMarker marker)
        {
            var projector = new GroundProjector(Camera);
            if (!Markers.TryHeadPosition(marker, projector, exaggerationNow, out var hx, out var hy))
                return false;

            var surface = ScreenToSurface(hx, hy);
            if (surface is not { OnTerrain: true } hit) return true;    // nothing known to hide behind

            var (ex, ey, ez) = Camera.Eye;
            var markerZ = MarkerLayer.GroundUnits(marker, Body.UnitScale) * exaggerationNow;

            var toMarker = Distance3(ex, ey, ez, marker.X, marker.Y, markerZ);
            var toGround = Distance3(ex, ey, ez, hit.Point.X, hit.Point.Y, hit.HeightUnits);

            // A pin's own height of slack: the pixel the head draws at looks past the pin to the
            // ground a little beyond its foot, which must not count as hiding it.
            var slack = Markers.PixelHeight * Camera.Resolution * 2;
            return toGround >= toMarker - slack;
        }

        static double Distance3(double ax, double ay, double az, double bx, double by, double bz)
            => Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by) + (az - bz) * (az - bz));
    }

    /// <summary>Call on the GL thread once a context is current. <paramref name="getProcAddress"/> comes from the host.</summary>
    public void InitializeGl(Func<string, IntPtr> getProcAddress) =>
        InitializeGl(GlProcLoader.FromGetProcAddress(getProcAddress));

    /// <summary>Call on the GL thread once a context is current.</summary>
    public void InitializeGl(GL gl) => Initialize(new SilkGlDevice(gl));

    /// <summary>
    /// Starts on any backend. The browser passes a WebGL device here; the desktop overloads above
    /// build a Silk.NET one. Everything above this line is backend-agnostic.
    /// </summary>
    public void Initialize(IGlDevice device)
    {
        _device = device;
        _grid = new TerrainGrid(TerrainOptions.GridResolution);
        device.CreateResources(_grid);
        _base.InitializeGl(device);
        _overlay.InitializeGl(device);
        _vector.InitializeGl(device);
        _night.InitializeGl(device);
        _data.InitializeGl(device);
        _heights = new TileHeightBuffers(device, TextureCacheSize);
        // The palette lives on the device, so a new one has not been told it.
        _palettePending = true;
        // A context has arrived. The preset is due again only if this is a different device from
        // the one it last ran against: a tab switch in Avalonia drops the context and gives the
        // same card back, and re-running would quietly undo everything set since.
        if (_autoPreset != GpuPreset.Off
            && (_autoPresetDevice is null || _autoPresetDevice != DeviceSignature(device.Capabilities)))
        {
            _autoPresetPending = true;
        }
        Initialized?.Invoke(device.Capabilities);
    }

    /// <summary>
    /// The context went away (Avalonia can lose it, e.g. on a device change). Every GL handle is
    /// already invalid, so drop them without calling delete, and rebuild on the next init.
    /// </summary>
    public void HandleContextLost()
    {
        // The handles are gone with the context; zero them so the next frame remakes them.
        _pinMesh = 0; _pinBuffer = 0;
        _treeMeshes = null;
        _modelMeshes.Clear(); _modelBuffers.Clear();
        // The context is gone, so these handles name nothing. Dropped rather than deleted, and
        // the sets themselves are left alone: the caller still owns them and the next device
        // builds their meshes again from the copies they still hold.
        _instanceState.Clear();
        Instances.Retired.Clear();
        BuildingTiles.Forget();
        Scene?.Forget();
        Traffic.Scene?.Forget();
        _trafficOnDevice = null;
        Shapes.Forget();
        _shapeDraws.Clear();
        _base.Forget();
        _overlay.Forget();
        _vector.Forget();
        _night.Forget();
        _data.Forget();
        _heights?.Forget();
        _device?.Forget();
        _heights = null;
        _device = null;
    }

    /// <summary>Releases GL objects while the context is still current.</summary>
    public void ShutdownGl()
    {
        if (_device is not null)
        {
            Scene?.ReleaseResources(_device);
            _trafficOnDevice?.ReleaseResources(_device);
            _trafficOnDevice = null;
            Shapes.ReleaseResources(_device);
            if (_pinMesh != 0) _device.DeleteMesh(_pinMesh);
            if (_pinBuffer != 0) _device.DeleteInstanceBuffer(_pinBuffer);
            if (_treeMeshes is { } treeMeshes)
                foreach (var mesh in treeMeshes) if (mesh != 0) _device.DeleteMesh(mesh);
            foreach (var mesh in _modelMeshes.Values) _device.DeleteMesh(mesh);
            foreach (var buffer in _modelBuffers.Values) _device.DeleteInstanceBuffer(buffer);
            foreach (var state in _instanceState.Values)
            {
                foreach (var mesh in state.Meshes.Values) _device.DeleteMesh(mesh);
                foreach (var buffer in state.Buffers.Values) _device.DeleteInstanceBuffer(buffer);
            }
            BuildingTiles.ShutdownGl();
        }
        _pinMesh = 0; _pinBuffer = 0;
        _treeMeshes = null;
        _modelMeshes.Clear(); _modelBuffers.Clear();
        _instanceState.Clear();
        Instances.Retired.Clear();
        _base.ShutdownGl();
        _overlay.ShutdownGl();
        _vector.ShutdownGl();
        _night.ShutdownGl();
        _data.ShutdownGl();
        _heights?.Dispose();
        _device?.Dispose();
        _heights = null;
        _device = null;
    }

    /// <summary>
    /// Optional graphics-card features: multisampling, anisotropy, GPU timing, VRAM-sized caches.
    ///
    /// All off or conservative by default. Read <see cref="GpuFeatures"/> afterwards to find out
    /// what the context actually honoured — these are the request, not the outcome.
    /// </summary>
    public GpuOptions Gpu { get; }

    /// <summary>
    /// Colour buildings by what they are — housing, shops, works, schools — rather than all the
    /// same, and the colour each of those gets.
    ///
    /// <code>
    /// engine.BuildingColours.Enabled = true;
    /// engine.BuildingColours[BuildingStyle.Industrial] = new ShapeColour(0.9f, 0.8f, 0.3f);
    /// </code>
    ///
    /// <para>There is no building type in the streamed tiles, so what a building is gets read
    /// off what stands on its footprint and what land it sits on, both of which are in the same
    /// tile. That classifies nearly everything in a suburb or an industrial district and about
    /// a third of a dense city centre; the rest stays the colour it has always been.</para>
    /// </summary>
    public BuildingPalette BuildingColours { get; }

    /// <summary>
    /// Pitched roofs on the buildings that look like houses, instead of flat tops on everything.
    ///
    /// <code>
    /// engine.Roofs.Enabled = true;
    /// engine.Roofs.PitchDegrees = 40;    // steeper
    /// </code>
    ///
    /// <para>There is no roof shape in the vector tiles, and in OpenStreetMap itself
    /// <c>roof:shape</c> is on about 7% of buildings with a third of that saying flat. So the
    /// choice is made from shape and size: small, low and simple gets a roof. It will be wrong
    /// about a low flat-roofed office of the right size, and right about a street of houses.</para>
    ///
    /// <para>A roof is geometry, so turning this on after a city has loaded rebuilds its
    /// tiles.</para>
    /// </summary>
    public RoofRules Roofs => BuildingTiles.Roofs;

    /// <summary>
    /// Trees over the wooded and planted ground of the streamed vector tiles.
    ///
    /// Needs a building source, because the areas come out of the same tiles the footprints do.
    /// </summary>
    public TreeOptions Trees => BuildingTiles.Trees;

    /// <summary>
    /// Roads drawn as geometry over the basemap, for the close range at which a raster basemap
    /// cannot draw a kerb or a lane marking. Off by default.
    /// </summary>
    public RoadOptions Roads => BuildingTiles.Roads;

    /// <summary>
    /// Whether the sea, lakes and rivers get a surface of their own, and how it looks.
    ///
    /// What this adds over the basemap's own painting of water is a surface that catches the sky
    /// and the sun from wherever the camera happens to be, which no painted tile can do.
    /// </summary>
    public WaterOptions Water => BuildingTiles.Water;

    /// <summary>How many trees are planted across the resident tiles.</summary>
    public int TreeCount => BuildingTiles.TreeCount;

    /// <summary>
    /// Have the graphics-card settings chosen to suit the device, once a context exists.
    ///
    /// The point of it is that the four hosts do not get the same context — WPF reaches the
    /// desktop driver, Avalonia goes through ANGLE onto Direct3D 11, the web heads are WebGL2
    /// and the Vulkan control is a card of its own — so a set of numbers good on one of them is
    /// a guess on the next. Reading the device and then setting <see cref="Gpu"/> is otherwise
    /// something every host has to write for itself.
    ///
    /// <para>Applied once per device: on the first frame after a context arrives, and again only
    /// if a later context turns out to be a different device. A tab switch in Avalonia drops the
    /// context and hands the same card back, and re-running there would quietly undo everything
    /// set since. Anything set afterwards stands. Setting this property re-arms it and asks for
    /// a frame, so it takes effect at once rather than when the map next happens to redraw.</para>
    ///
    /// <para><see cref="GpuPreset.Off"/> by default: a renderer that quietly changes settings on
    /// you is worse than one that does nothing. <see cref="GpuPresetApplied"/> says when it ran,
    /// and <see cref="GpuFeatures"/> what the context made of it.</para>
    /// </summary>
    public GpuPreset AutoConfigureGpu
    {
        get => _autoPreset;
        set
        {
            if (value == _autoPreset) return;
            _autoPreset = value;
            _autoPresetPending = true;
            // The preset is applied in a frame, and every host draws on demand: without this it
            // sits there doing nothing until something else happens to redraw. The same reason
            // GpuOptions.Changed asks for a frame, and the same path.
            InvalidateRequested?.Invoke();
        }
    }
    private GpuPreset _autoPreset = GpuPreset.Off;
    private bool _autoPresetPending;
    private bool _palettePending = true;

    /// <summary>
    /// The device the preset was last applied to, so a context that comes back the same does not
    /// have the application's own settings taken off it again.
    ///
    /// Avalonia drops the context on a tab switch and gives it back on the way in, which is not
    /// a new device and must not behave like one. Compared by what a policy actually reads;
    /// record equality is no use because Extensions is a set.
    /// </summary>
    private (string Renderer, GpuClass Class, int MaxSamples, float MaxAnisotropy, bool Vram, bool RayQuery, bool Facades)? _autoPresetDevice;

    private static (string, GpuClass, int, float, bool, bool, bool) DeviceSignature(GlCapabilities c) =>
        (c.Renderer, c.DeviceClass, c.MaxSamples, c.MaxAnisotropy,
         c.SupportsGpuMemoryInfo, c.SupportsRayQuery, c.SupportsBuildingFacades);

    /// <summary>The preset last applied by <see cref="AutoConfigureGpu"/>, or Off if none has been.</summary>
    public GpuPreset AppliedGpuPreset { get; private set; } = GpuPreset.Off;

    /// <summary>
    /// Raised on the render thread, just after a preset has written over <see cref="Gpu"/>.
    ///
    /// Anything showing those settings has to be told: the settings changed without the thing
    /// displaying them being touched, and a panel left showing its own old values would both lie
    /// and overwrite the preset the next time anyone moved a slider.
    /// </summary>
    public event Action<GpuPreset>? GpuPresetApplied;

    /// <summary>
    /// A simulated sun. Off by default; when on it drives the light from the time of day and
    /// where on the earth the view is, rather than from the manual azimuth and altitude.
    /// </summary>
    public SunClock Sun { get; } = new();

    /// <summary>Rain or snow around the camera. Off by default; see <see cref="WeatherOptions"/>.</summary>
    public WeatherOptions Weather { get; } = new();

    // How far everything has drifted through the box, kept in doubles and reduced to its
    // fractional part only when it is handed to the card. Carried across frames rather than
    // worked out from a clock, so a frame rendered with no time elapsed — which is every frame
    // the console renderer draws while it waits for tiles — moves nothing.
    private double _weatherPhaseX, _weatherPhaseY, _weatherPhaseZ;

    /// <summary>
    /// Draws the weather, last in the frame and over everything else.
    ///
    /// <para>The box of particles is sized from the view rather than in fixed metres. A
    /// kilometre of rain is invisible from orbit and a hundred metres of it is a white wall at
    /// street level, so the box grows with the ground a pixel covers and a drop keeps the same
    /// few pixels on screen at any zoom.</para>
    ///
    /// <para>It is axis-aligned and centred on what the camera is looking at, not on the eye.
    /// Axis-aligned so that down is down and turning the view does not drag the rain around
    /// with it; on the look-at point because a box centred on the eye is half behind the near
    /// plane, and in the flat orthographic view there is no eye to centre on.</para>
    /// </summary>
    /// <summary>
    /// Every scene pass goes through here so the sky reaches the glass.
    ///
    /// <para>Reflections are worked out per pass but the sky is a property of the frame, and
    /// setting it at each of the seven places a scene pass is raised is seven chances to miss
    /// one -- which would show as a single kind of object reflecting a different sky from the
    /// rest. Set once, here.</para>
    /// </summary>
    private int DrawSceneWithSky(IGlDevice device, in SceneFrameUniforms frame, ReadOnlySpan<SceneDrawRecord> draws)
        => device.DrawScene(
            frame with
            {
                SkyStrength = _skyStrength,
                SkyHaze = (float)Sky.Haze,
                SunX = _skySunX, SunY = _skySunY, SunZ = _skySunZ,
            },
            draws);

    private float _skyStrength;
    private float _skySunX, _skySunY, _skySunZ = 1f;

    /// <summary>
    /// Fills the frame with the atmosphere, before anything else is drawn.
    ///
    /// <para>Skipped in orthographic, where there is no eye to cast rays from and no horizon to
    /// put a sky above: a flat 2D map has a backdrop, not a sky.</para>
    /// </summary>
    /// <summary>
    /// How far the ground is wrapped onto the globe this frame.
    ///
    /// <para>Four passes besides the tiles ask: the sky, the weather, the markers and the shapes.
    /// None of them has been taught the warp - they are drawn against the flat plane, in the
    /// scene pass or in front of it - so above zero they are skipped rather than left floating
    /// beside a planet. A sky is the clearest case: from twenty thousand kilometres up the air
    /// is behind the camera, not in front of it, and painting the frame blue would hide the
    /// space the globe is a disc against.</para>
    /// </summary>
    /// <summary>
    /// How much of the city-lights layer survives at this zoom: 1 where its own texels are at
    /// least as coarse as a screen pixel, 0 once the view is magnifying them fourfold.
    /// </summary>
    private float NightLightsFade()
    {
        var finest = 156543.033928 / (1 << Math.Max(_night.MaxLevel, 0));   // metres a texel
        if (!double.IsFinite(finest) || finest <= 0) return 1f;
        var ground = Camera.Resolution / Camera.UnitsPerMetreAt(Camera.CenterY);
        var t = (ground - finest * 0.25) / (finest * 0.75);
        return (float)Math.Clamp(t, 0.0, 1.0);
    }

    // The camera computes this itself, from the same GlobeOptions, so that geometry taken
    // between frames cannot disagree with the frame about how round the ground is.
    private double GlobeBlendNow() => Camera.GlobeBlend;

    /// <summary>Whoever the data on screen belongs to, so an application can credit them.</summary>
    public string? DataAttribution => _activeData?.Attribution;

    /// <summary>The data field being drawn right now, or null. Read-only; use <c>DataLayers</c>.</summary>
    public MapDataLayer? ActiveDataLayer => _activeData;

    /// <summary>
    /// Settles which registered field belongs on screen and points the raster layer at it.
    ///
    /// <para>Two things can change: which layer applies, and - for a layer drawn from numbers -
    /// the numbers themselves. The first swaps the source, which drops the old tiles with it.
    /// The second cannot, because the source object is the same one: a new forecast would
    /// otherwise reach the screen only where the camera happened to move, with yesterday's
    /// weather left wherever it did not. <see cref="GridFieldSource.Generation"/> is what makes
    /// that visible from here, and clearing the layer is what acts on it.</para>
    /// </summary>
    private void UpdateDataLayer()
    {
        var want = DataLayers.ActiveAt(Camera.GroundResolution);
        if (!ReferenceEquals(want, _activeData))
        {
            _activeData = want;
            _data.SetSource(want?.Source);
            _dataGeneration = want?.GridSource?.Generation ?? -1;
            _dataVersion = want?.Version ?? -1;
            return;
        }
        // Either the numbers behind a grid layer were replaced, or the holder of any layer at
        // all said its tiles are out of date - which is the only way a tile server whose answer
        // moves with the clock, like radar, can be noticed from in here.
        var gridMoved = want?.GridSource is { } g && g.Generation != _dataGeneration;
        var versionMoved = want is not null && want.Version != _dataVersion;
        if (gridMoved || versionMoved)
        {
            _dataGeneration = want?.GridSource?.Generation ?? -1;
            _dataVersion = want?.Version ?? -1;
            _data.RequestClear();
            // The textures are only half of it. A tile the loader could not make from the old
            // numbers is remembered as failed, and a failure outlives the tiles it was about -
            // so without this the parts of a field that were missing once would stay missing
            // however many times the numbers were replaced.
            _data.Loader?.ClearFailures();
        }
    }

    private int DrawSky(IGlDevice device)
    {
        // The sun is wanted either way: glass reflects the sky whether or not the frame is
        // tilted far enough to show any of it, and a tower at noon reflects an overhead sun.
        var (sx, sy, sz) = SunDirectionForSky();
        _skySunX = sx; _skySunY = sy; _skySunZ = sz;
        _skyStrength = Sky.Enabled ? (float)Sky.ReflectionStrength : 0f;
        // Above the atmosphere there is no sky to draw, and a blue frame would hide the planet's
        // own silhouette. The sun direction above is still wanted, so this sits after it.
        if (GlobeBlendNow() > 0) return 0;

        if (!Sky.Enabled || !Camera.HasSize) return 0;
        if (Camera.Projection == ProjectionMode.Orthographic || Camera.EffectivePitch < 1e-9) return 0;

        return device.DrawSky(SkyUniformsNow(sx, sy, sz));
    }

    /// <summary>
    /// The sky's view of the frame: the camera basis scaled so the fragment shader needs one add
    /// per axis, and the sun. Separate from the pass so a test can read it without a device.
    /// </summary>
    public SkyUniforms SkyUniformsNow(float sunX, float sunY, float sunZ)
    {
        var (right, up, forward) = Camera.GetBasis();
        var tanHalf = (float)Math.Tan(MapCamera.DegToRad(Camera.FieldOfView) * 0.5);
        var scaledRight = right * (tanHalf * (float)Camera.AspectRatio);
        var scaledUp = up * tanHalf;
        return new SkyUniforms(
            forward.X, forward.Y, forward.Z, Daylight,
            scaledRight.X, scaledRight.Y, scaledRight.Z, (float)Sky.Haze,
            scaledUp.X, scaledUp.Y, scaledUp.Z, (float)Sky.SunDisc,
            sunX, sunY, sunZ, 1f);
    }

    /// <summary>
    /// Where the sun is for the purpose of drawing the sky, which is not quite where it is for the
    /// purpose of lighting the ground.
    ///
    /// <para>The lighting vector clamps the altitude to stay above the horizon, because a light
    /// from below would shade every slope backwards. The sky needs the real altitude: a sunset is
    /// the sun at zero degrees and twilight is the sun below zero, and clamping them away leaves
    /// a sky that goes from blue to black with no evening in between.</para>
    /// </summary>
    public (float X, float Y, float Z) SunDirectionForSky()
    {
        if (!Sun.Enabled) return TerrainOptions.LightDirection();

        // Asked for here rather than read back from what the lighting last worked out. The stored
        // value is a side effect of a pass that only runs once there is a tile source and a
        // viewport, and a sun that silently falls back to the clamped vector has no sunset in it.
        var (latitude, longitude) = ViewCentreLatLon;
        var angle = Sun.AngleAt(latitude, longitude);
        var az = angle.AzimuthDegrees * Math.PI / 180.0;
        var alt = angle.AltitudeDegrees * Math.PI / 180.0;
        var horizontal = Math.Cos(alt);
        return ((float)(Math.Sin(az) * horizontal), (float)(Math.Cos(az) * horizontal), (float)Math.Sin(alt));
    }

    private int DrawWeather(IGlDevice device, double deltaSeconds)
    {
        if (!Weather.Falling) return 0;
        // The particles live in a box a few tens of metres across that travels with the camera.
        // On the globe the camera is twenty thousand kilometres up, so that box is far smaller
        // than one pixel and every drop is either invisible or a stray mark across the planet.
        if (GlobeBlendNow() > 0) return 0;
        var count = Weather.ParticleCount;
        if (count <= 0) return 0;

        var snow = Weather.Kind == WeatherKind.Snow;

        // The box, in map units: the same space the scene pass draws in, with the camera's
        // centre at the origin.
        var span = Math.Max(Camera.Width, Camera.Height) * Camera.Resolution;
        if (!double.IsFinite(span) || span <= 0) return 0;
        var half = span * 0.65;
        var eye = EyeInSceneSpace();
        var floor = Camera.GroundHeight - half * 0.15;
        var ceiling = Math.Max(eye.Z, Camera.GroundHeight) + half * 0.35;
        var tall = Math.Max(ceiling - floor, half * 0.4);

        // How far it falls in a second, as a fraction of the box. Snow drifts down; rain is
        // gone before you see it move.
        var fallPerSecond = snow ? 0.08 : 0.55;
        var bearing = Weather.WindBearingDegrees * Math.PI / 180.0;
        var windPerSecond = Weather.Wind * fallPerSecond * (snow ? 2.5 : 1.0);

        _weatherPhaseZ -= fallPerSecond * deltaSeconds;
        _weatherPhaseX += Math.Sin(bearing) * windPerSecond * deltaSeconds;
        _weatherPhaseY += Math.Cos(bearing) * windPerSecond * deltaSeconds;
        // Kept small, or the double loses its low bits after a long flight and the rain snaps.
        _weatherPhaseX -= Math.Floor(_weatherPhaseX);
        _weatherPhaseY -= Math.Floor(_weatherPhaseY);
        _weatherPhaseZ -= Math.Floor(_weatherPhaseZ);

        // How far a particle is stretched, in map units. Rain draws as a streak, snow as very
        // nearly a dot, and the shader tells them apart by that alone.
        var alongDrop = tall * (snow ? 0.0012 : 0.055);
        var alongX = -Math.Sin(bearing) * alongDrop * Weather.Wind * 2.0;
        var alongY = -Math.Cos(bearing) * alongDrop * Weather.Wind * 2.0;

        // Width in pixels, turned into normalised device coordinates here so the shader needs
        // no viewport and no aspect ratio of its own.
        var widthPx = snow ? 4.0 : 1.6;
        var halfNdcX = (float)(widthPx / Math.Max(Camera.Width, 1));
        var halfNdcY = (float)(widthPx / Math.Max(Camera.Height, 1));

        // Scaled by daylight, or it glows in the dark.
        var brightness = (float)((snow ? 0.80 : 0.62) * (0.25 + 0.75 * Daylight));

        var uniforms = new WeatherUniforms(
            Camera.GetViewProjection((Camera.CenterX, Camera.CenterY)),
            BoxOriginX: (float)-half, BoxOriginY: (float)-half, BoxOriginZ: (float)floor,
            HalfWidthNdcX: halfNdcX,
            BoxSizeX: (float)(half * 2), BoxSizeY: (float)(half * 2), BoxSizeZ: (float)tall,
            HalfWidthNdcY: halfNdcY,
            PhaseX: (float)_weatherPhaseX, PhaseY: (float)_weatherPhaseY, PhaseZ: (float)_weatherPhaseZ,
            Brightness: brightness,
            AlongX: (float)alongX, AlongY: (float)alongY, AlongZ: (float)alongDrop,
            Count: count);

        return device.DrawWeather(uniforms);
    }

    /// <summary>
    /// How much daylight the last frame was drawn with, 1 by day and 0 at night.
    ///
    /// 1 when the sun is not driving the light, so nothing dims unless it was asked to.
    /// </summary>
    public float Daylight { get; private set; } = 1f;

    private Timer? _sunTimer;
    private double _lastSunAzimuth = double.NaN, _lastSunAltitude = double.NaN;

    /// <summary>
    /// Degrees the sun must move before the view is redrawn.
    ///
    /// Small enough that the shadows creep rather than step, large enough that at one times
    /// speed a still map is not redrawn every frame for an hour.
    /// </summary>
    public double SunRedrawStepDegrees { get; set; } = 0.25;

    private double? _manualAzimuth, _manualAltitude;
    private float? _daylightOverride;

    /// <summary>
    /// Forces the daylight level, for checking what the shaders do with it.
    ///
    /// Only the render checks use this: it lets dusk be stepped through in a few frames instead
    /// of waiting for one, and the thing being checked — that the picture only ever darkens — is
    /// about the shaders rather than about the clock.
    /// </summary>
    public void SetDaylightForTest(float? daylight) => LightLevel = daylight;

    private void OnSunChanged()
    {
        // The two light sliders are the user's setting, not the sun's. Put back on the way out,
        // or switching the sun off at night would leave the map lit from one degree above the
        // horizon for ever.
        if (Sun.Enabled)
        {
            _manualAzimuth ??= TerrainOptions.LightAzimuthDegrees;
            _manualAltitude ??= TerrainOptions.LightAltitudeDegrees;
        }
        else if (_manualAzimuth is { } az && _manualAltitude is { } alt)
        {
            TerrainOptions.LightAzimuthDegrees = az;
            TerrainOptions.LightAltitudeDegrees = alt;
            _manualAzimuth = _manualAltitude = null;
        }

        RestartSunTimer();
        _lastSunAzimuth = _lastSunAltitude = double.NaN;    // force the next frame to apply it
        InvalidateRequested?.Invoke();
    }

    /// <summary>
    /// Wakes the engine often enough for the sun to appear to move.
    ///
    /// Needed because every host draws on demand: with nothing else happening the view would
    /// hold the light it was last drawn with, however fast time was supposed to be running. The
    /// sun covers fifteen degrees an hour, so the interval is whatever makes it cover
    /// <see cref="SunRedrawStepDegrees"/> at the current speed.
    /// </summary>
    private void RestartSunTimer()
    {
        _sunTimer?.Dispose();
        _sunTimer = null;
        if (!Sun.Enabled || Sun.TimeScale <= 0) return;

        var degreesPerRealSecond = 15.0 * Sun.TimeScale / 3600.0;
        var seconds = Math.Clamp(SunRedrawStepDegrees / Math.Max(degreesPerRealSecond, 1e-9), 0.05, 60.0);
        var period = TimeSpan.FromSeconds(seconds);
        _sunTimer = new Timer(_ => InvalidateRequested?.Invoke(), null, period, period);
    }

    /// <summary>
    /// Points the light where the sun is. Returns true when it moved enough to matter.
    /// </summary>
    /// <summary>
    /// Where on the earth the middle of the view is, in degrees.
    ///
    /// Exposed because the sun needs it and so does anything that asks a question about the
    /// place being looked at — when the sun rises there, for one. Working it out again in each
    /// sample is how two copies come to disagree.
    /// </summary>
    public (double Latitude, double Longitude) ViewCentreLatLon =>
        (MercatorElevation.LatitudeDegrees(Camera.CenterY),
         Camera.CenterX / 6378137.0 * 180.0 / Math.PI);

    /// <summary>
    /// Where the sun is, unit length, in the view centre's tangent frame -- east, north, up --
    /// or the zero vector when nothing is following the sun.
    ///
    /// Zero is the signal, not a direction: the shader reads a zero-length vector as "no
    /// terminator" and leaves the frame at <see cref="Daylight"/> everywhere, which is what the
    /// flat map has always done and what a globe with a fixed light should do. Pointing it
    /// straight up instead would put a terminator on the limb of every globe ever drawn, because
    /// a point on the limb is ninety degrees from the view centre whatever the time of day.
    /// </summary>
    private (float X, float Y, float Z) _sunGeo;

    private void ApplySun()
    {
        // A forced daylight is a test holding the whole frame at one value, so the terminator
        // stands down with it -- otherwise the forced number would be true only at the centre.
        if (_daylightOverride is { } forced) { Daylight = forced; _sunGeo = default; return; }
        if (!Sun.Enabled)
        {
            Daylight = 1f;
            _sunGeo = default;
            return;
        }
        var (latitude, longitude) = ViewCentreLatLon;
        var angle = Sun.AngleAt(latitude, longitude);
        TerrainOptions.LightAzimuthDegrees = angle.AzimuthDegrees;
        // The light vector clamps altitude to stay above the horizon; how dark it is below is
        // carried by the daylight scalar instead.
        TerrainOptions.LightAltitudeDegrees = Math.Max(angle.AltitudeDegrees, 1.0);
        Daylight = SunClock.DaylightAt(angle.AltitudeDegrees);
        // The same construction as TerrainOptions.LightDirection, on the UNCLAMPED altitude.
        // That clamp holds the hillshade's light a degree above the horizon so the ground is
        // never lit from underneath; the night side of a globe is precisely where the altitude
        // is negative, so the terminator has to see the part the clamp exists to hide.
        var azr = angle.AzimuthDegrees * Math.PI / 180.0;
        var altr = angle.AltitudeDegrees * Math.PI / 180.0;
        var flat = Math.Cos(altr);
        _sunGeo = ((float)(Math.Sin(azr) * flat), (float)(Math.Cos(azr) * flat), (float)Math.Sin(altr));
        _lastSunAzimuth = angle.AzimuthDegrees;
        _lastSunAltitude = angle.AltitudeDegrees;
    }


    /// <summary>What the backend did with <see cref="Gpu"/> on the last frame.</summary>
    public GpuFeatureReport GpuFeatures => _device?.GpuFeatures ?? GpuFeatureReport.Empty;

    /// <summary>
    /// Draws one frame into the host's framebuffer.
    /// Sizes are physical pixels; <paramref name="pixelDensity"/> converts to the device-independent
    /// units the camera and Mapsui both use.
    /// </summary>
    public FrameStats RenderFrame(int framebuffer, int pixelWidth, int pixelHeight, double pixelDensity, double deltaSeconds)
    {
        if (_device is null || _base.Textures is null)
            return LastFrame = default;

        var device = _device;
        // Before the options are handed over, and outside any render pass: applying a preset
        // changes settings, which asks the host for a frame, and a request raised inside a pass
        // is the one WPF discards.
        if (_palettePending)
        {
            _palettePending = false;
            var rgb = new float[BuildingPalette.Count * 3];
            BuildingColours.CopyTo(rgb);
            device.SetStylePalette(rgb);
        }
        if (_autoPresetPending)
        {
            _autoPresetPending = false;
            if (_autoPreset != GpuPreset.Off)
            {
                AppliedGpuPreset = Gpu.ApplyRecommended(device.Capabilities, _autoPreset);
                _autoPresetDevice = DeviceSignature(device.Capabilities);
                GpuPresetApplied?.Invoke(AppliedGpuPreset);
            }
        }
        device.ApplyGpuOptions(Gpu);
        try
        {
            return RenderFrameCore(device, framebuffer, pixelWidth, pixelHeight, pixelDensity, deltaSeconds);
        }
        finally
        {
            // Runs even when the frame returned early or threw. With multisampling on the drawing
            // went into our own framebuffer, and skipping the resolve would hand the host back a
            // surface we never wrote to — it would show whatever it held before.
            device.EndFrame();
            // A failed resolve left the host with nothing, and an outstanding GPU timing result
            // needs one more frame to be collected. Either way, ask for that frame.
            if (device.TakeNeedsRedraw()) InvalidateRequested?.Invoke();
            RaiseViewChanged();
        }
    }

    private readonly GpuLight[] _gpuLights = new GpuLight[MapLightSet.Capacity];

    /// <summary>
    /// Turns the lights on the map into the three vec4 apiece the shaders read, in the space the
    /// vertex shaders put their world positions in: map units measured from the view centre.
    ///
    /// Heights follow the same rule the scene pass uses for a building, and for the same reason:
    /// the ground a light stands on is drawn with the exaggeration applied, so the elevation gets
    /// the exaggerated scale, while the light's own height above that ground is a real height and
    /// gets the plain one. A lamp on a hill is then above the hill as drawn, at the height it was
    /// given, whatever the exaggeration is set to.
    /// </summary>
    private void UploadLights(IGlDevice device)
    {
        if (!Lights.Enabled || Lights.Count == 0)
        {
            if (_lightsUploaded == 0) return;      // nothing set, nothing to clear
            _lightsUploaded = 0;
            device.SetLights(ReadOnlySpan<GpuLight>.Empty);
            return;
        }

        var units = Camera.UnitsPerMetreAt(Camera.CenterY);
        var groundUnits = units * (TerrainOptions.Enabled ? TerrainOptions.Exaggeration : 0.0);

        var n = 0;
        foreach (var light in Lights.Lights)
        {
            if (n >= _gpuLights.Length) break;
            var dir = light.Direction;
            var colour = light.EffectiveColour;
            var gain = (float)Math.Max(0, light.Intensity);

            // Half the full cone, as a cosine. A cone of 360 or more degrees is a bare lamp:
            // -1 is the cosine of 180 degrees, so nothing is ever outside it.
            var half = Math.Clamp(light.ConeDegrees, 0, 360) * 0.5 * Math.PI / 180;
            var cosOuter = (float)Math.Cos(half);
            // Floored, not merely clamped at zero: with no softness at all the two smoothstep
            // edges are the same number, and smoothstep with equal edges is undefined.
            var cosInner = (float)Math.Cos(half * (1.0 - Math.Clamp(light.EdgeSoftness, 0.02, 0.95)));

            _gpuLights[n++] = new GpuLight(
                X: (float)(light.WorldX - Camera.CenterX),
                Y: (float)(light.WorldY - Camera.CenterY),
                Z: (float)(light.GroundMetres * groundUnits + light.HeightMetres * units),
                RangeUnits: (float)Math.Max(light.RangeMetres * units, 1e-3),
                DirX: dir.X, DirY: dir.Y, DirZ: dir.Z,
                CosOuter: cosOuter,
                R: colour.R * gain, G: colour.G * gain, B: colour.B * gain,
                CosInner: cosInner);
        }

        _lightsUploaded = n;
        device.SetLights(_gpuLights.AsSpan(0, n));
    }

    private int _lightsUploaded;

    private FrameStats RenderFrameCore(IGlDevice device, int framebuffer, int pixelWidth, int pixelHeight, double pixelDensity, double deltaSeconds)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (_base.Textures is null)
            return LastFrame = default;
        var density = pixelDensity <= 0 ? 1.0 : pixelDensity;

        Camera.Width = pixelWidth / density;
        Camera.Height = pixelHeight / density;

        if (Animator.Update(Camera, deltaSeconds))
            InvalidateRequested?.Invoke();

        if (SpinDegreesPerSecond != 0 && deltaSeconds > 0)
        {
            // Clamped: a tab that was in the background hands back a huge delta on its first
            // frame, which would snap the view round instead of turning it. Through Rotate, so
            // that on the globe the planet turns on its axis rather than tipping over.
            Rotate(SpinDegreesPerSecond * Math.Min(deltaSeconds, 0.1));
        }

        // Before anything is drawn, because both passes read them. Resolved into the space the
        // vertex shaders work in here rather than in the shaders, which know nothing of Mercator.
        UploadLights(device);

        // Before the frame rather than in the middle of it, because the sky is the first thing
        // drawn and it needs the daylight level this sun gives. Left where it used to be, the
        // sky ran a frame behind the ground it sits over, which a fast clock makes visible.
        ApplySun();

        // Which data field is on screen, before anything asks for tiles: the answer depends on
        // the resolution, so it has to be settled after the camera has been sized and before the
        // coverage request that will fetch for it.
        UpdateDataLayer();

        // Render into the framebuffer the host owns, which is not necessarily 0.
        var (r, g, b, a) = BackgroundColor;
        device.BeginFrame(framebuffer, pixelWidth, pixelHeight, r, g, b, a);

        // Before the tiles, not after them: a distant tile fades by going transparent, and what
        // shows through has to be drawn already. Masking a late sky by depth would leave the
        // faded band sitting on the clear colour with a step where the two meet.
        SkyDrawn = DrawSky(device) > 0;

        if (_depthBits < 0)
        {
            _depthBits = device.QueryDepthBits(framebuffer);
            // A 16-bit buffer needs a nearer-to-far ratio it can actually resolve.
            if (_depthBits > 0 && _depthBits <= 16) Camera.NearPlaneFactor = 0.05;
        }

        if (!_base.HasSource || !Camera.HasSize)
            return LastFrame = new FrameStats(0, 0, 0, 0, _base.TextureCount, sw.Elapsed.TotalMilliseconds, 0);

        if (_heightClearPending)
        {
            _heights?.Clear();
            _heightClearPending = false;
        }

        // Size the caches to what a full turn of this viewport actually needs.
        var sweep = (int)Math.Round(TileOptions.EffectiveMaxTiles(Camera) * TextureCacheSweepFactor);
        var baseCeiling = TextureCacheSize;
        var overlayCeiling = OverlayCacheSize;
        if (Gpu.SizeCachesFromVideoMemory && device.FreeVideoMemoryMb is { } freeMb && freeMb > 0)
        {
            // The default ceilings are a guess made without knowing the card. Where the driver
            // will say how much memory is free, spend a share of it instead: a full turn of the
            // view wants more tiles than the default holds, and refetching them is the stutter.
            var budgetMb = freeMb * Math.Clamp(Gpu.VideoMemoryBudgetFraction, 0.05, 0.9);
            // Split when an overlay is loaded, because both caches hold tiles of the same size
            // and spending the whole budget twice is how a budget stops being one.
            var shares = 1 + (_overlay.HasSource ? 1 : 0) + (_night.HasSource ? 1 : 0) + (_data.HasSource ? 1 : 0);
            var affordable = (int)(budgetMb * TilesPerMegabyte / shares);
            baseCeiling = Math.Max(baseCeiling, affordable);
            overlayCeiling = Math.Max(overlayCeiling, affordable);
        }
        _base.Capacity = Math.Clamp(sweep, 128, baseCeiling);
        _overlay.Capacity = Math.Clamp(sweep, 128, overlayCeiling);
        _vector.Capacity = Math.Clamp(sweep, 64, VectorCacheSize);

        // Each layer clears and ages its own cache here, on the GL thread with a current context.
        _base.BeginFrame();
        _overlay.BeginFrame();
        _vector.BeginFrame();
        // The city lights and the data field belong here too, and the night layer has been
        // missing since it was added. This is where a layer's pending clear is acted on and
        // where its texture store's frame counter moves, so a layer left out of it never drops
        // a tile it has been told to drop and cannot tell a texture used this frame from one
        // last seen a thousand frames ago. For the data field that was the whole of why a new
        // grid did not reach the screen: the clear was requested and never performed.
        _night.BeginFrame();
        _data.BeginFrame();
        _heights?.BeginFrame();
        if (_heights is not null) _heights.Capacity = _base.Capacity;

        var terrainOn = TerrainOptions.Enabled && _terrainProvider.HasSource && _grid is not null;
        // Picking reads this rather than recomputing the test: a pick must agree with what is
        // on screen, and before the first frame nothing is.
        _terrainActive = terrainOn;

        if (!_seaLevelClampInitialised || _appliedSeaLevelClamp != TerrainOptions.ClampBelowSeaLevelTo)
        {
            // Heights are stored raw, so changing the clamp means every mesh must be rebuilt.
            if (_seaLevelClampInitialised) _heights?.Clear();
            _appliedSeaLevelClamp = TerrainOptions.ClampBelowSeaLevelTo;
            _seaLevelClampInitialised = true;
        }

        // Settle the reference plane onto the ground before selecting tiles: everything from the
        // eye position to the visible footprint is measured from it. The sun was worked out
        // further up, before the sky was drawn.
        UpdateGroundHeight(terrainOn);

        var phase = System.Diagnostics.Stopwatch.StartNew();
        // Selection is a pure function of the camera, the schema and the options, and it is the
        // most expensive thing in a frame. Redo it only when one of those actually changed: a
        // still camera — hovering, waiting for tiles to stream in — then costs nothing.
        // Before the memo key is taken, because selection reads it and the key has to see it move.
        TileOptions.GlobeBlend = Globe.BlendAt(
            Camera.Resolution / Camera.UnitsPerMetreAt(Camera.CenterY));
        var key = SelectionKey.For(Camera, TileOptions, _base.Source!.Schema);
        if (!_hasSelection || !key.Equals(_selectionKey))
        {
            _selected = TilePyramid.Select(Camera, _base.Source!.Schema, TileOptions);
            _selectionKey = key;
            _hasSelection = true;
        }
        var selectMs = phase.Elapsed.TotalMilliseconds; phase.Restart();

        // Upload imagery that arrived since the last frame. Each layer gets its own budget so a
        // burst of overlay tiles cannot starve the basemap, or the other way round.
        int uploadedBase = _base.Upload(MaxUploadsPerFrame);
        int uploadedOverlay = _overlay.Upload(MaxUploadsPerFrame);
        int uploadedVector = _vector.Upload(MaxUploadsPerFrame);
        int uploadedNight = _night.Upload(MaxUploadsPerFrame);
        int uploadedData = _data.Upload(MaxUploadsPerFrame);
        int uploaded = uploadedBase + uploadedOverlay + uploadedVector + uploadedNight + uploadedData;
        if (uploadedBase >= MaxUploadsPerFrame || uploadedOverlay >= MaxUploadsPerFrame
            || uploadedVector >= MaxUploadsPerFrame || uploadedNight >= MaxUploadsPerFrame
            || uploadedData >= MaxUploadsPerFrame)
            InvalidateRequested?.Invoke();
        var uploadMs = phase.Elapsed.TotalMilliseconds; phase.Restart();

        if (terrainOn)
        {
            if (_terrainProvider.Drain() > 0) InvalidateRequested?.Invoke();
            _terrainProvider.Request(_selected);
        }
        var terrainMs = phase.Elapsed.TotalMilliseconds; phase.Restart();

        // Ask each layer for what it still needs. The two keep separate wanted-sets: an overlay
        // that stops shallower resolves to different keys, and cancelling against the basemap's
        // set would drop its in-flight tiles every frame.
        var wantedBase = new HashSet<TileKey>(_selected.Count);
        _base.RequestCoverage(_selected, wantedBase);
        _base.CancelExcept(wantedBase);

        if (_overlay.HasSource)
        {
            var wantedOverlay = new HashSet<TileKey>(_selected.Count);
            _overlay.RequestCoverage(_selected, wantedOverlay);
            _overlay.CancelExcept(wantedOverlay);
        }

        if (_vector.HasSource)
        {
            var wantedVector = new HashSet<TileKey>(_selected.Count);
            _vector.RequestCoverage(_selected, wantedVector);
            _vector.CancelExcept(wantedVector);
        }

        // The cities are only ever drawn where the sun has set, so there is nothing to fetch
        // while the whole frame is in daylight. Daylight is the view centre's; on a globe the
        // night side is in frame well before the middle of the view reaches dusk, which is what
        // the blend test allows for.
        if (_night.HasSource && _night.Opacity > 0
            && (Daylight < 0.999f || (TileOptions.GlobeBlend > 0 && Sun.Enabled)))
        {
            var wantedNight = new HashSet<TileKey>(_selected.Count);
            _night.RequestCoverage(_selected, wantedNight);
            _night.CancelExcept(wantedNight);
        }
        // The data field, whichever one is on screen. Its tiles come and go with the layer, so
        // the request goes out only while one is active and in its band.
        if (_data.HasSource)
        {
            var wantedData = new HashSet<TileKey>(_selected.Count);
            _data.RequestCoverage(_selected, wantedData);
            _data.CancelExcept(wantedData);
        }
        var requestMs = phase.Elapsed.TotalMilliseconds; phase.Restart();

        // Build the draw list. Every tile draws its own extent; a tile still waiting for its own
        // imagery borrows a coarser ancestor's texture through a sub-rectangle rather than letting
        // that ancestor draw its whole quad, which would overlap and z-fight against its siblings.
        var exaggerationNow = terrainOn ? TerrainOptions.Exaggeration : 0.0;
        var draws = new List<TileDrawRecord>(_selected.Count);
        int terrainBuilt = 0;
        int withOverlay = 0;
        int withVector = 0;
        bool terrainWorkRemaining = false;
        foreach (var tile in _selected)
        {
            if (!_base.TryResolve(tile.Key, out var texture, out var colorScale, out var colorU0, out var colorV0))
                continue;                        // nothing to draw for this tile yet

            // A missing overlay tile binds nothing and the shader composites a transparent
            // texture, so the basemap is never held back waiting for roads.
            uint overlayTex = 0;
            float ovScale = 1f, ovU0 = 0f, ovV0 = 0f;
            if (_overlay.HasSource && _overlay.TryResolve(tile.Key, out overlayTex, out ovScale, out ovU0, out ovV0))
                withOverlay++;

            // The same again for Mapsui's vector layers. A tile the source said was empty never
            // arrives, so this resolves to nothing and the shader composites a transparent texture.
            uint vectorTex = 0;
            float vecScale = 1f, vecU0 = 0f, vecV0 = 0f;
            if (_vector.HasSource && _vector.TryResolve(tile.Key, out vectorTex, out vecScale, out vecU0, out vecV0))
                withVector++;

            // And the cities. The source stops at level 8, so at any deeper zoom RasterLayer
            // clamps the key and every tile on screen resolves to the same coarse texture
            // through its own sub-rectangle -- one fetch, not one per tile.
            uint nightTex = 0;
            float niScale = 1f, niU0 = 0f, niV0 = 0f;
            if (_night.HasSource) _night.TryResolve(tile.Key, out nightTex, out niScale, out niU0, out niV0);

            // And the data field, on the same terms as the cities: a grid-drawn field stops at
            // a coarse level and every tile below it borrows the same texture.
            uint dataTex = 0;
            float daScale = 1f, daU0 = 0f, daV0 = 0f;
            if (_data.HasSource) _data.TryResolve(tile.Key, out dataTex, out daScale, out daU0, out daV0);

            uint heightBuffer = 0;
            float skirt = 0f;
            float fallbackHeight = 0f;

            if (terrainOn && _heights is not null)
            {
                // Compare against the level actually available, not the ideal one: otherwise a
                // tile sitting on a coarser elevation tile is rebuilt every single frame and
                // consumes the whole per-frame budget forever.
                if (_terrainProvider.TryGetHeights(tile.Key, out var hs)
                    && !_heights.HasAtLeast(tile.Key, hs.Tile.Key.Level, hs.Neighbours.Mask))
                {
                    if (terrainBuilt < MaxTerrainBuildsPerFrame)
                    {
                        _heights.Upload(tile.Key, _grid!.BuildHeights(hs), hs.Tile.Key.Level, hs.Neighbours.Mask);
                        terrainBuilt++;
                    }
                    else
                    {
                        // Out of budget this frame. Both hosts render on demand, so without
                        // asking for another frame the remaining tiles would stay flat for good.
                        terrainWorkRemaining = true;
                    }
                }

                if (_heights.TryGet(tile.Key, out var buf, out var min, out var max))
                {
                    heightBuffer = buf;
                    skirt = (float)Math.Max(TerrainOptions.MinSkirtMetres,
                                            (max - min) * TerrainOptions.SkirtFactor);
                }
                else
                {
                    // No elevation yet: sit the tile on the reference plane rather than at sea
                    // level, which at Rainier would be kilometres below everything around it.
                    fallbackHeight = (float)_groundHeightMetres;
                }
            }

            var e = tile.Extent;
            // Mercator stretches horizontal distance with latitude; heights must match or relief
            // flattens out towards the poles.
            var units = Camera.UnitsPerMetreAt(e.CenterY) * exaggerationNow;
            draws.Add(new TileDrawRecord
            {
                Texture = texture,
                Overlay = overlayTex,
                HeightBuffer = heightBuffer,
                RectX = (float)(e.MinX - Camera.CenterX), RectY = (float)(e.MinY - Camera.CenterY),
                RectW = (float)e.Width, RectH = (float)e.Height,
                ColorScale = colorScale, ColorU0 = colorU0, ColorV0 = colorV0,
                OverlayScale = ovScale, OverlayU0 = ovU0, OverlayV0 = ovV0,
                UnitsPerMetre = (float)units,
                SkirtDepthMetres = skirt,
                BaseHeightMetres = fallbackHeight,
                Vector = vectorTex,
                VectorScale = vecScale, VectorU0 = vecU0, VectorV0 = vecV0,
                Night = nightTex,
                NightScale = niScale, NightU0 = niU0, NightV0 = niV0,
                Data = dataTex,
                DataScale = daScale, DataU0 = daU0, DataV0 = daV0,
            });
        }

        var buildMs = phase.Elapsed.TotalMilliseconds; phase.Restart();

        // Hillshade reads the same per-vertex slope the displacement uses, so with terrain off
        // — or exaggeration at zero — the slope is zero and the shading is neutral by construction.
        var hillshade = terrainOn ? (float)Math.Clamp(TerrainOptions.HillshadeStrength, 0.0, 1.0) : 0f;
        // Deliberately NOT scaled by daylight here. Fading the strength of each effect
        // separately and then tinting the result is not monotonic: a shadowed pixel at strength
        // 0.8 reads 0.20 by day, 0.34 at mid-twilight and 0.13 at night, so the ground brightens
        // as the sun sets. The shader computes the full daytime colour and mixes that towards
        // night once.
        var (lx, ly, lz) = TerrainOptions.LightDirection();
        var maxGround = Camera.DefaultMaxGroundDistance();
        var globeBlend = TileOptions.GlobeBlend;
        var frameUniforms = new TileFrameUniforms(
            Camera.GetViewProjection((Camera.CenterX, Camera.CenterY)),
            Opacity: 1f,
            OverlayOpacity: _overlay.Opacity,
            Hillshade: hillshade,
            LightX: lx, LightY: ly, LightZ: lz,
            FadeStart: (float)(maxGround * 0.65), FadeEnd: (float)maxGround,
            Daylight: Daylight,
            VectorOpacity: _vector.Opacity,
            Globe: (float)globeBlend,
            // The radius carries the Mercator stretch at the view centre, which is sec(latitude).
            // The sphere's own scale there is cos(latitude), so the two cancel and the warp leaves
            // the middle of the view exactly where it was - the morph rolls the edges over without
            // the map appearing to grow or shrink underneath it.
            //
            // The body's own radius, not the earth's. On the earth the two are the same number
            // and this line reads identically; on Mars, where a metre takes 1.88 map units, using
            // the earth's radius builds a sphere 1.88 times too wide for the ground wrapped onto
            // it - a planet the camera cannot be pulled far enough back to see.
            GlobeRadius: (float)Camera.GlobeRadiusUnits,
            GlobeYr: (float)(Camera.CenterY / GlobeOptions.EarthRadiusMetres),
            GlobeInvR: (float)(1.0 / GlobeOptions.EarthRadiusMetres),
            SunGeoX: _sunGeo.X, SunGeoY: _sunGeo.Y, SunGeoZ: _sunGeo.Z,
            // Nothing to draw if there is no texture to draw it from, whatever the opacity says
            // -- and nothing worth drawing once the view is finer than the source can answer.
            // Black Marble stops at level 8, about 610 metres a texel, so at a street view one
            // texel covers the screen and the city lights become a flat wash of colour over
            // ground that is already drawn in detail. Full strength at 1:1 and above, gone by
            // four times magnification.
            NightOpacity: _night.HasSource ? _night.Opacity * NightLightsFade() : 0f,
            DataOpacity: _activeData is null ? 0f : _activeData.Opacity,
            DataLit: _activeData is { Lit: true } ? 1f : 0f,
            PolarR: Globe.CapColour.R, PolarG: Globe.CapColour.G, PolarB: Globe.CapColour.B);
        var drawn = device.DrawTiles(frameUniforms, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(draws));
        var drawMs = phase.Elapsed.TotalMilliseconds; phase.Restart();

        var sceneInstances = DrawSceneIfVisible(device, deltaSeconds, lx, ly, lz, maxGround);
        sceneInstances += DrawBuildingTiles(device, lx, ly, lz, maxGround);
        sceneInstances += DrawTreeTiles(device, lx, ly, lz, maxGround);
        sceneInstances += DrawShapes(device, lx, ly, lz, maxGround);
        sceneInstances += DrawPlacedModels(device, lx, ly, lz, maxGround);
        sceneInstances += DrawInstanceSets(device, lx, ly, lz, maxGround);
        var markersDrawn = DrawMarkers(device, lx, ly, lz, maxGround);
        // Last, over everything: a drop in front of a tower has to be drawn after it.
        sceneInstances += DrawWeather(device, deltaSeconds);
        var sceneMs = phase.Elapsed.TotalMilliseconds;

        // Falling weather is never a settled view: it has to keep asking for frames or it
        // stops in mid-air the moment nothing else is moving.
        if (terrainWorkRemaining || Weather.Falling) InvalidateRequested?.Invoke();
        _base.Trim();
        _overlay.Trim();
        _vector.Trim();
        _night.Trim();
        _data.Trim();
        _heights?.Trim();

        return LastFrame = new FrameStats(
            _selected.Count, drawn, uploaded,
            // Textures still on their way to the card count as in flight too. Every settle loop
            // in this repository and in anything consuming it waits on this number, and a tile
            // whose pixels have not landed is drawn by its coarser ancestor — so without this a
            // view reads as settled while the picture is still about to change under it.
            // The city lights and the data field belong in this sum as much as the rest. Left
            // out, a settle loop calls the view finished while their tiles are still being
            // fetched - so a render check photographs a field that is still arriving, and an
            // on-demand host draws one frame per tile that lands instead of one at the end.
            // Measured: the field check read 91.73% of its painted half rather than 100, and a
            // live view over Ontario came out in rectangles, which looked like the basemap's
            // fault and was this.
            _base.InFlight + _overlay.InFlight + _vector.InFlight + _terrainProvider.InFlight
                + _night.InFlight + _data.InFlight
                + device.TextureUploadsPending,
            _base.TextureCount, sw.Elapsed.TotalMilliseconds, _overlay.TextureCount, withOverlay,
            new FramePhases(selectMs, uploadMs, terrainMs, requestMs, buildMs, drawMs, sceneMs),
            sceneInstances,
            markersDrawn,
            device.LastGpuMilliseconds,
            _vector.TextureCount, withVector);
    }

    /// <summary>
    /// Rotate the view at this many degrees per second; 0 stops. Lives here rather than in each
    /// host so every one of them — Avalonia, WPF and the browser — spins the same way, driven by
    /// the frame delta they already pass in.
    /// </summary>
    public double SpinDegreesPerSecond { get; set; }

    /// <summary>
    /// Roughly how many tile textures fit in a megabyte of video memory.
    ///
    /// A 256-square RGBA8 tile is 256 KB, and its mipmap chain adds a third again, so about three
    /// to the megabyte. Deliberately an estimate: the point is to turn a free-memory figure into
    /// a cache size of the right order, not to account for memory exactly.
    /// </summary>
    public const double TilesPerMegabyte = 3.0;

    /// <summary>Cap on terrain meshes rebuilt per frame, so a burst of elevation cannot stall one.</summary>
    public int MaxTerrainBuildsPerFrame { get; set; } = 12;

    /// <summary>
    /// Relief shading strength, 0..1. A draw-time uniform: setting it re-lights the view without
    /// rebuilding any mesh, and asks for the frame that on-demand hosts would otherwise not draw.
    /// </summary>
    public double HillshadeStrength
    {
        get => TerrainOptions.HillshadeStrength;
        set
        {
            var v = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(v - TerrainOptions.HillshadeStrength) < 1e-9) return;
            TerrainOptions.HillshadeStrength = v;
            InvalidateRequested?.Invoke();
        }
    }

    /// <summary>
    /// Lamps standing on the map: floodlights, street lights, or the cone a camera can see.
    ///
    /// Over and above the sun, which is a direction for the whole world. Empty and switched off
    /// by default, and then every pass draws exactly what it drew before these existed.
    /// </summary>
    public MapLightSet Lights { get; } = new();

    /// <summary>
    /// How light the whole map is, 0 for night and 1 for full day, or null to let the sun decide.
    ///
    /// The same control the sun uses when it is driving, offered directly: it reaches the ground,
    /// the buildings, the relief shading and the cast shadows together, because they are all the
    /// same daylight. Setting it is what makes a lamp worth having -- a floodlight at noon is
    /// invisible, and the point of one is the dusk.
    /// </summary>
    public float? LightLevel
    {
        get => _daylightOverride;
        set
        {
            var clamped = value is { } v ? Math.Clamp(v, 0f, 1f) : (float?)null;
            if (Nullable.Equals(clamped, _daylightOverride)) return;
            _daylightOverride = clamped;
            if (clamped is { } now) Daylight = now;
            InvalidateRequested?.Invoke();
        }
    }

    /// <summary>Light direction for relief shading. Also uniforms; also no rebuild.</summary>
    public void SetLight(double azimuthDegrees, double altitudeDegrees)
    {
        TerrainOptions.LightAzimuthDegrees = azimuthDegrees;
        TerrainOptions.LightAltitudeDegrees = altitudeDegrees;
        InvalidateRequested?.Invoke();
    }

    /// <summary>
    /// Tracks the ground under the centre of the view, so the eye stays above the terrain and
    /// screen/ground maths stays accurate. The last known height is held while elevation loads,
    /// which stops the view lurching whenever a new tile arrives.
    /// </summary>
    private void UpdateGroundHeight(bool terrainOn)
    {
        if (!terrainOn)
        {
            Camera.GroundHeight = 0;
            Camera.ReliefRange = 0;
            _hasGroundHeight = false;
            return;
        }

        var level = Math.Clamp(ApproximateLevel() - TerrainOptions.LevelOffset, 0, TerrainOptions.MaxLevel);
        _terrainProvider.RequestAt(Camera.CenterX, Camera.CenterY, level);

        // Told what height to look at, the camera is not put on the ground at all.
        //
        // The elevation above is still requested, because the terrain under the view has to be
        // loaded whether or not the camera is riding on it. What is skipped is the easing below,
        // which is a running average over however many frames have been drawn — fine for a
        // window, where the ground arrives tile by tile and a hard jump reads as the world
        // twitching, and wrong for anything that wants the same answer every time it asks.
        if (CameraTargetHeightMetres is { } told)
        {
            _groundHeightMetres = told;
            _hasGroundHeight = true;
            SetGroundAndRelief();
            return;
        }

        var sample = _terrainProvider.SampleHeightMetres(Camera.CenterX, Camera.CenterY);
        if (sample is { } metres)
        {
            // Ease towards the new value: elevation arrives tile by tile and a hard jump reads as
            // the whole world twitching.
            if (_hasGroundHeight)
            {
                if (Math.Abs(metres - _groundHeightMetres) > 0.5)
                {
                    _groundHeightMetres += (metres - _groundHeightMetres) * 0.35;
                    // On-demand hosts stop drawing the moment nothing asks them to, which would
                    // freeze this ease part-way; keep requesting frames until it settles.
                    InvalidateRequested?.Invoke();
                }
                else _groundHeightMetres = metres;
            }
            else _groundHeightMetres = metres;
            _hasGroundHeight = true;
        }

        SetGroundAndRelief();
    }

    /// <summary>
    /// When set, the height in metres the camera looks at, instead of the terrain under it.
    ///
    /// A camera that sits on the ground rises and falls with every hollow and hummock it passes
    /// over, which is not how anything actually flies. Something that wants a steadier line —
    /// the video renderer builds one for a whole flight before it records it — puts the height
    /// here and the terrain stops driving the camera.
    ///
    /// Null, which is the default and what every window uses, leaves the camera on the ground.
    /// </summary>
    public double? CameraTargetHeightMetres { get; set; }

    private void SetGroundAndRelief()
    {
        var units = Camera.UnitsPerMetreAt(Camera.CenterY) * TerrainOptions.Exaggeration;
        Camera.GroundHeight = _groundHeightMetres * units;

        // Allow for peaks and valleys either side of the centre when culling — but the upper
        // relief plane has to stay below the eye. Above it, the rays that should strike the ground
        // escape instead, the visible footprint becomes enormous, and the finite-difference
        // resolution near those points collapses towards zero, so selection demands the finest
        // level everywhere. Measured over Manhattan at 2 m/px and 55 degrees: a fixed 3000 m
        // allowance put the plane 3961 units up with the eye at about 830, and selection went from
        // 67 tiles across levels 16-18 to 220 with 179 of them at level 21, none of which exist.
        var eyeAboveGround = Math.Max(Camera.Distance * Math.Cos(MapCamera.DegToRad(Camera.EffectivePitch)), 1.0);
        Camera.ReliefRange = Math.Min(3000.0 * units, eyeAboveGround * 0.5);
    }

    /// <summary>
    /// Everything tile selection depends on. Ground height and relief range are in here because
    /// they ease towards their target over several frames as elevation arrives, and the selection
    /// genuinely changes while they do.
    /// </summary>
    private readonly record struct SelectionKey(
        double CenterX, double CenterY, double Resolution, double Pitch, double Bearing,
        int Projection, double Width, double Height, double GroundHeight, double ReliefRange,
        double NearPlaneFactor, double FieldOfView,
        int MaxTiles, double QualityBias, double MaxGroundDistanceFactor,
        int MinLevel, int MaxLevelOrNegative, bool ScaleBudget, double MaxBudgetScale,
        int SchemaId, double GlobeBlend)
    {
        public static SelectionKey For(MapCamera c, TileSelectionOptions o, ITileSchema schema) => new(
            c.CenterX, c.CenterY, c.Resolution, c.EffectivePitch, c.Bearing, (int)c.Projection,
            c.Width, c.Height, c.GroundHeight, c.ReliefRange, c.NearPlaneFactor, c.FieldOfView,
            o.MaxTiles, o.QualityBias, o.MaxGroundDistanceFactor, o.MinLevel, o.MaxLevel ?? -1,
            o.ScaleBudgetWithViewport, o.MaxBudgetScale,
            System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(schema),
            // Resolution moves the blend by itself, but switching the globe off at a still camera
            // does not move the resolution, and without this the cut-down selection would stand.
            o.GlobeBlend);
    }

    /// <summary>The imagery level roughly matching the current resolution.</summary>
    private int ApproximateLevel()
    {
        if (_base.Source is null) return 12;
        int best = 0;
        double bestDiff = double.MaxValue;
        foreach (var kv in _base.Source.Schema.Resolutions)
        {
            var diff = Math.Abs(kv.Value.UnitsPerPixel - Camera.Resolution);
            if (diff < bestDiff) { bestDiff = diff; best = kv.Key; }
        }
        return best;
    }

    // ---- input ----------------------------------------------------------------

    /// <summary>
    /// Drags the ground so the point under <paramref name="fromScreen"/> ends up under
    /// <paramref name="toScreen"/>. Done by ray-casting both points, which is correct when tilted;
    /// shifting the centre by pixels times resolution is not.
    /// </summary>
    public bool Drag((double X, double Y) fromScreen, (double X, double Y) toScreen)
    {
        // One terrain pick, then the plane through that hit for both ends. Picking each end
        // against the heightfield independently makes the drag jump: the two hits can land on
        // ground at different elevations, and the difference becomes a spurious pan.
        var hit = ScreenToSurface(fromScreen.X, fromScreen.Y);
        if (hit is null) return false;
        var a = Camera.TryScreenToPlane(fromScreen.X, fromScreen.Y, hit.Value.HeightUnits);
        var b = Camera.TryScreenToPlane(toScreen.X, toScreen.Y, hit.Value.HeightUnits);
        if (a is null || b is null) return false;

        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        if (!WithinDragLeverage(fromScreen, toScreen, Math.Sqrt(dx * dx + dy * dy))) return false;

        MoveCentreEast(-dx);
        MoveCentreNorth(-dy);
        InvalidateRequested?.Invoke();
        return true;
    }

    /// <summary>
    /// Move the view centre east or west, bringing it back inside the world if it left.
    ///
    /// <para>On the globe a drag can go round and round: longitude has no ends, and
    /// <c>TilePyramid</c> moves each tile to the copy nearest the camera, so a centre at 200
    /// degrees east draws perfectly well. The moment the globe goes off, or the camera comes
    /// down to a city, that centre is outside the only world the pyramid has and the map is
    /// blank. Wrapping as we go costs nothing and means there is no such state to be left in.</para>
    /// </summary>
    private void MoveCentreEast(double dx)
    {
        const double world = 2 * Math.PI * GlobeOptions.EarthRadiusMetres;
        var x = Camera.CenterX + dx;
        if (Camera.GlobeBlend > 0)
        {
            // Into [-half, half), the range Web Mercator actually covers.
            x -= Math.Floor((x + world * 0.5) / world) * world;
        }
        Camera.CenterX = x;
    }

    /// <summary>
    /// Move the view centre north or south, holding the globe the size it was.
    ///
    /// <para>On the plane this is <c>CenterY += dy</c> and nothing else. On the globe it cannot
    /// be: both the sphere's radius and the resolution at which the warp runs are measured in
    /// map units at the view centre, and Mercator inflates those by sec(latitude). Dragging from
    /// a fit at 45 degrees up to 80 without this, the planet swells about fourfold and unrolls
    /// back towards a plane as it goes, because the resolution that framed it at 45 is a close
    /// view at 80. Holding <c>Resolution / UnitsPerMetre(CenterY)</c> - the ground metres a
    /// pixel, which is what the blend reads - keeps the globe still while the camera travels
    /// over it.</para>
    ///
    /// <para>The latitude is clamped to Mercator's own limit, because past it there are no tiles
    /// and the stretch runs away: at 89 degrees a map unit is 57 metres of ground.</para>
    /// </summary>
    private void MoveCentreNorth(double dy)
    {
        if (Camera.GlobeBlend <= 0)
        {
            Camera.CenterY += dy;
            return;
        }

        const double limit = Math.PI * GlobeOptions.EarthRadiusMetres;
        var before = Camera.UnitsPerMetreAt(Camera.CenterY);
        Camera.CenterY = Math.Clamp(Camera.CenterY + dy, -limit, limit);
        var after = Camera.UnitsPerMetreAt(Camera.CenterY);
        if (before > 0) Camera.Resolution *= after / before;
    }

    /// <summary>
    /// The most a drag may move the map, as a multiple of what it asked for.
    ///
    /// <para>Ground near the horizon is foreshortened, so a pixel there really does cover more
    /// ground than one near the camera, and a drag that keeps the ground under the finger has to
    /// move further. That is correct, right up until the ray is nearly parallel to the ground and
    /// the answer stops meaning anything: measured on a tilted view, the leverage reaches 23 at
    /// 60 degrees of tilt, 2,000 at 67 and 175,000 at 85, so a ten-pixel drag on the row below
    /// the horizon can throw the map hundreds of kilometres.</para>
    ///
    /// <para>64 leaves every tilt up to 60 degrees exactly as it was, and refuses only the band
    /// closest to the horizon above it -- where the map not moving at all is both predictable and
    /// what already happens one row higher, in the sky.</para>
    /// </summary>
    public double MaxDragLeverage { get; set; } = 64.0;

    private bool WithinDragLeverage((double X, double Y) from, (double X, double Y) to, double moved)
    {
        if (MaxDragLeverage <= 0 || Camera.Resolution <= 0) return true;
        var pixels = Math.Sqrt((to.X - from.X) * (to.X - from.X) + (to.Y - from.Y) * (to.Y - from.Y));
        if (pixels < 1e-9) return true;
        return moved <= pixels * Camera.Resolution * MaxDragLeverage;
    }

    /// <summary>Zooms by a factor, keeping the ground point under the cursor fixed.</summary>
    public void ZoomAt(double factor, double screenX, double screenY, double? minResolution = null, double? maxResolution = null)
    {
        // As with Drag: one terrain pick, then the plane through it, so the anchor before and
        // after the scale change are the same surface rather than two separate hits.
        var hit = ScreenToSurface(screenX, screenY);
        var anchorHeight = hit?.HeightUnits ?? Camera.GroundHeight;
        var anchor = hit is null ? null : Camera.TryScreenToPlane(screenX, screenY, anchorHeight);
        var newRes = Camera.Resolution * factor;
        if (minResolution is { } lo) newRes = Math.Max(newRes, lo);
        if (maxResolution is { } hi) newRes = Math.Min(newRes, hi);
        if (Math.Abs(newRes - Camera.Resolution) < double.Epsilon) return;

        Camera.Resolution = newRes;

        // Not on the globe. The anchor comes from TryScreenToPlane, which intersects the flat
        // ground plane, and once the ground is a sphere that point is not what is under the
        // cursor - at the limb it is wildly not. Worse, the correction moves CenterY, and on the
        // globe that is a change of scale as well as of place, so a wrong anchor would resize
        // the planet on every wheel click. Zooming about the centre is both simpler and right.
        var onGlobe = Camera.GlobeBlend > 0;
        if (anchor is not null && !onGlobe)
        {
            // Put the same ground point back under the cursor after the scale change.
            var after = Camera.TryScreenToPlane(screenX, screenY, anchorHeight);
            if (after is not null)
            {
                var dx = anchor.X - after.X;
                var dy = anchor.Y - after.Y;
                // Bounded as a drag is, and for the same reason: anchored a row below the horizon
                // the two hits are far away and far apart, and the correction is meaningless. The
                // zoom itself still happens; only the re-centring is given up.
                var span = Math.Max(Camera.Width, Camera.Height) * Camera.Resolution;
                if (dx * dx + dy * dy <= span * span)
                {
                    Camera.CenterX += dx;
                    Camera.CenterY += dy;
                }
            }
        }
        InvalidateRequested?.Invoke();
    }

    public void SetPerspective(MapPerspective perspective, bool animate = true, double durationSeconds = 0.45)
    {
        if (animate) Animator.AnimateTo(Camera, perspective, durationSeconds);
        else { Animator.Cancel(); Camera.Apply(perspective); }
        InvalidateRequested?.Invoke();
    }

    /// <summary>
    /// Sets tilt, clamped to <see cref="MapCamera.MaxPitch"/>. Raise that first to allow more;
    /// clamping here is what stops a continuous right-drag from pushing the eye through the ground.
    /// </summary>
    public void SetPitch(double pitch, bool animate = false)
    {
        pitch = Math.Clamp(pitch, 0, Camera.MaxPitch);
        if (animate) Animator.AnimateTo(Camera, pitch: pitch, projection: ProjectionMode.Perspective);
        else
        {
            if (pitch > 0) Camera.Projection = ProjectionMode.Perspective;
            Camera.Pitch = pitch;
        }
        InvalidateRequested?.Invoke();
    }

    public void SetBearing(double bearing, bool animate = false)
    {
        if (animate) Animator.AnimateTo(Camera, bearing: bearing);
        else Camera.Bearing = bearing;
        InvalidateRequested?.Invoke();
    }

    /// <summary>
    /// Turns the view by a relative amount - the gesture itself rather than a destination - and
    /// is what a rotate drag, a pinch-rotate and the idle spin should all go through.
    ///
    /// <para>On the flat map this is <see cref="MapCamera.Bearing"/> and nothing else. On the
    /// globe the bearing is the wrong axis: it rolls the planet about the line of sight, so the
    /// pole swings away from the top of the frame and the earth appears to tip over rather than
    /// to turn. What a globe turns on is its own axis, which from a levelled camera is a change
    /// of longitude - the meridian under the camera moves and a different face of the planet
    /// comes round, which is what spinning a globe looks like.</para>
    ///
    /// <para>Across the morph the two are mixed by the blend, so a drag that starts on the plane
    /// and ends on the planet changes hands without either end jumping. The sign is chosen so
    /// the surface travels with the pointer that asked for it: a positive turn, which rotates
    /// the flat map clockwise, carries the globe's surface the same way across the screen - and
    /// at a bearing of zero that is also the way the earth really turns, west to east, seen
    /// from outside.</para>
    ///
    /// <para>A round planet is never rolled, whatever the bearing is: once the blend is full the
    /// turn moves the meridian and the bearing is left exactly where it was. Scaling the spin by
    /// the cosine of the bearing was tried, so that the surface would follow the pointer at
    /// every bearing, and it is wrong twice over - it leaves the planet barely able to turn
    /// through a third of all bearings, and whatever is not spent on the spin rolls the view
    /// instead, which ratchets: a positive turn only ever raises the bearing, and the control
    /// that asks for this is "Rotate the view", which turns continuously. From bearing 37 at
    /// eight degrees a second that reaches south-up in about half a minute, which is precisely
    /// the tipping-over the spin exists to replace.</para>
    ///
    /// <para>So which way the surface travels on the screen follows the bearing rather than the
    /// other way about: a positive turn always carries the planet eastward past the camera - the
    /// way the earth itself turns - and with north up, which is the ordinary case, that is also
    /// the way the pointer moved.</para>
    /// </summary>
    public void Rotate(double deltaDegrees)
    {
        if (deltaDegrees == 0 || !double.IsFinite(deltaDegrees)) return;
        var spin = Camera.GlobeBlend;
        if (spin < 1.0) Camera.Bearing += deltaDegrees * (1.0 - spin);
        if (spin > 0.0)
        {
            const double world = 2 * Math.PI * GlobeOptions.EarthRadiusMetres;
            MoveCentreEast(-deltaDegrees / 360.0 * world * spin);
        }
        InvalidateRequested?.Invoke();
    }

    /// <summary>
    /// Raises <see cref="ViewChanged"/> as a frame would, without drawing one.
    ///
    /// For checking what listeners do when the camera moves. A frame needs a GL device and a
    /// tile source; what a listener does with a moved view needs neither.
    /// </summary>
    public void RaiseViewChangedForTest() => RaiseViewChanged();

    private void RaiseViewChanged()
    {
        if (ViewChanged is not { } handler) { _viewRaised = false; return; }
        var now = CameraView.Of(Camera);
        // The first frame a listener is attached for always counts: it has no idea where the
        // map is yet, and waiting for the user to move it would leave its overlay in the wrong
        // place until they did.
        if (_viewRaised && !now.DiffersFrom(_lastRaisedView)) return;
        _lastRaisedView = now;
        _viewRaised = true;
        handler(now);
    }

    // ---- framing -------------------------------------------------------------

    /// <summary>
    /// Moves and zooms so that a rectangle of ground fills the view, whatever the tilt and
    /// bearing are.
    ///
    /// Worked out by trying resolutions rather than by arithmetic. At a tilt the ground in view
    /// is a trapezium, not a rectangle, and it is not centred on the camera's own centre either -
    /// so there is no closed form that is right for every pitch. Projecting the rectangle's own
    /// corners and halving the interval is right for all of them, and twenty-four steps take it
    /// from the whole world to a doorstep.
    /// </summary>
    /// <param name="extent">The ground to frame, in world Mercator.</param>
    /// <param name="paddingFraction">
    /// How much of the window to leave clear around it, as a fraction of the window. 0.08 leaves
    /// a margin of 8% on each side.
    /// </param>
    /// <param name="animate">Fly there over <paramref name="durationSeconds"/> instead of cutting.</param>
    /// <param name="durationSeconds">How long the flight takes when <paramref name="animate"/> is set.</param>
    /// <returns>False when the extent is empty or the viewport has no size yet.</returns>
    public bool FitTo(MRect extent, double paddingFraction = 0.08, bool animate = false,
                      double durationSeconds = 0.6)
    {
        if (!Camera.HasSize) return false;
        if (extent.Width <= 0 && extent.Height <= 0) return false;

        var centreX = extent.Centroid.X;
        var centreY = extent.Centroid.Y;
        var padding = Math.Clamp(paddingFraction, 0, 0.45);

        // A probe camera, so nothing that is watching sees the search happen.
        var probe = Camera.Clone();
        probe.Bounds = null;              // the search must not be clamped part way through
        probe.CenterX = centreX;
        probe.CenterY = centreY;

        var marginX = Camera.Width * padding;
        var marginY = Camera.Height * padding;
        bool Fits(double resolution)
        {
            probe.Resolution = resolution;
            var projector = new GroundProjector(probe);
            foreach (var (x, y) in Corners(extent))
            {
                var (sx, sy, visible) = projector.ToScreen(x, y);
                if (!visible) return false;               // behind the eye, or past the horizon
                if (sx < marginX || sx > Camera.Width - marginX) return false;
                if (sy < marginY || sy > Camera.Height - marginY) return false;
            }
            return true;
        }

        // Bracket first: out until it fits, in until it does not.
        var hi = Math.Max(extent.Width, extent.Height) / Math.Max(Camera.Width, Camera.Height);
        if (hi <= 0) hi = Camera.Resolution;
        for (var i = 0; i < 40 && !Fits(hi); i++) hi *= 1.6;
        if (!Fits(hi)) return false;
        var lo = hi / 1024;
        for (var i = 0; i < 24; i++)
        {
            var mid = Math.Sqrt(lo * hi);                 // geometric, because resolution is a scale
            if (Fits(mid)) hi = mid; else lo = mid;
        }

        if (animate)
            Animator.AnimateTo(Camera, centerX: centreX, centerY: centreY, resolution: hi,
                               durationSeconds: durationSeconds);
        else
        {
            Animator.Cancel();
            Camera.CenterX = centreX;
            Camera.CenterY = centreY;
            Camera.Resolution = hi;
        }
        InvalidateRequested?.Invoke();
        return true;

        static IEnumerable<(double X, double Y)> Corners(MRect r)
        {
            yield return (r.MinX, r.MinY);
            yield return (r.MaxX, r.MinY);
            yield return (r.MaxX, r.MaxY);
            yield return (r.MinX, r.MaxY);
            yield return (r.Centroid.X, r.MinY);
            yield return (r.Centroid.X, r.MaxY);
            yield return (r.MinX, r.Centroid.Y);
            yield return (r.MaxX, r.Centroid.Y);
        }
    }

    /// <summary>
    /// <see cref="FitTo(MRect, double, bool, double)"/> given longitudes and latitudes, in
    /// degrees, in any order.
    /// </summary>
    public bool FitToLonLat(double lon1, double lat1, double lon2, double lat2,
                            double paddingFraction = 0.08, bool animate = false,
                            double durationSeconds = 0.6)
    {
        var a = TileRidge.Geo.GeoJson.ToMercator(Math.Min(lon1, lon2), Math.Min(lat1, lat2));
        var b = TileRidge.Geo.GeoJson.ToMercator(Math.Max(lon1, lon2), Math.Max(lat1, lat2));
        return FitTo(new MRect(a.X, a.Y, b.X, b.Y), paddingFraction, animate, durationSeconds);
    }

    /// <summary>Ground coordinate under a screen point, or null above the horizon.</summary>
    /// <summary>
    /// The ground point under a screen position, following the terrain when terrain is drawn.
    /// Null above the horizon, which is a real case on a tilted view.
    /// </summary>
    public MPoint? ScreenToGround(double x, double y)
    {
        // Against whatever is drawn, not always the plane. Every public pick goes through here -
        // the lat/long readout, ShapeAt, the draw tool, the hosts' own pointer listeners - so
        // this is the one place that has to know the ground may be a sphere. Deliberately not
        // the same path as Drag and ZoomAt, which take ScreenToSurface directly: those need an
        // answer on every frame of a gesture, including part way through the morph where there
        // is no honest one, and the flat answer keeps a drag working where null would stop it.
        var blend = Globe.BlendAt(Camera.Resolution / Camera.UnitsPerMetreAt(Camera.CenterY));
        if (blend <= 0) return ScreenToSurface(x, y)?.Point;
        return blend >= 1 ? Camera.TryScreenToGlobe(x, y) : null;
    }

    /// <summary>
    /// The ground point under a screen position, with the surface height there and whether the
    /// heightfield or the flat fallback produced it.
    /// </summary>
    public SurfaceHit? ScreenToSurface(double x, double y)
    {
        if (!_terrainActive) 
        {
            var flat = Camera.TryScreenToGround(x, y);
            return flat is null ? null : new SurfaceHit(flat, Camera.GroundHeight, false);
        }

        return Camera.TryScreenToSurface(x, y, SurfaceHeightUnits, TerrainStepUnits(), MaxPickDistance());
    }

    /// <summary>
    /// Ground elevation in metres at a point in world Mercator, or null where no elevation has
    /// loaded for it. This is the same figure the terrain mesh is built from, so a caller placing
    /// something on the ground and the renderer drawing the ground agree.
    /// </summary>
    public float? GroundMetresAt(double worldX, double worldY)
        => _terrainProvider.SampleHeightMetres(worldX, worldY);

    /// <summary>
    /// Ground height at a projected point in render units — the same quantity the terrain mesh is
    /// drawn at. Points with no elevation loaded fall back to the reference plane, which is what
    /// the mesh itself does rather than dropping to sea level.
    /// </summary>
    private double SurfaceHeightUnits(double worldX, double worldY)
    {
        var metres = _terrainProvider.SampleHeightMetres(worldX, worldY) ?? (float)_groundHeightMetres;
        return metres * Camera.UnitsPerMetreAt(worldY) * TerrainOptions.Exaggeration;
    }

    /// <summary>March step: the elevation raster's own sample spacing at the level in use.</summary>
    private double TerrainStepUnits()
    {
        var level = Math.Clamp(ApproximateLevel() - TerrainOptions.LevelOffset, 0, TerrainOptions.MaxLevel);
        var spacing = _terrainProvider.SampleSpacingUnits(level);
        // No published level: fall back to a step that still crosses the view in bounded time.
        return spacing > 0 ? spacing : Math.Max(Camera.Resolution, 1e-6) * 8;
    }

    private double MaxPickDistance() => Camera.DefaultMaxGroundDistance(TileOptions.MaxGroundDistanceFactor);

    /// <summary>Asks for a redraw. Use after changing the camera directly.</summary>
    public void InvalidateNow() => InvalidateRequested?.Invoke();

    /// <summary>
    /// Drops cached tiles. Safe to call from any thread: the GL part happens on the next frame.
    ///
    /// Rarely what you want: it discards the coarse stand-in tiles too, so the view goes empty
    /// until the network answers. Moving the camera does not need it.
    /// </summary>
    public void ClearCache()
    {
        _base.RequestClear();
        _overlay.RequestClear();
        _vector.RequestClear();
        _heightClearPending = true;
        _terrainProvider.Clear();
        _base.Loader?.ClearFailures();
        _overlay.Loader?.ClearFailures();
        _vector.Loader?.ClearFailures();
        InvalidateRequested?.Invoke();
    }

    /// <summary>
    /// Releases non-GL resources. GL objects are released by <see cref="ShutdownGl"/>, which the
    /// host must call while the context is current; calling GL from here would be unsafe, and the
    /// objects die with the context in any case.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Stopped first: it fires on a pool thread and would otherwise ask a disposed engine for
        // a frame.
        Sun.Moved -= OnSunChanged;
        _sunTimer?.Dispose();
        _sunTimer = null;
        _base.Dispose();
        _overlay.Dispose();
        BuildingTiles.Dispose();
        _terrainProvider.HeightsChanged -= OnTileReady;
        _terrainProvider.Dispose();
        _heights?.Forget();
        _device?.Forget();
        _device = null;
    }
}
