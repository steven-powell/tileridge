using System.Numerics;
using BruTile;
using TileRidge.Gl;
using TileRidge.Terrain;
using TileRidge.Tiles;

namespace TileRidge.Scene;

/// <summary>
/// 3D buildings streamed as vector tiles, so a district of them exists wherever the source has
/// data rather than only where somebody baked a file.
///
/// The baked <see cref="CityScene"/> it sits beside is still the right thing for the traffic and
/// the pedestrians: those need streets, routes and a fixed anchor. This needs none of that — it
/// is footprints and heights, extruded where you happen to be looking.
///
/// Reuses <see cref="TileLoader{T}"/> wholesale, so fetching, retry with backoff, permanent-404
/// handling, cancellation and the disk cache all come for free and behave exactly as they do for
/// imagery. The only new pieces are decoding the tile and turning footprints into a mesh.
/// </summary>
public sealed class BuildingTileLayer : IDisposable
{
    /// <summary>
    /// Whether the buildings are drawn at all.
    ///
    /// Separate from having a source, and deliberately so: clearing the source throws away every
    /// mesh that has streamed in, and anything that wants the buildings back a moment later —
    /// one leg of a flight, a switch in a window — would pay for all of it again. This hides
    /// them and keeps them.
    /// </summary>
    public bool Visible { get; set; } = true;

    /// <summary>
    /// Work out what each building is for while decoding its tile, so it can be coloured by it.
    ///
    /// Off by default because it costs a second decode of the tile's point and land layers and
    /// a point-in-polygon pass, and a renderer that pays for something nobody asked for is
    /// worse than one that waits. The engine turns it on with the palette.
    /// </summary>
    public bool ClassifyBuildings { get; set; }

    /// <summary>
    /// Which buildings get a pitched roof rather than a flat top, and how steep.
    ///
    /// Read while a tile is decoded, so changing it after a city has loaded needs the tiles
    /// dropped — the same as the styles, and for the same reason: a roof is geometry.
    /// </summary>
    public RoofRules Roofs { get; } = new();

    /// <summary>
    /// Trees, planted over the wooded and planted ground of the same tiles.
    ///
    /// Here rather than in a layer of its own because the areas come out of the tile the
    /// footprints already arrived in: a separate layer would fetch and decode every tile a second
    /// time for data it is holding anyway, and would need its own copy of the streaming,
    /// eviction and elevation machinery.
    /// </summary>
    public TreeOptions Trees { get; } = new();

    /// <summary>
    /// Roads drawn as geometry on the ground, from the same tiles the buildings come from.
    ///
    /// A basemap draws roads already; these exist for the range at which it cannot. See
    /// <see cref="RoadOptions"/> for what the widths are and why they are rules rather than
    /// readings.
    /// </summary>
    public RoadOptions Roads { get; } = new();

    /// <summary>Whether the sea, lakes and rivers get a surface of their own, and how it looks.</summary>
    public WaterOptions Water { get; } = new();




    /// <summary>A tile's worth of buildings, decoded and ready to become a mesh.</summary>
    private sealed class Decoded
    {
        public required TileKey Key { get; init; }
        public required Extent Extent { get; init; }
        public required float[] Vertices { get; init; }
        public required uint[] Indices { get; init; }
        public required int Buildings { get; init; }

        /// <summary>How many of them were given a pitched roof.</summary>
        public int Roofed { get; init; }

        /// <summary>How many of them the classifier could say something about.</summary>
        public int Classified { get; init; }
        public required bool NeedsGround { get; init; }

        /// <summary>Tree instances by slot, already in hashed order. Null when none grow here.</summary>
        public SceneInstance[][]? TreeSlotInstances { get; init; }

        /// <summary>Prefix lengths per slot and thinning level, flattened slot-major.</summary>
        public int[]? TreePrefix { get; init; }

        /// <summary>What drawing this tile's trees costs at each thinning level.</summary>
        public int[]? TreeTriangles { get; init; }

        /// <summary>
        /// The model set these instances were packed for. A tile decoded before the set was
        /// swapped and uploaded after it holds slots that mean nothing to the new meshes, so it
        /// is passed over rather than drawn with whatever happens to sit at those indices.
        /// </summary>
        public TreeModelSet? TreeModels { get; init; }

        /// <summary>How many trees stand on this tile, counting each one once.</summary>
        public int TreeCount { get; init; }

        /// <summary>Kept only while the tile is waiting for its elevation, as the footprints are.</summary>
        public List<TreePlant>? Plants { get; init; }
        /// <summary>Kept only while ground is still missing, so the rebuild needs no refetch.</summary>
        public List<TileBuilding>? Footprints { get; init; }

        /// <summary>The tile's road surface, one mesh per colour. Null when none is drawn.</summary>
        public RoadBand[]? RoadBands { get; init; }

        /// <summary>One band for all the water in this tile, or null where there is none.</summary>
        public RoadBand[]? WaterBands { get; init; }

        /// <summary>Held for a rebuild, exactly as the road centrelines are.</summary>
        public List<TileWater>? WaterBodies { get; init; }
        public int WaterTileExtent { get; init; }

        /// <summary>Centrelines kept for a rebuild, as the footprints are.</summary>
        public List<TileRoad>? RoadLines { get; init; }
        public List<TileRoadArea>? RoadAreas { get; init; }

        /// <summary>The road layer's own coordinate extent, which need not match the buildings'.</summary>
        public int RoadTileExtent { get; init; }

        /// <summary>
        /// What each footprint is for, kept beside them for the same reason.
        ///
        /// A tile whose elevation has not arrived is rebuilt from its stored footprints rather
        /// than fetched again — and the classification comes from layers of the tile that are
        /// not stored, so without this the rebuild loses it and the buildings turn grey the
        /// moment their ground arrives.
        /// </summary>
        public BuildingStyle[]? Styles { get; init; }

        /// <summary>
        /// Which footprints belong to the same building, kept beside them for the same reason as
        /// the styles: it is read out of the tile's hidden outlines, which are not stored, and a
        /// rebuild without it would put a glass skin on every setback tower whose ground arrived.
        /// </summary>
        public BuildingSites? Sites { get; init; }
        public int TileExtent { get; init; }

        /// <summary>Roads through this tile, in world Mercator. Null unless streets were asked for.</summary>
        public List<Mapsui.MPoint[]>? Streets { get; init; }

        /// <summary>Where this tile's buildings stand, so a click can be answered. See
        /// <see cref="BuildingPickTile"/> for why this is not the footprints.</summary>
        public BuildingPickTile? Picking { get; init; }
    }

    private sealed class Resident
    {
        public uint Mesh;
        public uint InstanceBuffer;
        public TileKey Key;
        public Extent Extent;
        public int Buildings;
        public int Roofed;
        public int Classified;
        public long LastUsed;
        /// <summary>Elevation was not available when this was built, so it will be rebuilt.</summary>
        public bool Provisional;
        /// <summary>The terrain version at the last ground attempt. Equal to the current version
        /// means nothing has changed since, so retrying would produce the same mesh.</summary>
        public long GroundVersion = -1;
        /// <summary>The summed elevation level across this tile's probe grid at the last attempt,
        /// counting -1 where there was none. A retry is only worth its triangulation if the sum
        /// has risen - which it does both when more of the tile resolves and when what has
        /// resolved gets finer.</summary>
        public int GroundLevels = int.MinValue;
        /// <summary>Set once the ground under every probe point is as fine as the source goes,
        /// at which point the rebuild material below is let go.</summary>
        public bool GroundIsFinal;
        /// <summary>Held while the ground under this tile could still change; dropped once it is
        /// as fine as the source can give.</summary>
        public List<TileBuilding>? Footprints;
        public BuildingStyle[]? Styles;
        public BuildingSites? Sites;
        public int TileExtent;
        /// <summary>One mesh and one instance buffer per colour of road surface.</summary>
        public uint[]? RoadMeshes;
        public uint[]? RoadBuffers;
        public uint[]? WaterMeshes;
        public uint[]? WaterBuffers;
        public List<TileWater>? WaterBodies;
        public int WaterTileExtent;
        /// <summary>Held for a rebuild, exactly as the footprints are.</summary>
        public List<TileRoad>? RoadLines;
        public List<TileRoadArea>? RoadAreas;
        public int RoadTileExtent;
        public List<Mapsui.MPoint[]>? Streets;
        /// <summary>Kept for the life of the tile, unlike the rebuild material above.</summary>
        public BuildingPickTile? Picking;
        public uint[]? TreeBuffers;
        public int[]? TreePrefix;
        public int[]? TreeTriangles;
        public TreeModelSet? TreeModels;
        public int TreeCount;
        public List<TreePlant>? Plants;
    }

