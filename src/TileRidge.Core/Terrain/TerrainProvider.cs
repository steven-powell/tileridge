using BruTile;
using TileRidge.Tiles;

namespace TileRidge.Terrain;

/// <summary>
/// The elevation tiles immediately around one elevation tile, where they happen to be resident.
///
/// Slope is measured by differencing one elevation pixel either side of a vertex, and at the
/// elevation tile's own edge that reaches past it. With nothing there the difference becomes
/// one-sided, and because the two tiles meeting at that edge then measure the ground slightly
/// differently, a straight line of mismatched shading runs along every elevation tile boundary.
/// Reading across into the neighbour removes it.
///
/// <see cref="Mask"/> records which ones were used, so a mesh can be rebuilt when a neighbour
/// arrives later — and only then, rather than every frame while one is missing for good.
/// </summary>
public readonly record struct HeightNeighbours(
    HeightTile? West = null, HeightTile? East = null, HeightTile? North = null, HeightTile? South = null)
{
    public int Mask =>
        (West is null ? 0 : 1) | (East is null ? 0 : 2) |
        (North is null ? 0 : 4) | (South is null ? 0 : 8);
}

/// <summary>Where a tile's heights came from, and which part of that elevation tile they cover.</summary>
public readonly record struct HeightSource(
    HeightTile Tile, double U0, double V0, double Scale, float? Clamp = null,
    HeightNeighbours Neighbours = default);

/// <summary>
/// Supplies elevation for drawn tiles and for the camera.
///
/// Elevation is always taken from a tile several levels coarser than the imagery tile and sampled
/// over a sub-rectangle of it. That is not a fallback path but the normal one, which means imagery
/// beyond the elevation set's deepest level (15) needs no special handling, and one elevation tile
/// serves 64 imagery tiles.
/// </summary>
public sealed class TerrainProvider : IDisposable
{
    private readonly TerrainOptions _options;
    private readonly Dictionary<TileKey, HeightTile> _cache = new();
    private readonly Dictionary<TileKey, long> _lastUsed = new();
    private readonly object _cacheLock = new();
    private long _tick;
    private TileKey? _pinnedCentre;

    /// <summary>
    /// Elevation tiles held in memory. Each is roughly 256 KB of floats, so this is capped;
    /// without a cap, panning across a continent would grow without bound.
    /// </summary>
    public int CacheCapacity { get; set; } = 192;
    private TileLoader<HeightTile>? _loader;
    private ITileByteSource? _source;
    private ITileSchema? _schema;

    public TerrainProvider(TerrainOptions options) => _options = options;

    /// <summary>Raised when elevation arrives, so the view can be redrawn with it.</summary>
    public event Action? HeightsChanged;

    public int CachedTiles { get { lock (_cacheLock) return _cache.Count; } }
    public int InFlight => _loader?.InFlightCount ?? 0;
    public bool HasSource => _source is not null;

    /// <param name="source">Where the elevation tiles come from.</param>
    /// <param name="decoder">
    /// How to turn those bytes into heights, or null for Terrarium, which is what every earth
    /// source here serves. Planetary services encode elevation differently - and mostly worse -
    /// so the decoder travels with the source rather than being assumed from it.
    /// </param>
    public void SetSource(ITileByteSource source, Func<TileKey, byte[], HeightTile?>? decoder = null)
    {
        var old = _loader;
        _source = source;
        _schema = source.Schema;
        _loader = new TileLoader<HeightTile>(source, decoder ?? TerrainSource.Decoder());
        _loader.TileReady += OnTileReady;

        if (old is not null) { old.TileReady -= OnTileReady; old.Dispose(); }
        lock (_cacheLock) { _cache.Clear(); _lastUsed.Clear(); }
        System.Threading.Interlocked.Increment(ref _version);
    }

    private void OnTileReady() => HeightsChanged?.Invoke();

    /// <summary>Moves finished elevation tiles into the cache. Cheap; safe on the render thread.</summary>
    public int Drain(int max = 8)
    {
        if (_loader is null) return 0;
        int n = 0;
        foreach (var tile in _loader.TakeDecoded(max))
        {
            lock (_cacheLock)
            {
                _cache[tile.Key] = tile;
                _lastUsed[tile.Key] = ++_tick;
                TrimLocked();
            }
            n++;
        }
        if (n > 0) System.Threading.Interlocked.Increment(ref _version);
        return n;
    }

