using System.Numerics;
using BruTile;
using MapGl.Gl;
using MapGl.Terrain;
using MapGl.Tiles;

namespace MapGl.Scene;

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
    /// <summary>A tile's worth of buildings, decoded and ready to become a mesh.</summary>
    private sealed class Decoded
    {
        public required TileKey Key { get; init; }
        public required Extent Extent { get; init; }
        public required float[] Vertices { get; init; }
        public required uint[] Indices { get; init; }
        public required int Buildings { get; init; }
        public required bool NeedsGround { get; init; }
        /// <summary>Kept only while ground is still missing, so the rebuild needs no refetch.</summary>
        public List<TileBuilding>? Footprints { get; init; }
        public int TileExtent { get; init; }
    }

    private sealed class Resident
    {
        public uint Mesh;
        public uint InstanceBuffer;
        public TileKey Key;
        public Extent Extent;
        public int Buildings;
        public long LastUsed;
        /// <summary>Elevation was not available when this was built, so it will be rebuilt.</summary>
        public bool Provisional;
        /// <summary>Held only while provisional; dropped once the tile is built on real ground.</summary>
        public List<TileBuilding>? Footprints;
        public int TileExtent;
    }

    private readonly Action _onReady;
    private readonly Dictionary<TileKey, Resident> _resident = new();
    private readonly Queue<Decoded> _pending = new();
    private readonly object _pendingLock = new();
    private long _tick;

    private TileLoader<Decoded>? _loader;
    private ITileSchema? _schema;
    private IGlDevice? _device;
    private Func<double, double, float?>? _sampleGround;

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

    /// <summary>Buildings below this many metres are skipped: at a city view they are noise.</summary>
    public float MinHeightMetres { get; set; } = 2f;

    public bool HasSource => _loader is not null;
    public int ResidentTiles => _resident.Count;
    public int BuildingCount { get { int n = 0; foreach (var r in _resident.Values) n += r.Buildings; return n; } }
    public int InFlight => _loader?.InFlightCount ?? 0;
    public long RequestCount => _loader?.RequestCount ?? 0;
    public long NotFoundCount => _loader?.NotFoundCount ?? 0;

    /// <summary>True while tiles are decoded but not yet built, so the host must ask for another frame.</summary>
    public bool WorkRemaining
    {
        get
        {
            lock (_pendingLock) if (_pending.Count > 0) return true;
            foreach (var r in _resident.Values) if (r.Provisional) return true;
            return false;
        }
    }

    public void SetSource(ITileByteSource? source)
    {
        _loader?.Dispose();
        _loader = null;
        _schema = null;
        lock (_pendingLock) _pending.Clear();
        _clearPending = true;

        if (source is null) return;
        _schema = source.Schema;
        _loader = new TileLoader<Decoded>(source, DecodeTile, maxConcurrentRequests: 4);
        _loader.TileReady += _onReady;
    }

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

        var buildings = VectorTileReader.ReadBuildings(bytes, out var tileExtent);
        if (buildings.Count == 0) return null;
        if (tileExtent <= 0) return null;
        return Build(key, extent, buildings, tileExtent);
    }

    /// <summary>
    /// Turns footprints into a mesh. Split out from decoding so a tile built before its elevation
    /// arrived can be rebuilt from the footprints it already has, rather than fetched again.
    /// </summary>
    private Decoded? Build(TileKey key, Extent extent, List<TileBuilding> buildings, int tileExtent)
    {
        var mesh = new MeshBuilder();
        var sample = _sampleGround;
        bool anyMissing = false;
        int kept = 0;
        var ring = new List<Vector2>();

        // Metres to map units, at this tile's own latitude: a building's height is in metres and
        // the renderer draws in Mercator-stretched units, as everything else here does.
        var unitsPerMetre = MercatorElevation.UnitsPerMetre(extent.CenterY);
        var scaleX = extent.Width / tileExtent;
        var scaleY = extent.Height / tileExtent;

        foreach (var building in buildings)
        {
            if (building.HeightMetres < MinHeightMetres) continue;
            if (!VectorTileReader.IsOwnedByTile(building.Ring, tileExtent)) continue;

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

            var ground = sample?.Invoke(cx, cy);
            if (ground is null) anyMissing = true;
            mesh.Ground = ground ?? 0f;

            // Heights go in as map units so the shader's own unitsPerMetre of 1 leaves them alone;
            // the ground term keeps its metres and picks up the exaggeration separately.
            mesh.AddExtrudedPolygon(ring,
                baseZ: (float)(building.MinHeightMetres * unitsPerMetre),
                height: (float)((building.HeightMetres - building.MinHeightMetres) * unitsPerMetre));
            kept++;
        }

        if (kept == 0 || mesh.TriangleCount == 0) return null;

        return new Decoded
        {
            Key = key,
            Extent = extent,
            Vertices = mesh.Vertices,
            Indices = mesh.Indices,
            Buildings = kept,
            NeedsGround = anyMissing,
            Footprints = anyMissing ? buildings : null,
            TileExtent = tileExtent,
        };
    }

    /// <summary>Where to read ground elevation. Set by the engine; null means flat.</summary>
    public void SetGroundSampler(Func<double, double, float?>? sample) => _sampleGround = sample;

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
                    if (!TilePyramid.TryGetExtent(_schema, key, out var extent)) continue;
                    _loader.Request(key, extent);
                }
        }
        catch { return; }

        _loader.CancelExcept(wanted);
    }

    /// <summary>Builds queued meshes, capped per frame. Returns how many were built.</summary>
    public int Build(IGlDevice device)
    {
        _device = device;

        if (_clearPending)
        {
            ReleaseAll(device);
            _clearPending = false;
        }

        if (_loader is not null)
            foreach (var decoded in _loader.TakeDecoded(MaxBuildsPerFrame * 2))
                lock (_pendingLock) _pending.Enqueue(decoded);

        int built = 0;
        while (built < MaxBuildsPerFrame)
        {
            Decoded? next;
            lock (_pendingLock) { if (!_pending.TryDequeue(out next)) break; }
            if (next is null) break;
            Upload(device, next);
            built++;
        }

        // A tile built before its elevation arrived is rebuilt from the footprints it kept, one
        // per frame. Refetching it instead would go back to the network for bytes already decoded,
        // and would do so every time another elevation tile landed.
        if (built < MaxBuildsPerFrame && _sampleGround is not null)
        {
            Resident? stale = null;
            foreach (var res in _resident.Values)
                if (res.Provisional && res.Footprints is not null) { stale = res; break; }

            if (stale is not null)
            {
                var rebuilt = Build(stale.Key, stale.Extent, stale.Footprints!, stale.TileExtent);
                if (rebuilt is not null) Upload(device, rebuilt);
                else stale.Provisional = false;          // nothing left to build; stop retrying
                built++;
            }
        }

        Trim(device);
        return built;
    }

    private void Upload(IGlDevice device, Decoded decoded)
    {
        if (_resident.TryGetValue(decoded.Key, out var existing))
        {
            Release(device, existing);
            _resident.Remove(decoded.Key);
        }

        var mesh = device.CreateMesh(decoded.Vertices, decoded.Indices);
        // One instance: the mesh already holds the district in world-relative coordinates.
        var buffer = device.CreateInstanceBuffer([new SceneInstance
        {
            EastMetres = 0, NorthMetres = 0, UpMetres = 0,
            YawRadians = 0, Scale = 1,
            Red = Models.BuildingColour.R, Green = Models.BuildingColour.G, Blue = Models.BuildingColour.B,
        }]);

        _resident[decoded.Key] = new Resident
        {
            Mesh = mesh,
            InstanceBuffer = buffer,
            Key = decoded.Key,
            Extent = decoded.Extent,
            Buildings = decoded.Buildings,
            LastUsed = ++_tick,
            Provisional = decoded.NeedsGround,
            Footprints = decoded.Footprints,
            TileExtent = decoded.TileExtent,
        };
    }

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
            yield return (new SceneDrawRecord(res.Mesh, res.InstanceBuffer, 1), res.Extent.MinX, res.Extent.MinY);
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

    private static void Release(IGlDevice device, Resident res)
    {
        if (res.Mesh != 0) device.DeleteMesh(res.Mesh);
        if (res.InstanceBuffer != 0) device.DeleteInstanceBuffer(res.InstanceBuffer);
        res.Mesh = 0; res.InstanceBuffer = 0;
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
        lock (_pendingLock) _pending.Clear();
        _device = null;
    }

    public void ShutdownGl()
    {
        if (_device is not null) ReleaseAll(_device);
        _resident.Clear();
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