    private readonly Action _onReady;
    private readonly Dictionary<TileKey, Resident> _resident = new();
    private readonly Queue<Decoded> _pending = new();
    /// <summary>
    /// The keys in <see cref="_pending"/>, so a tile waiting to be built is not asked for again.
    ///
    /// Build takes more decoded tiles off the loader than it uploads in one frame, and in between
    /// a tile is in neither the loader's ready set nor <see cref="_resident"/>. Without this it
    /// looks missing and is refetched — the same hole the loader's own ready set exists to close.
    /// </summary>
    private readonly HashSet<TileKey> _queued = new();
    /// <summary>
    /// Tiles being re-triangulated on a worker right now.
    ///
    /// The rebuild used to run on the GL thread, inside the frame. Measured over a cold pan across
    /// Manhattan that cost up to 120 ms in a single frame, against 7.5 ms to upload a mesh that was
    /// triangulated on a worker — the same work, just on the thread that has to finish the frame.
    /// A dense tile can hold 6,873 footprints and every one of them is ear-clipped and extruded.
    /// </summary>
    private readonly HashSet<TileKey> _rebuilding = new();
    /// <summary>Tiles whose rebuild produced no mesh, for the GL thread to stop reconsidering.</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<TileKey> _rebuiltEmpty = new();
    /// <summary>Bumped when the source changes, so a rebuild in flight from the old one is dropped.</summary>
    private int _generation;
    private readonly object _pendingLock = new();
    private long _tick;

    private TileLoader<Decoded>? _loader;
    private ITileSchema? _schema;
    private IGlDevice? _device;
    private Func<double, double, float?>? _sampleGround;

    // Where the build time goes. A build runs off the frame, so none of it shows in FramePhases,
    // and in the browser that is exactly the time the map is frozen for. See BuildStats.
    private readonly BuildCounters _counters = new();


    /// <summary>
    /// What the tile builds have cost since <see cref="ResetBuildStatistics"/>. Accumulated across
    /// every build, on whatever thread ran it.
    /// </summary>
    public BuildStats BuildStatistics
    {
        get
        {
            const double Ms = (double)TimeSpan.TicksPerMillisecond;
            return new BuildStats(
                (int)Interlocked.Read(ref _counters.Builds),
                Interlocked.Read(ref _counters.BuildingTicks) / Ms,
                Interlocked.Read(ref _counters.TreeTicks) / Ms,
                Interlocked.Read(ref _counters.RoadTicks) / Ms,
                Interlocked.Read(ref _counters.WaterTicks) / Ms,
                Interlocked.Read(ref _counters.TotalTicks) / Ms,
                Interlocked.Read(ref _counters.WorstTicks) / Ms,
                RoadMesh.GroundSamples,
                (int)Interlocked.Read(ref _rebuildCount));
        }
    }

    /// <summary>Zeroes the build counters, so a measurement can cover a known stretch of time.</summary>
    public void ResetBuildStatistics()
    {
        Interlocked.Exchange(ref _counters.Builds, 0);
        Interlocked.Exchange(ref _counters.BuildingTicks, 0);
        Interlocked.Exchange(ref _counters.TreeTicks, 0);
        Interlocked.Exchange(ref _counters.RoadTicks, 0);
        Interlocked.Exchange(ref _counters.WaterTicks, 0);
        Interlocked.Exchange(ref _counters.TotalTicks, 0);
        Interlocked.Exchange(ref _counters.WorstTicks, 0);
        RoadMesh.ResetStatistics();
    }

    public BuildingTileLayer(Action onReady) => _onReady = onReady;

    /// <summary>
    /// The level buildings are fetched at. One fixed level, overzoomed when you go closer: the
    /// free sources publish buildings to 14 and no further, and selecting per-view would mean
    /// refetching the same footprints at every zoom for no extra detail.
    /// </summary>
    public int Level { get; set; } = 14;

    /// <summary>How many tiles of buildings to keep. Each is a mesh, so this is real memory.</summary>
    public int Capacity { get; set; } = 48;

    /// <summary>Meshes built per frame. Triangulating a dense tile is not free.</summary>
    public int MaxBuildsPerFrame { get; set; } = 2;

    /// <summary>
    /// Mesh floats this layer will hand to the driver in one frame, before leaving the rest for the
    /// next one. One oversized tile is always uploaded anyway, or a tile bigger than the budget
    /// would never arrive at all.
    ///
    /// Counting tiles is the wrong unit. A quiet tile is a few thousand floats and costs nothing;
    /// a dense one is 2.6 million — about 10 MB — and <c>CreateMesh</c> takes 22 to 30 ms on it,
    /// measured over central Manhattan. Two of those in a frame is a 60 ms stutter, and two small
    /// ones are free, so the cap has to be on size rather than on how many.
    /// </summary>
    public int MaxMeshFloatsPerFrame { get; set; } = 1_200_000;

    /// <summary>Buildings below this many metres are skipped: at a city view they are noise.</summary>
    public float MinHeightMetres { get; set; } = 2f;

    /// <summary>
    /// Whether to read the roads out of each tile as well as the buildings.
    ///
    /// Off by default, and deliberately: the transportation layer is one of the biggest in a
    /// planet tile, and decoding it costs real time on the browser's single thread. Nothing asks
    /// for it unless traffic is wanted away from the baked district.
    /// </summary>
    public bool KeepStreets { get; set; }

    public bool HasSource => _loader is not null;
    public int ResidentTiles => _resident.Count;
    public int BuildingCount { get { int n = 0; foreach (var r in _resident.Values) n += r.Buildings; return n; } }

    /// <summary>How many resident buildings were given a pitched roof rather than a flat top.</summary>
    public int RoofedCount { get { int n = 0; foreach (var r in _resident.Values) n += r.Roofed; return n; } }

    /// <summary>
    /// How many resident buildings the classifier could place.
    ///
    /// Worth exposing because it is the number that silently falls to zero if the styles are
    /// lost — which is what a tile rebuilt for its elevation used to do.
    /// </summary>
    public int ClassifiedCount { get { int n = 0; foreach (var r in _resident.Values) n += r.Classified; return n; } }
    public int InFlight => _loader?.InFlightCount ?? 0;
    public long RequestCount => _loader?.RequestCount ?? 0;
    public long NotFoundCount => _loader?.NotFoundCount ?? 0;

    /// <summary>
    /// True while there is building work a further frame would actually advance.
    ///
    /// Provisional tiles only count while the elevation under them has moved since their last
    /// attempt. Counting every provisional tile kept this true forever whenever one of them was
    /// waiting on ground that was never coming, so the host re-rendered at full rate on a view
    /// nobody was touching.
    /// </summary>
    public bool WorkRemaining
    {
        get
        {
            lock (_pendingLock) if (_pending.Count > 0 || _rebuilding.Count > 0) return true;

            var version = GroundVersion?.Invoke() ?? long.MinValue;
            foreach (var r in _resident.Values)
            {
                if (r.GroundVersion == version) continue;
                if (r.Footprints is not null || r.RoadLines is not null || r.Plants is not null
                    || r.WaterBodies is not null) return true;
            }
            return false;
        }
    }