    private long _version;

    /// <summary>
    /// Bumped whenever elevation actually changes, so anything built on the heightfield can tell
    /// whether retrying is worth it.
    ///
    /// Without this, work that wants a height it cannot have is retried on every frame forever:
    /// <see cref="Scene.BuildingTileLayer"/> re-triangulated one tile 604 times in nine seconds
    /// because the elevation under it was never going to arrive. A version compared against the
    /// last attempt turns that into one try per actual change.
    /// </summary>
    public long Version => System.Threading.Interlocked.Read(ref _version);

    /// <summary>The elevation tile an imagery tile should ideally use.</summary>
    public TileKey IdealKeyFor(TileKey imagery)
    {
        int level = Math.Clamp(imagery.Level - _options.LevelOffset, 0, _options.MaxLevel);
        int shift = imagery.Level - level;
        return new TileKey(level, imagery.Col >> shift, imagery.Row >> shift);
    }

    /// <summary>
    /// Best resident elevation for an imagery tile, walking to coarser ancestors when the ideal
    /// one has not arrived. Returns false only when nothing at all is resident, in which case the
    /// tile is drawn flat and rebuilt once elevation lands; imagery is never held back for it.
    /// </summary>
    public bool TryGetHeights(TileKey imagery, out HeightSource source)
    {
        source = default;
        var ideal = IdealKeyFor(imagery);

        for (var cursor = (TileKey?)ideal; cursor is { } key; cursor = key.Parent)
        {
            HeightTile? tile;
            lock (_cacheLock)
            {
                _cache.TryGetValue(key, out tile);
                if (tile is not null) _lastUsed[key] = ++_tick;
            }
            if (tile is null) continue;

            int shift = imagery.Level - key.Level;
            if (shift < 0) return false;
            double scale = 1.0 / (1 << shift);
            double u0 = (imagery.Col - ((long)key.Col << shift)) * scale;
            double v0 = (imagery.Row - ((long)key.Row << shift)) * scale;
            // Only the sides this tile's sub-rectangle actually touches. An interior tile — 36 of
            // every 64 at the default level offset — needs no neighbour at all, so it is not
            // rebuilt when one arrives.
            source = new HeightSource(tile, u0, v0, scale, _options.ClampBelowSeaLevelTo,
                NeighboursOf(key, touchesWest: u0 <= 0, touchesEast: u0 + scale >= 1,
                             touchesNorth: v0 <= 0, touchesSouth: v0 + scale >= 1));
            return true;
        }
        return false;
    }

    /// <summary>
    /// The resident elevation tiles around <paramref name="key"/>. Nothing is fetched here: in a
    /// normal view the neighbours are already loaded because other visible tiles need them, and
    /// at the edge of the loaded area a missing one simply falls back to a one-sided difference.
    /// </summary>
    private HeightNeighbours NeighboursOf(TileKey key,
        bool touchesWest, bool touchesEast, bool touchesNorth, bool touchesSouth)
    {
        int span = 1 << key.Level;
        HeightTile? At(int col, int row)
        {
            if (row < 0 || row >= span) return null;          // no wrapping across the poles
            col = ((col % span) + span) % span;               // but the world does wrap east-west
            lock (_cacheLock) return _cache.GetValueOrDefault(new TileKey(key.Level, col, row));
        }
        return new HeightNeighbours(
            West: touchesWest ? At(key.Col - 1, key.Row) : null,
            East: touchesEast ? At(key.Col + 1, key.Row) : null,
            North: touchesNorth ? At(key.Col, key.Row - 1) : null,   // image rows grow southward
            South: touchesSouth ? At(key.Col, key.Row + 1) : null);
    }

    /// <summary>Requests the elevation tiles needed for these imagery tiles, nearest first.</summary>
    public void Request(IEnumerable<SelectedTile> tiles)
    {
        if (_loader is null || _schema is null) return;

        var wanted = new HashSet<TileKey>();
        // The tile under the view centre is fetched for the camera, not for drawing, so it must be
        // protected from the cancellation sweep below or it would be cancelled every frame.
        if (_pinnedCentre is { } pinned) wanted.Add(pinned);
        foreach (var t in tiles)
        {
            var key = IdealKeyFor(t.Key);
            if (!wanted.Add(key)) continue;
            lock (_cacheLock) if (_cache.ContainsKey(key)) continue;
            if (_loader.HasFailed(key)) continue;
            if (TilePyramid.TryGetExtent(_schema, key, out var extent))
                _loader.Request(key, extent);
        }
        _loader.CancelExcept(wanted);
    }