    public void SetSource(ITileByteSource? source) => SetSource(source, disposeOld: true);

    private void SetSource(ITileByteSource? source, bool disposeOld)
    {
        // Disposing the loader disposes the source with it: the layer is handed ownership and a
        // source outliving its layer would leak its HttpClient. A reload keeps the same source,
        // so it must not take that path — doing so left a new loader fetching through a disposed
        // source, where every request went out and nothing ever came back.
        if (disposeOld) _loader?.Dispose();
        _loader = null;
        _schema = null;
        lock (_pendingLock)
        {
            _pending.Clear();
            _queued.Clear();
            _rebuilding.Clear();
            _generation++;          // anything still triangulating belongs to the old source
        }
        _clearPending = true;

        _source = source;
        if (source is null) return;
        _schema = source.Schema;
        _loader = new TileLoader<Decoded>(source, DecodeTile, maxConcurrentRequests: 4);
        _loader.TileReady += _onReady;
    }

    /// <summary>
    /// Throws away every decoded tile and fetches them again, keeping the source.
    ///
    /// Needed when <see cref="KeepStreets"/> changes: a tile decoded without its roads cannot
    /// grow them later, because the bytes they were in are long gone. The tiles themselves are
    /// in the disk cache, so this costs decoding rather than another round of downloads.
    /// </summary>
    public void Reload()
    {
        if (_source is not null) SetSource(_source, disposeOld: false);
    }

    private ITileByteSource? _source;

    private bool _clearPending;

    /// <summary>
    /// Turns tile bytes into vertices, off the GL thread.
    ///
    /// Ground elevation is baked into each vertex here rather than applied as a uniform, because
    /// the buildings in one tile stand on ground that varies across it. When elevation has not
    /// arrived the tile is still built and marked provisional, so something is drawn now and the
    /// right thing is drawn shortly after.
    /// </summary>
    private Decoded? DecodeTile(TileKey key, byte[] bytes)
    {
        if (bytes.Length == 0 || _schema is null) return null;
        if (!TilePyramid.TryGetExtent(_schema, key, out var extent)) return null;

        var outlines = new List<TileSite>();
        var buildings = VectorTileReader.ReadBuildings(bytes, out var tileExtent, outlines);
        // Which of those footprints are parts of one building, from the outlines the schema marks
        // hide_3d. Grouped here, off the GL thread, with everything else about the tile. The rules
        // are in metres, so the grouping needs the tile's own scale: one tile unit is a different
        // number of metres at every zoom level and every latitude.
        var sites = outlines.Count > 0
            ? new BuildingSites(outlines, buildings, MetresPerTileUnit(extent, tileExtent))
            : BuildingSites.None;
        // What each building is for, from the tenants and the land in this same tile. Decoded
        // here, off the GL thread, with everything else about the tile; the join is a few
        // milliseconds on a dense tile and would be a stutter on the thread that draws.
        BuildingStyle[]? styles = null;
        if (ClassifyBuildings && buildings.Count > 0)
        {
            var (points, areas) = VectorTileReader.ReadLandUse(bytes, out _);
            if (points.Count > 0 || areas.Count > 0)
                styles = BuildingClassifier.Classify(buildings, points, areas);
        }
        List<Mapsui.MPoint[]>? streets = null;
        if (KeepStreets)
        {
            var local = VectorTileReader.ReadStreets(bytes, out var streetExtent);
            if (local.Count > 0 && streetExtent > 0)
                streets = ToWorld(local, extent, streetExtent);
        }
        // Read before the trees are planted, and whenever either of them wants it. Trees have to
        // keep out of lakes whether or not the water is being drawn: a wood with a lake in it is
        // a wood with a lake in it either way, and tying the one to the other would mean turning
        // a surface on to stop trees standing in it.
        List<TileWater>? waterBodies = null;
        var waterTileExtent = 0;
        if (Water.Enabled || Trees.Enabled)
        {
            var read = VectorTileReader.ReadWater(bytes, out waterTileExtent);
            if (waterTileExtent > 0 && read.Count > 0) waterBodies = read;
        }

        List<TreePlant>? plants = null;
        if (Trees.Enabled)
        {
            var green = VectorTileReader.ReadGreenery(bytes, out var greenExtent);
            if (green.Count > 0 && greenExtent > 0)
            {
                var planted = new List<TreePlant>();
                TreeScatter.Plant(green, greenExtent, MetresPerTileUnit(extent, greenExtent),
                    MercatorElevation.LatitudeDegrees(extent.CenterY), Trees,
                    TreeScatter.Hash(0x5BD1E995u, key.Col, key.Row) ^ (uint)key.Level,
                    planted, waterBodies, waterTileExtent);
                // Already sorted by hashed order and trimmed to the cap by the scatter, which is
                // what lets a prefix of a slot be drawn as an even sample of the wood.
                if (planted.Count > 0) plants = planted;
            }
        }

        List<TileRoad>? roadLines = null;
        List<TileRoadArea>? roadAreas = null;
        var roadTileExtent = 0;
        if (Roads.Enabled)
        {
            var areas = new List<TileRoadArea>();
            var read = VectorTileReader.ReadRoads(bytes, out roadTileExtent, areas);
            if (roadTileExtent > 0 && (read.Count > 0 || areas.Count > 0))
            {
                roadLines = read;
                roadAreas = areas;
            }
        }

        // A tile with roads and no buildings is an ordinary thing outside a city centre, and its
        // roads are still worth having. So is a tile that is nothing but forest, or open sea.
        if (buildings.Count == 0 && streets is null && plants is null
            && roadLines is null && !(Water.Enabled && waterBodies is not null)) return null;
        if (tileExtent <= 0) tileExtent = 4096;
        return Build(key, extent, buildings, tileExtent, sites, streets, styles, plants,
                     roadLines, roadAreas, roadTileExtent, waterBodies, waterTileExtent);
    }

    /// <summary>
    /// Turns footprints into a mesh. Split out from decoding so a tile built before its elevation
    /// arrived can be rebuilt from the footprints it already has, rather than fetched again.
    /// </summary>
    /// <summary>
    /// The ring in metres rather than map units.
    ///
    /// Mercator units stretch with latitude, so a rule about how big a house is has to be asked
    /// in metres or it means something different in Toronto from Quito.
    ///
    /// The buffer is passed in rather than held on this object. It was a field once, for one
    /// tile's worth of reuse, and tiles are decoded on whatever thread the loader finishes them
    /// on: two at a time wrote over each other's rings, the rule saw nonsense, and a street of
    /// houses came out as no buildings at all. A field on a type whose work is not single
    /// threaded is a bug waiting for a second core.
    /// </summary>
    /// <summary>
    /// Ground metres to one tile coordinate unit, at this tile's own latitude. The facade rules
    /// are written in metres, and a tile unit is a different number of them at every zoom level
    /// and every latitude.
    /// </summary>
    private static double MetresPerTileUnit(Extent extent, int tileExtent) =>
        extent.Width / Math.Max(tileExtent, 1) / MercatorElevation.UnitsPerMetre(extent.CenterY);

    private static IReadOnlyList<Vector2> MetresRing(
        List<Vector2> into, List<Vector2> ring, double unitsPerMetre)
    {
        into.Clear();
        var inv = (float)(1.0 / Math.Max(unitsPerMetre, 1e-9));
        foreach (var p in ring) into.Add(p * inv);
        return into;
    }

    /// <summary>
    /// Tile-local line coordinates to world Mercator.
    ///
    /// Tile rows run north to south, so y is flipped — the same flip the footprints get, and the
    /// one thing here that silently puts everything in the wrong place if it is forgotten.
    /// </summary>
    private static List<Mapsui.MPoint[]> ToWorld(List<Vector2[]> lines, Extent extent, int tileExtent)
    {
        var scaleX = extent.Width / tileExtent;
        var scaleY = extent.Height / tileExtent;
        var result = new List<Mapsui.MPoint[]>(lines.Count);
        foreach (var line in lines)
        {
            var world = new Mapsui.MPoint[line.Length];
            for (var i = 0; i < line.Length; i++)
                world[i] = new Mapsui.MPoint(extent.MinX + line[i].X * scaleX,
                                             extent.MaxY - line[i].Y * scaleY);
            result.Add(world);
        }
        return result;
    }

    /// <summary>
    /// Files one build's phase times. Called before the early return for an empty tile, because a
    /// tile that produced nothing still cost whatever it cost to find that out.
    /// </summary>
    private void Record(long started, long afterBuildings, long afterTrees, long afterRoads,
                        long afterWater)
    {
        // Stopwatch ticks are not TimeSpan ticks on every platform, so convert once here and
        // keep the counters in TimeSpan ticks, which is what BuildStatistics divides down.
        static long Ticks(long from, long to) =>
            (long)((to - from) * (TimeSpan.TicksPerSecond / (double)System.Diagnostics.Stopwatch.Frequency));

        var total = Ticks(started, afterWater);
        Interlocked.Increment(ref _counters.Builds);
        Interlocked.Add(ref _counters.BuildingTicks, Ticks(started, afterBuildings));
        Interlocked.Add(ref _counters.TreeTicks, Ticks(afterBuildings, afterTrees));
        Interlocked.Add(ref _counters.RoadTicks, Ticks(afterTrees, afterRoads));
        Interlocked.Add(ref _counters.WaterTicks, Ticks(afterRoads, afterWater));
        Interlocked.Add(ref _counters.TotalTicks, total);
        _counters.Worst(total);
    }

    private Decoded? Build(TileKey key, Extent extent, List<TileBuilding> buildings, int tileExtent,
                           BuildingSites sites,
                           List<Mapsui.MPoint[]>? streets = null, BuildingStyle[]? styles = null,
                           List<TreePlant>? plants = null,
                           List<TileRoad>? roadLines = null, List<TileRoadArea>? roadAreas = null,
                           int roadTileExtent = 0,
                           List<TileWater>? waterBodies = null, int waterTileExtent = 0)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var mesh = new MeshBuilder();
        var picking = new BuildingPickBuilder();
        var sample = _sampleGround;
        bool anyMissing = false;
        int kept = 0;
        var ring = new List<Vector2>();
        // Local, so two tiles decoding at once cannot share it.
        var metresRing = new List<Vector2>();
        int roofed = 0, classified = 0;

        // Metres to map units, at this tile's own latitude: a building's height is in metres and
        // the renderer draws in Mercator-stretched units, as everything else here does.
        var unitsPerMetre = MercatorElevation.UnitsPerMetre(extent.CenterY);
        var metresPerTileUnit = MetresPerTileUnit(extent, tileExtent);
        var scaleX = extent.Width / tileExtent;
        var scaleY = extent.Height / tileExtent;

        for (var index = 0; index < buildings.Count; index++)
        {
            var building = buildings[index];
            if (building.HeightMetres < MinHeightMetres) continue;
            if (!VectorTileReader.IsOwnedByTile(building.Ring, tileExtent)) continue;

            // Into every vertex of this building and no other. A tile is one mesh drawn as one
            // instance, so this is the only channel through which one building can differ from
            // its neighbours.
            //
            // The low three bits are the style, which the shaders use as a palette index; the
            // next three are the facade variant. Three bits for the style rather than seven,
            // because the palette has eight entries and anything above that reads off the end
            // of it.
            var style = styles is not null && index < styles.Length ? styles[index] : BuildingStyle.Unknown;

            ring.Clear();
            double cx = 0, cy = 0;
            foreach (var p in building.Ring)
            {
                // Tile rows run north to south, so y is flipped on the way out.
                var wx = extent.MinX + p.X * scaleX;
                var wy = extent.MaxY - p.Y * scaleY;
                ring.Add(new Vector2((float)(wx - extent.MinX), (float)(wy - extent.MinY)));
                cx += wx; cy += wy;
            }
            if (ring.Count < 3) continue;
            cx /= ring.Count; cy /= ring.Count;

            // Measured from the building, not from a list the loop happens to have filled. It
            // used to be taken from `ring` before `ring` was refilled, which read the previous
            // footprint: every building wore its neighbour's facade, and the first in a tile was
            // measured as having no area at all. Taking it from `building` makes that impossible
            // rather than merely fixed.
            var site = sites.SiteOf(building.Ring);
            var shape = BuildingSites.Measure(building, metresPerTileUnit) with
            {
                SiteFloorplateMetres = site.FloorplateMetres,
                SiteIsGlass = site.AllGlass,
            };
            var variant = FacadeVariants.For(shape, style);
            mesh.Style = (float)style % MeshBuilder.StyleCount
                       + (float)variant * MeshBuilder.VariantScale;
            // Bays and storeys in map units, because the rings are. The mesh builder divides
            // each wall into a whole number of them so a pane starts at every corner.
            mesh.BayMetres = (float)(FacadeVariants.BayMetres(variant) * unitsPerMetre);
            mesh.StoreyMetres = (float)(FacadeVariants.StoreyMetres(variant) * unitsPerMetre);

            var ground = sample?.Invoke(cx, cy);
            if (ground is null) anyMissing = true;
            mesh.Ground = ground ?? 0f;

            // Heights go in as map units so the shader's own unitsPerMetre of 1 leaves them alone;
            // the ground term keeps its metres and picks up the exaggeration separately.
            var baseZ = (float)(building.MinHeightMetres * unitsPerMetre);
            var tall = (float)((building.HeightMetres - building.MinHeightMetres) * unitsPerMetre);

            // The rule works in metres, because "a house is under fourteen metres and under six
            // hundred square" means nothing in Mercator units, which stretch with latitude.
            var roof = Roofs.For(MetresRing(metresRing, ring, unitsPerMetre),
                building.HeightMetres, building.MinHeightMetres);
            // Counted from what was built, not from the rule saying yes. The fallback to a
            // flat top is silent by design, and counting intentions reported 1,738 roofs on a
            // suburb where the vertex count says about a thousand were made.
            if (roof is { } r)
            {
                if (mesh.AddExtrudedPolygonWithRoof(ring, baseZ, tall,
                        roofHeight: (float)(r.RoofHeightMetres * unitsPerMetre),
                        inset: (float)(r.InsetMetres * unitsPerMetre))) roofed++;
            }
            else
                mesh.AddExtrudedPolygon(ring, baseZ, tall);

            // The same ring, the same ground and the same heights the mesh was just given, so a
            // pick and the picture cannot disagree about where a wall is. Flat-topped even where
            // a roof was added: see BuildingPicker.
            picking.Add(ring, building.HeightMetres, building.MinHeightMetres, mesh.Ground);
            if (styles is not null && index < styles.Length && styles[index] != BuildingStyle.Unknown) classified++;
            kept++;
        }

        var afterBuildings = System.Diagnostics.Stopwatch.GetTimestamp();

        // Trees resolve their ground through the instance rather than the mesh: one canopy mesh
        // serves every tree in the world, and the instance's z is the elevation it stands on.
        // That also means the terrain exaggeration moves them without anything being rebuilt.
        SceneInstance[][]? treeSlots = null;
        int[]? treePrefix = null;
        int[]? treeTriangles = null;
        var treeCount = 0;
        var treeGroundMissing = false;
        // Read once. Packing against one set and stamping with another would produce a tile
        // that passes the check at draw time and indexes meshes it was never built for, which
        // is precisely what the stamp is there to prevent.
        var treeModels = Trees.Models;
        if (plants is { Count: > 0 })
        {
            var packed = TreeScatter.Pack(plants, extent.MinX, extent.MinY, extent.MaxY,
                extent.Width / tileExtent, extent.Height / tileExtent, unitsPerMetre, sample,
                treeModels);
            treeSlots = packed.Slots;
            treePrefix = packed.Prefix;
            treeTriangles = packed.TrianglesAtLevel;
            treeGroundMissing = packed.GroundMissing;
            treeCount = plants.Count;
        }