    /// <summary>
    /// Elevation in metres at a projected coordinate, from the finest resident tile covering it,
    /// or null when nothing covers it yet.
    /// </summary>
    public float? SampleHeightMetres(double worldX, double worldY)
        => SampleWithLevel(worldX, worldY, _options.MaxLevel).Height;

    /// <summary>
    /// The level of the elevation tile <see cref="SampleHeightMetres(double, double)"/> would
    /// answer from, or -1 when nothing covers the point yet.
    ///
    /// This exists so that a consumer which bakes the ground into a mesh can tell the difference
    /// between "elevation has arrived" and "the elevation that has arrived is as good as it gets".
    /// The two are not the same, and treating them as the same leaves a road or a building
    /// standing on a coarse tile's idea of the ground under a terrain that has since got finer.
    /// </summary>
    public int FinestLevelAt(double worldX, double worldY)
        => SampleWithLevel(worldX, worldY, _options.MaxLevel).Level;

    /// <summary>The finest level this source can ever answer from, whatever is cached.</summary>
    public int FinestLevel => _options.MaxLevel;

    /// <summary>
    /// The same, but starting no finer than <paramref name="finestLevel"/>.
    ///
    /// For a caller that needs an answer which does not depend on what happens to be cached.
    /// Note that the terrain mesh does <em>not</em> work this way — it builds each tile from the
    /// best elevation tile it has — so anything that must sit on the drawn surface should use
    /// the overload above rather than this one.
    /// </summary>
    public float? SampleHeightMetres(double worldX, double worldY, int finestLevel)
        => SampleWithLevel(worldX, worldY, finestLevel).Height;

    /// <summary>
    /// The height and the level it came from, in one pass. Both public samplers are this; keeping
    /// them as one loop is what stops the height and the level disagreeing about which tile they
    /// read, which they would the moment a tile arrived between two separate walks of the pyramid.
    /// </summary>
    private (float? Height, int Level) SampleWithLevel(double worldX, double worldY, int finestLevel)
    {
        if (_schema is null) return (null, -1);

        var version = System.Threading.Interlocked.Read(ref _version);
        var memos = Memos(version);

        for (int level = Math.Min(finestLevel, _options.MaxLevel); level >= 0; level--)
        {
            if (!_schema.Resolutions.ContainsKey(level)) continue;

            HeightTile? tile;
            Extent extent;

            // What this level answered for the previous sample, when that sample was inside the
            // same elevation tile. Hitting it skips the lock, both dictionary lookups and the
            // extent arithmetic; the decision it replays - is the tile covering this point
            // cached? - is a property of the tile, so replaying it cannot change the answer.
            ref var memo = ref memos[level];
            if (memo.Valid && worldX >= memo.MinX && worldX < memo.MaxX
                           && worldY > memo.MinY && worldY <= memo.MaxY)
            {
                if (memo.Tile is null) continue;       // nothing cached here, remembered
                tile = memo.Tile;
                extent = new Extent(memo.MinX, memo.MinY, memo.MaxX, memo.MaxY);
            }
            else
            {
                TileRange range;
                try { range = TileTransform.WorldToTile(new Extent(worldX, worldY, worldX, worldY), level, _schema); }
                catch { continue; }

                var key = new TileKey(level, range.FirstCol, range.FirstRow);
                lock (_cacheLock)
                {
                    _cache.TryGetValue(key, out tile);
                    // Touched on a miss only. A tile a build is reading tens of thousands of times
                    // is touched by the first of those samples, which is what keeps it off the
                    // eviction list; touching it on every sample bought nothing and cost the lock.
                    if (tile is not null) _lastUsed[key] = ++_tick;
                }

                if (!TilePyramid.TryGetExtent(_schema, key, out extent)
                    || extent.Width <= 0 || extent.Height <= 0)
                {
                    // The level cannot answer for this tile at all. Not remembered, because
                    // without a usable extent there is no region the memory would apply to.
                    continue;
                }

                memo = new LevelMemo
                {
                    Valid = true, Tile = tile,
                    MinX = extent.MinX, MinY = extent.MinY, MaxX = extent.MaxX, MaxY = extent.MaxY,
                };
                if (tile is null) continue;            // remembered as a miss for this tile
            }

            double u = (worldX - extent.MinX) / extent.Width;
            double v = (extent.MaxY - worldY) / extent.Height;   // image rows run north to south
            var h = tile.Sample(u, v);
            if (_options.ClampBelowSeaLevelTo is { } floorValue && h < floorValue) h = floorValue;
            return (h, level);
        }
        return (null, -1);
    }

    /// <summary>
    /// One remembered lookup per level of the pyramid: which elevation tile covers a region, and
    /// whether it is cached.
    ///
    /// <para>A tile build samples the ground tens of thousands of times - 73,700 for one Manhattan
    /// tile - and consecutive samples are a few metres apart, so almost every one of them wants
    /// the tile the one before it found. Without this each sample walked the pyramid from the
    /// finest level down, taking the cache lock and doing two dictionary lookups at every level
    /// it tried. Measured in the browser at 7.8 microseconds a sample, which put the road geometry
    /// for one tile at 576 ms against about 20 ms on the desktop, and froze the page for the whole
    /// of it: WebAssembly has one thread, so a build that the desktop runs off the frame runs
    /// <em>as</em> the frame there.</para>
    ///
    /// <para>Per thread, because builds run concurrently on the desktop, and discarded whenever
    /// the elevation changes: the whole point of the walk is to find the finest tile that has
    /// arrived, so a memory that outlived an arrival would keep answering from the coarse one.
    /// That is the fault this cache could reintroduce, and the version guard is what stops it.</para>
    /// </summary>
    private struct LevelMemo
    {
        public bool Valid;
        public HeightTile? Tile;
        public double MinX, MinY, MaxX, MaxY;
    }

    [ThreadStatic] private static LevelMemo[]? _memos;
    [ThreadStatic] private static TerrainProvider? _memosOwner;
    [ThreadStatic] private static long _memosVersion;

    private LevelMemo[] Memos(long version)
    {
        var memos = _memos;
        if (memos is null || memos.Length <= _options.MaxLevel)
            _memos = memos = new LevelMemo[_options.MaxLevel + 1];
        else if (!ReferenceEquals(_memosOwner, this) || _memosVersion != version)
            Array.Clear(memos);
        _memosOwner = this;
        _memosVersion = version;
        return memos;
    }

    /// <summary>
    /// Map units between adjacent elevation samples at a level: the right step for a ray march,
    /// because a step coarser than this can pass straight through a ridge.
    /// Zero when the level is not published, which callers read as "no useful step".
    /// </summary>
    public double SampleSpacingUnits(int level)
        => _schema is not null && _schema.Resolutions.TryGetValue(level, out var r) ? r.UnitsPerPixel : 0;

    /// <summary>Requests whatever elevation tile covers this point, so the camera can settle onto it.</summary>
    public void RequestAt(double worldX, double worldY, int level)
    {
        if (_loader is null || _schema is null) return;
        level = Math.Clamp(level, 0, _options.MaxLevel);
        try
        {
            var range = TileTransform.WorldToTile(new Extent(worldX, worldY, worldX, worldY), level, _schema);
            var key = new TileKey(level, range.FirstCol, range.FirstRow);
            _pinnedCentre = key;
            lock (_cacheLock) if (_cache.ContainsKey(key)) return;
            if (_loader.HasFailed(key)) return;
            if (TilePyramid.TryGetExtent(_schema, key, out var extent)) _loader.Request(key, extent);
        }
        catch { }
    }

    public void Clear()
    {
        lock (_cacheLock) { _cache.Clear(); _lastUsed.Clear(); }
        System.Threading.Interlocked.Increment(ref _version);
        _loader?.ClearFailures();
    }

    /// <summary>Evicts least-recently-used elevation tiles. Call with the lock held.</summary>
    private void TrimLocked()
    {
        if (_cache.Count <= CacheCapacity) return;
        foreach (var key in _lastUsed.OrderBy(kv => kv.Value)
                                     .Take(_cache.Count - CacheCapacity)
                                     .Select(kv => kv.Key).ToList())
        {
            _cache.Remove(key);
            _lastUsed.Remove(key);
        }
    }

    public void Dispose()
    {
        if (_loader is not null) _loader.TileReady -= OnTileReady;
        _loader?.Dispose();
        lock (_cacheLock) { _cache.Clear(); _lastUsed.Clear(); }
        System.Threading.Interlocked.Increment(ref _version);
    }
}