        var afterTrees = System.Diagnostics.Stopwatch.GetTimestamp();

        RoadBand[]? roadBands = null;
        var roadGroundMissing = false;
        if (Roads.Enabled && roadLines is not null && roadTileExtent > 0)
        {
            roadBands = RoadMesh.Build(
                roadLines, roadAreas ?? (IReadOnlyList<TileRoadArea>)[],
                extent, roadTileExtent, Roads, sample, out roadGroundMissing);
        }

        var afterRoads = System.Diagnostics.Stopwatch.GetTimestamp();

        RoadBand[]? waterBands = null;
        var waterGroundMissing = false;
        if (Water.Enabled && waterBodies is not null && waterTileExtent > 0)
        {
            waterBands = WaterMesh.Build(
                waterBodies, extent, waterTileExtent, Water, sample, out waterGroundMissing);
        }

        var afterWater = System.Diagnostics.Stopwatch.GetTimestamp();
        Record(started, afterBuildings, afterTrees, afterRoads, afterWater);

        if ((kept == 0 || mesh.TriangleCount == 0) && streets is null && treeCount == 0
            && roadBands is null && waterBands is null) return null;
        var needsGround = anyMissing || treeGroundMissing || roadGroundMissing || waterGroundMissing;

        // Elevation can still improve unless every probe point is already as fine as the source
        // goes. While it can, this tile keeps what a rebuild needs, because the bytes it was
        // decoded from are long gone and nothing else can produce the footprints again.
        ProbeGround(extent, out var groundIsFinal);
        var mayImprove = needsGround || !groundIsFinal;

        return new Decoded
        {
            Key = key,
            Extent = extent,
            Vertices = mesh.Vertices,
            Indices = mesh.Indices,
            Buildings = kept,
            Roofed = roofed,
            Classified = classified,
            NeedsGround = needsGround,
            // Everything a rebuild needs, kept whenever this tile's ground could still change -
            // either because some of it has not arrived or because what has is coarser than the
            // source can give. Keyed on the tile as a whole rather than on what was missing: a
            // forest tile carries no buildings, and the rebuild gate would skip it if the
            // footprints it reaches for were null.
            // Measured on the densest tiles there are: 0.5 MB for Amsterdam's 3,613 footprints
            // and 24,741 ring vertices, so about 24 MB at the 48-tile capacity, and nothing at
            // all once the elevation under a tile reaches its finest level.
            Footprints = mayImprove ? buildings : null,
            Sites = mayImprove ? sites : null,
            Styles = mayImprove ? styles : null,
            Plants = mayImprove ? plants : null,
            TreeSlotInstances = treeSlots,
            TreePrefix = treePrefix,
            TreeTriangles = treeTriangles,
            TreeModels = treeSlots is null ? null : treeModels,
            TreeCount = treeCount,
            TileExtent = tileExtent,
            Streets = streets,
            // Not conditional on mayImprove: this is what answers a click, and a tile whose
            // ground has settled is exactly the tile a user is looking at.
            //
            // Measured on the densest tiles there are, counting only the buildings that are kept:
            // Manhattan 4,192 buildings and 26,644 ring vertices at 356 KB, Amsterdam 3,245 and
            // 22,680 at 291 KB, Munich 2,721 and 16,625 at 226 KB. So about 17 MB at the 48-tile
            // capacity, and that is the honest cost - retaining the footprints instead would be
            // 17.4 MB on the same tile, so this is not a saving. What it buys is that it outlives
            // GroundIsFinal, that it is two arrays rather than four thousand, and that it carries
            // the ground the mesh was actually baked with.
            Picking = picking.Finish(extent, unitsPerMetre),
            RoadBands = roadBands,
            // The centrelines travel with a rebuild for the same reason the footprints do: they
            // came out of tile bytes that are long gone, and nearly every tile is rebuilt once
            // its elevation lands.
            RoadLines = mayImprove ? roadLines : null,
            RoadAreas = mayImprove ? roadAreas : null,
            RoadTileExtent = roadTileExtent,
            WaterBands = waterBands,
            WaterBodies = mayImprove ? waterBodies : null,
            WaterTileExtent = waterTileExtent,
        };
    }

    /// <summary>Where to read ground elevation. Set by the engine; null means flat.</summary>
    public void SetGroundSampler(Func<double, double, float?>? sample) => _sampleGround = sample;

    /// <summary>
    /// Reads the elevation version, so a tile waiting for ground is only reconsidered when the
    /// heightfield has actually changed. Null means "always changed", the old behaviour.
    /// </summary>
    public Func<long>? GroundVersion { get; set; }

    /// <summary>
    /// The level of the elevation available at a point, or -1 where none is. Null means the
    /// level cannot be told, and a tile is then only rebuilt when more of it has elevation at
    /// all - which is what this class did before the level was available.
    /// </summary>
    public Func<double, double, int>? GroundLevelAt { get; set; }

    /// <summary>
    /// The finest elevation level the source can ever answer from. A tile whose ground is
    /// already this fine everywhere can never be improved, so it stops holding the footprints,
    /// centrelines and plants a rebuild would need.
    /// </summary>
    public int GroundFinestLevel { get; set; } = int.MaxValue;

    /// <summary>Probe points per axis when testing whether more of a tile now has elevation.</summary>
    private const int ProbeGrid = 4;

    /// <summary>
    /// How many of a grid of points across this tile currently have elevation.
    ///
    /// This is the cheap question that replaces an expensive one. Re-triangulating a tile to find
    /// out whether its ground has arrived costs a full extrude of every footprint in it — 25 ms and
    /// several megabytes for a dense tile — and the answer is usually "no". Sixteen samples answer
    /// it for nothing.
    /// </summary>
    private int ProbeGround(in Extent extent) => ProbeGround(extent, out _);

    /// <summary>
    /// The summed elevation level across the probe grid, and whether every point of it is
    /// already as fine as the source will ever go.
    ///
    /// Summing the level rather than counting the points is what makes this notice a tile whose
    /// ground is complete but coarse. A point with no elevation counts -1, so the sum rises both
    /// when more of the tile resolves and when what has resolved gets finer, and one comparison
    /// answers both questions. Counting alone could not see the second: a tile that resolved
    /// entirely against a level-8 elevation tile was declared finished, dropped the footprints a
    /// rebuild needs, and kept that tile's idea of the ground under a terrain mesh which does
    /// upgrade - measured over Lombard Street at 132,593 road pixels on arrival against 66,004
    /// for the identical view rebuilt.
    /// </summary>
    private int ProbeGround(in Extent extent, out bool allFinest)
    {
        allFinest = false;
        var sample = _sampleGround;
        if (sample is null) return 0;

        var levelAt = GroundLevelAt;
        int sum = 0;
        int finest = 0;
        for (int iy = 0; iy < ProbeGrid; iy++)
            for (int ix = 0; ix < ProbeGrid; ix++)
            {
                var x = extent.MinX + extent.Width * (ix + 0.5) / ProbeGrid;
                var y = extent.MinY + extent.Height * (iy + 0.5) / ProbeGrid;
                if (sample(x, y) is null) { sum -= 1; continue; }
                // Without a level to read, every resolved point counts the same and this is the
                // count it always was, one higher per point than the -1 an absent one gives.
                var level = levelAt?.Invoke(x, y) ?? GroundFinestLevel;
                sum += level;
                if (level >= GroundFinestLevel) finest++;
            }

        allFinest = finest == ProbeGrid * ProbeGrid;
        return sum;
    }

    /// <summary>Asks for the tiles covering a visible extent, and forgets the rest.</summary>
    public void Request(MRectLike visible)
    {
        if (_loader is null || _schema is null) return;

        var wanted = new HashSet<TileKey>();
        try
        {
            var range = TileTransform.WorldToTile(
                new Extent(visible.MinX, visible.MinY, visible.MaxX, visible.MaxY), Level, _schema);

            // A view can span a great many building tiles when zoomed out; past a handful there is
            // nothing to see at that scale anyway, so stop rather than fetch a continent.
            long count = (long)range.ColCount * range.RowCount;
            if (count > Capacity) return;

            for (var col = range.FirstCol; col < range.FirstCol + range.ColCount; col++)
                for (var row = range.FirstRow; row < range.FirstRow + range.RowCount; row++)
                {
                    var key = new TileKey(Level, col, row);
                    wanted.Add(key);
                    if (_resident.TryGetValue(key, out var res)) { res.LastUsed = ++_tick; continue; }
                    lock (_pendingLock) if (_queued.Contains(key)) continue;   // decoded, awaiting its turn
                    if (!TilePyramid.TryGetExtent(_schema, key, out var extent)) continue;
                    _loader.Request(key, extent);
                }
        }
        catch { return; }

        _loader.CancelExcept(wanted);
    }

    /// <summary>Meshes uploaded from a freshly decoded tile.</summary>
    public long BuiltCount => _builtCount;
    /// <summary>Meshes re-triangulated because elevation arrived after the tile was first built.
    /// A counter that keeps climbing on a settled view means tiles are never getting their
    /// ground and are being rebuilt for nothing.</summary>
    public long RebuildCount => _rebuildCount;
    private long _builtCount, _rebuildCount;


    /// <summary>Builds queued meshes, capped per frame. Returns how many were built.</summary>
    public int Build(IGlDevice device)
    {
        _device = device;

        if (_clearPending)
        {
            ReleaseAll(device);
            _clearPending = false;
        }

        while (_rebuiltEmpty.TryDequeue(out var empty))
            if (_resident.TryGetValue(empty, out var r)) r.Provisional = false;

        if (_loader is not null)
            foreach (var decoded in _loader.TakeDecoded(MaxBuildsPerFrame * 2))
                lock (_pendingLock) { _pending.Enqueue(decoded); _queued.Add(decoded.Key); }

        int built = 0;
        long floats = 0;
        while (built < MaxBuildsPerFrame)
        {
            // Peeked rather than dequeued: a tile too big for what is left of the budget stays at
            // the head of the queue and gets the whole of the next frame to itself.
            Decoded? next;
            lock (_pendingLock)
            {
                if (!_pending.TryPeek(out next) || next is null) break;
                if (built > 0 && floats + next.Vertices.Length > MaxMeshFloatsPerFrame) break;
                _pending.Dequeue();
                _queued.Remove(next.Key);
            }
            floats += next.Vertices.Length;
            Upload(device, next);
            _builtCount++;
            built++;
        }

        // A tile built before its elevation arrived is rebuilt from the footprints it kept, one
        // per frame. Refetching it instead would go back to the network for bytes already decoded,
        // and would do so every time another elevation tile landed.
        //
        // Two things decide whether that retry happens at all, and both were learned the hard way.
        // A tile near the horizon is inside the visible extent but outside the selected tiles that
        // elevation is requested for, so its ground is never coming. Retrying unconditionally meant
        // one such tile took the single rebuild slot on every frame for as long as it stayed
        // resident — measured at 604 rebuilds in nine seconds, 30 ms and 26 MB of them per frame,
        // while the tiles behind it in the dictionary never got their turn.
        if (built < MaxBuildsPerFrame && _sampleGround is not null)
        {
            var version = GroundVersion?.Invoke() ?? long.MinValue;

            // Most recently used first, so what the camera is looking at is fixed before anything
            // that only lingers in the cache - and never the same tile twice while others wait.
            Resident? stale = null;
            foreach (var res in _resident.Values)
            {
                // Not "provisional" - that only means some of the ground was missing. A tile
                // whose ground all arrived, but arrived coarse, is just as wrong and was the one
                // this loop used to skip. Holding the footprints is the test of whether a
                // rebuild is even possible, and they are dropped once the ground is final.
                if (res.Footprints is null && res.RoadLines is null && res.Plants is null
                    && res.WaterBodies is null) continue;
                if (res.GroundVersion == version) continue;      // elevation has not moved since
                if (stale is null || res.LastUsed > stale.LastUsed) stale = res;
            }

            if (stale is not null)
            {
                // Sixteen samples instead of a full extrude: unless the elevation under the tile
                // has got finer or wider than last time, the mesh would come out as it is.
                var levels = ProbeGround(stale.Extent, out var groundIsFinal);
                stale.GroundVersion = version;

                if (levels > stale.GroundLevels)
                {
                    stale.GroundLevels = levels;
                    stale.GroundIsFinal = groundIsFinal;
                    StartRebuild(stale);
                    built++;
                }
                else if (groundIsFinal)
                {
                    // As good as it will ever get and no finer than the mesh already standing:
                    // let go of the rebuild material rather than probe this tile for ever.
                    stale.GroundIsFinal = true;
                    stale.Footprints = null;
                    stale.Sites = null;
                    stale.Styles = null;
                    stale.Plants = null;
                    stale.RoadLines = null;
                    stale.RoadAreas = null;
                    stale.WaterBodies = null;
                }
            }
        }

        Trim(device);
        return built;
    }

    /// <summary>
    /// The roads through every resident tile, in world Mercator.
    ///
    /// Shared rather than copied: the caller is the traffic, which reads them once and builds its
    /// own simulation out of them.
    /// </summary>
    public IEnumerable<Mapsui.MPoint[]> ResidentStreets()
    {
        foreach (var res in _resident.Values)
        {
            if (res.Streets is null) continue;
            foreach (var line in res.Streets) yield return line;
        }
    }

    /// <summary>How many resident tiles carry roads. Changes when the view moves somewhere new.</summary>
    public int StreetTileCount
    {
        get
        {
            var n = 0;
            foreach (var res in _resident.Values) if (res.Streets is not null) n++;
            return n;
        }
    }

    /// <summary>
    /// Re-triangulates a tile on a worker and queues the result for upload like any other decoded
    /// tile, so the GL thread only ever pays for the upload.
    /// </summary>
    private void StartRebuild(Resident stale)
    {
        var key = stale.Key;
        var extent = stale.Extent;
        var footprints = stale.Footprints!;
        var storedStyles = stale.Styles;
        var storedSites = stale.Sites ?? BuildingSites.None;
        var tileExtent = stale.TileExtent;
        // The roads have to travel with the rebuild. They were read out of tile bytes that are
        // long gone, so a rebuilt tile that does not carry them forward loses them for good —
        // and since nearly every tile is rebuilt once its elevation arrives, that quietly meant
        // no roads anywhere.
        var streets = stale.Streets;
        // The trees travel with the rebuild for the same reason the roads do: they were planted
        // from tile bytes that are long gone, and re-planting them from nothing would lose the
        // wood on every tile whose elevation arrived late, which is nearly all of them.
        var plants = stale.Plants;
        var roadLines = stale.RoadLines;
        var roadAreas = stale.RoadAreas;
        var roadTileExtent = stale.RoadTileExtent;
        var waterBodies = stale.WaterBodies;
        var waterTileExtent = stale.WaterTileExtent;

        int generation;
        lock (_pendingLock)
        {
            if (!_rebuilding.Add(key)) return;        // already being rebuilt
            generation = _generation;
        }
        _rebuildCount++;

        _ = Task.Run(() =>
        {
            Decoded? rebuilt = null;
            try
            {
                rebuilt = Build(key, extent, footprints, tileExtent, storedSites, streets,
                                storedStyles, plants, roadLines, roadAreas, roadTileExtent,
                                waterBodies, waterTileExtent);
            }
            catch { /* a rebuild failing must not take the process with it; the tile keeps the mesh it has */ }

            lock (_pendingLock)
            {
                _rebuilding.Remove(key);
                // The source changed while this was running, so the mesh it describes belongs to
                // a layer that no longer exists. A tile evicted meanwhile is handled on upload.
                if (generation != _generation) return;
                if (rebuilt is not null && _queued.Add(key)) _pending.Enqueue(rebuilt);
            }

            // _resident is a plain dictionary the GL thread owns, so a tile that produced nothing
            // is noted here and settled there.
            if (rebuilt is null) _rebuiltEmpty.Enqueue(key);
            _onReady();      // the GL thread has to come back to upload it, or to settle it
        });
    }

    private void Upload(IGlDevice device, Decoded decoded)
    {
        // What the previous mesh learned about its ground has to survive being replaced, or the
        // rebuild gate resets to -1 every time and the treadmill starts again.
        long groundVersion = -1;
        int groundLevels = int.MinValue;
        bool groundIsFinal = false;
        if (_resident.TryGetValue(decoded.Key, out var existing))
        {
            groundVersion = existing.GroundVersion;
            groundLevels = existing.GroundLevels;
            groundIsFinal = existing.GroundIsFinal;
            Release(device, existing);
            _resident.Remove(decoded.Key);
        }

        // A tile kept only for its roads has nothing to upload; an empty mesh handed to a driver
        // is at best a wasted object and at worst a zero-sized buffer it refuses.
        uint mesh = 0, buffer = 0;
        if (decoded.Indices.Length > 0)
        {
        mesh = device.CreateMesh(decoded.Vertices, decoded.Indices);
        // One instance: the mesh already holds the district in world-relative coordinates.
        buffer = device.CreateInstanceBuffer([new SceneInstance
        {
            EastMetres = 0, NorthMetres = 0, UpMetres = 0,
            YawRadians = 0, Scale = 1,
            Red = Models.BuildingColour.R, Green = Models.BuildingColour.G, Blue = Models.BuildingColour.B,
        }]);
        }

        // One mesh and one instance buffer per colour of road surface. The colour lives in the
        // instance because that is where the scene shader takes it from when the per-vertex style
        // is zero, which is what every flat ground surface here sets.
        uint[]? roadMeshes = null, roadBuffers = null;
        if (decoded.RoadBands is { Length: > 0 } bands)
        {
            roadMeshes = new uint[bands.Length];
            roadBuffers = new uint[bands.Length];
            for (var i = 0; i < bands.Length; i++)
            {
                if (bands[i].Indices.Length == 0) continue;
                roadMeshes[i] = device.CreateMesh(bands[i].Vertices, bands[i].Indices);
                roadBuffers[i] = device.CreateInstanceBuffer([new SceneInstance
                {
                    EastMetres = 0, NorthMetres = 0, UpMetres = 0,
                    YawRadians = 0, Scale = 1,
                    Red = bands[i].Colour.R, Green = bands[i].Colour.G, Blue = bands[i].Colour.B,
                }]);
            }
        }

        // The water, the same way, and carrying its alpha - which the road bands do not, because
        // a road is opaque. How much of the water's own colour shows at the shallowest angle is
        // the one thing about it that is not worked out per pixel.
        uint[]? waterMeshes = null, waterBuffers = null;
        if (decoded.WaterBands is { Length: > 0 } sheets)
        {
            waterMeshes = new uint[sheets.Length];
            waterBuffers = new uint[sheets.Length];
            for (var i = 0; i < sheets.Length; i++)
            {
                if (sheets[i].Indices.Length == 0) continue;
                waterMeshes[i] = device.CreateMesh(sheets[i].Vertices, sheets[i].Indices);
                waterBuffers[i] = device.CreateInstanceBuffer([new SceneInstance
                {
                    EastMetres = 0, NorthMetres = 0, UpMetres = 0,
                    YawRadians = 0, Scale = 1,
                    Red = sheets[i].Colour.R, Green = sheets[i].Colour.G, Blue = sheets[i].Colour.B,
                    Alpha = sheets[i].Colour.A,
                }]);
            }
        }

        // One buffer per slot that has anything in it. A tile of pure spruce makes two: the
        // conifer canopies and the trunks under them.
        uint[]? treeBuffers = null;
        if (decoded.TreeSlotInstances is { } slots)
        {
            treeBuffers = new uint[slots.Length];
            for (var slot = 0; slot < slots.Length; slot++)
                if (slots[slot].Length > 0)
                    treeBuffers[slot] = device.CreateInstanceBuffer(slots[slot]);
        }

        _resident[decoded.Key] = new Resident
        {
            Mesh = mesh,
            InstanceBuffer = buffer,
            RoadMeshes = roadMeshes,
            RoadBuffers = roadBuffers,
            WaterMeshes = waterMeshes,
            WaterBuffers = waterBuffers,
            WaterBodies = decoded.WaterBodies,
            WaterTileExtent = decoded.WaterTileExtent,
            RoadLines = decoded.RoadLines,
            RoadAreas = decoded.RoadAreas,
            RoadTileExtent = decoded.RoadTileExtent,
            Key = decoded.Key,
            Extent = decoded.Extent,
            Buildings = decoded.Buildings,
            Roofed = decoded.Roofed,
            Classified = decoded.Classified,
            LastUsed = ++_tick,
            Provisional = decoded.NeedsGround,
            Footprints = decoded.Footprints,
            Sites = decoded.Sites,
            Styles = decoded.Styles,
            TileExtent = decoded.TileExtent,
            Streets = decoded.Streets,
            GroundVersion = groundVersion,
            GroundLevels = groundLevels,
            GroundIsFinal = groundIsFinal,
            TreeBuffers = treeBuffers,
            TreePrefix = decoded.TreePrefix,
            TreeTriangles = decoded.TreeTriangles,
            TreeModels = decoded.TreeModels,
            TreeCount = decoded.TreeCount,
            Plants = decoded.Plants,
            Picking = decoded.Picking,
        };
        _pickTiles = null;
    }

    /// <summary>
    /// The pick indices of every resident tile, as one array that is never changed once handed
    /// out.
    ///
    /// <para>This exists for a thread boundary rather than for speed. On the Avalonia OpenGL
    /// control the resident set belongs to the render thread, and a pointer event arrives on the
    /// UI thread, so walking the dictionary from a hit test is a race that neither the tests nor
    /// the offscreen checks can show - both are single-threaded. An array built once per change
    /// and replaced wholesale is safe to read from anywhere, because nothing ever writes into
    /// one that has been published.</para>
    /// </summary>
    public IReadOnlyList<BuildingPickTile> PickTiles
    {
        get
        {
            var cached = Volatile.Read(ref _pickTiles);
            if (cached is not null) return cached;
            var built = _resident.Values
                .Select(r => r.Picking)
                .Where(p => p is not null)
                .Select(p => p!)
                .ToArray();
            Volatile.Write(ref _pickTiles, built);
            return built;
        }
    }

    private BuildingPickTile[]? _pickTiles;

    /// <summary>
    /// Each resident tile, with the world position its mesh is relative to.
    ///
    /// One draw call per tile, because the scene uniforms carry a single anchor and each tile's
    /// mesh is built relative to its own corner. Holding the mesh relative to a shared origin
    /// would allow one call for all of them, but that origin would have to be fixed when the mesh
    /// was built and the camera moves away from it, and float32 cannot hold Web Mercator
    /// coordinates at close range — which is the whole reason anchors exist here.
    /// </summary>
    public IEnumerable<(SceneDrawRecord Draw, double AnchorX, double AnchorY)> Draws()
    {
        foreach (var res in _resident.Values)
        {
            // A tile kept only for the roads through it has no mesh at all.
            if (res.Mesh == 0) continue;
            yield return (new SceneDrawRecord(res.Mesh, res.InstanceBuffer, 1), res.Extent.MinX, res.Extent.MinY);
        }
    }

    /// <summary>
    /// Every resident tile's road surface, in the order the colours have to be drawn in.
    ///
    /// <para>Several draws per tile rather than one, because each colour is its own mesh. None
    /// of them casts a ray-traced shadow, which falls out of the frame they are drawn with rather
    /// than from any flag: the occluder test takes a nonzero base shade as its definition of a
    /// building, and a road is drawn with none. A road is flat on the ground and occludes
    /// nothing, so that is the right answer by accident and worth stating.</para>
    /// </summary>
    /// <summary>
    /// The sheets of water through every resident tile.
    ///
    /// Translucent, which here means the depth buffer is read but not written: water is as
    /// opaque as it is reflective and no more, so at a steep angle it has to let the basemap's
    /// own painting of the same water through rather than lay a flat slab over it.
    /// </summary>
    public IEnumerable<(SceneDrawRecord Draw, double AnchorX, double AnchorY)> WaterDraws()
    {
        if (!Water.Enabled) yield break;
        foreach (var res in _resident.Values)
        {
            if (res.WaterMeshes is not { } meshes || res.WaterBuffers is not { } buffers) continue;
            for (var i = 0; i < meshes.Length && i < buffers.Length; i++)
            {
                if (meshes[i] == 0 || buffers[i] == 0) continue;
                yield return (
                    new SceneDrawRecord(meshes[i], buffers[i], 1, Translucent: true),
                    res.Extent.MinX, res.Extent.MinY);
            }
        }
    }

    public IEnumerable<(SceneDrawRecord Draw, double AnchorX, double AnchorY)> RoadDraws()
    {
        if (!Roads.Enabled) yield break;
        foreach (var res in _resident.Values)
        {
            if (res.RoadMeshes is not { } meshes || res.RoadBuffers is not { } buffers) continue;
            for (var i = 0; i < meshes.Length && i < buffers.Length; i++)
            {
                if (meshes[i] == 0 || buffers[i] == 0) continue;
                yield return (
                    new SceneDrawRecord(meshes[i], buffers[i], 1),
                    res.Extent.MinX, res.Extent.MinY);
            }
        }
    }

    /// <summary>
    /// A resident tile's trees, with the world position its instances are relative to.
    /// </summary>
    /// <param name="AnchorX">The tile's west edge; instance positions are measured from it.</param>
    /// <param name="AnchorY">The tile's south edge.</param>
    /// <param name="CentreX">The middle of the tile, for deciding which tiles are nearest.</param>
    /// <param name="CentreY">The middle of the tile.</param>
    /// <param name="Buffers">One instance buffer per slot; zero where nothing grows.</param>
    /// <param name="Prefix">Prefix lengths per slot and thinning level, slot-major.</param>
    /// <param name="Count">How many trees stand on the tile, counting each one once.</param>
    /// <param name="Triangles">What this tile costs to draw at each thinning level.</param>
    public readonly record struct TreeTile(
        double AnchorX, double AnchorY, double CentreX, double CentreY,
        uint[] Buffers, int[] Prefix, int[] Triangles, int Count);

    /// <summary>
    /// Every resident tile that has trees on it.
    ///
    /// A tile with no buildings at all still appears here: forest is most of what is outside a
    /// city, and such a tile is kept resident precisely so that its trees are.
    /// </summary>
    public IEnumerable<TreeTile> TreeTiles()
    {
        foreach (var res in _resident.Values)
        {
            if (res.TreeBuffers is null || res.TreePrefix is null || res.TreeCount == 0) continue;
            // Packed for a set that is no longer in use: its slots index meshes that no longer
            // exist. Clearing on the swap catches almost all of these; a tile that was already
            // decoding when the swap happened arrives afterwards and is caught here.
            if (!ReferenceEquals(res.TreeModels, Trees.Models)) continue;
            yield return new TreeTile(
                res.Extent.MinX, res.Extent.MinY,
                res.Extent.CenterX, res.Extent.CenterY,
                res.TreeBuffers, res.TreePrefix,
                res.TreeTriangles ?? [], res.TreeCount);
        }
    }

    /// <summary>
    /// How many trees are planted across every resident tile, counting only those that will
    /// actually be drawn — the same test <see cref="TreeTiles"/> applies. Reporting a tile
    /// packed for a set no longer in use would make a caller waiting for the count to settle
    /// settle on a number the frame does not show.
    /// </summary>
    public int TreeCount
    {
        get
        {
            var n = 0;
            foreach (var r in _resident.Values)
                if (ReferenceEquals(r.TreeModels, Trees.Models)) n += r.TreeCount;
            return n;
        }
    }

    private void Trim(IGlDevice device)
    {
        while (_resident.Count > Capacity)
        {
            TileKey oldest = default;
            long oldestTick = long.MaxValue;
            foreach (var kv in _resident)
                if (kv.Value.LastUsed < oldestTick) { oldestTick = kv.Value.LastUsed; oldest = kv.Key; }
            if (!_resident.TryGetValue(oldest, out var res)) break;
            Release(device, res);
            _resident.Remove(oldest);
        }
    }

    private void Release(IGlDevice device, Resident res)
    {
        // Published snapshots are never written into, so dropping the cache is the whole of it.
        _pickTiles = null;

        if (res.Mesh != 0) device.DeleteMesh(res.Mesh);
        if (res.InstanceBuffer != 0) device.DeleteInstanceBuffer(res.InstanceBuffer);
        res.Mesh = 0; res.InstanceBuffer = 0;
        if (res.WaterMeshes is { } waterMeshes)
        {
            foreach (var m in waterMeshes) if (m != 0) device.DeleteMesh(m);
            res.WaterMeshes = null;
        }
        if (res.WaterBuffers is { } waterBuffers)
        {
            foreach (var b in waterBuffers) if (b != 0) device.DeleteInstanceBuffer(b);
            res.WaterBuffers = null;
        }
        if (res.RoadMeshes is { } roadMeshes)
        {
            for (var i = 0; i < roadMeshes.Length; i++)
                if (roadMeshes[i] != 0) device.DeleteMesh(roadMeshes[i]);
            res.RoadMeshes = null;
        }
        if (res.RoadBuffers is { } roadBuffers)
        {
            for (var i = 0; i < roadBuffers.Length; i++)
                if (roadBuffers[i] != 0) device.DeleteInstanceBuffer(roadBuffers[i]);
            res.RoadBuffers = null;
        }
        if (res.TreeBuffers is { } trees)
        {
            for (var slot = 0; slot < trees.Length; slot++)
            {
                if (trees[slot] != 0) device.DeleteInstanceBuffer(trees[slot]);
                trees[slot] = 0;
            }
            res.TreeBuffers = null;
        }
        res.TreeCount = 0;
    }

    private void ReleaseAll(IGlDevice device)
    {
        foreach (var res in _resident.Values) Release(device, res);
        _resident.Clear();
    }

    /// <summary>The GL context is gone; drop the handles without calling into it.</summary>
    public void Forget()
    {
        _resident.Clear();
        _pickTiles = null;
        lock (_pendingLock) { _pending.Clear(); _queued.Clear(); }
        _device = null;
    }

    public void ShutdownGl()
    {
        if (_device is not null) ReleaseAll(_device);
        _resident.Clear();
        _pickTiles = null;
        _device = null;
    }

    public void Clear() => _clearPending = true;

    public void Dispose()
    {
        _loader?.Dispose();
        _loader = null;
    }
}

/// <summary>A rectangle, so this layer does not depend on which geometry type the caller holds.</summary>
public readonly record struct MRectLike(double MinX, double MinY, double MaxX, double MaxY);
