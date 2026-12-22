using BruTile;
using TileRidge.Gl;
using TileRidge.Tiles;

namespace TileRidge.Rendering;

/// <summary>
/// One raster layer: where its tiles come from, what is in flight, and what is on the GPU.
///
/// The base imagery and any overlay drawn on top of it are the same kind of thing, so they share
/// this type rather than keeping parallel fields in the engine. That matters mostly for lifecycle:
/// context loss, shutdown and cache clearing have to reach every layer, and a second set of
/// hand-written fields is where one of them gets forgotten.
/// </summary>
public sealed class RasterLayer : IDisposable
{
    private readonly Func<TileKey, byte[], DecodedTile?> _decode;
    private readonly Action _onTileReady;
    private bool _clearPending;

    public RasterLayer(Func<TileKey, byte[], DecodedTile?> decode, Action onTileReady)
    {
        _decode = decode;
        _onTileReady = onTileReady;
    }

    public ITileByteSource? Source { get; private set; }
    public TileLoader<DecodedTile>? Loader { get; private set; }
    public TileTextureStore? Textures { get; private set; }

    /// <summary>Texture cache size for this layer, in tiles.</summary>
    public int Capacity { get; set; } = 512;

    /// <summary>Drawn alpha, 0..1. An overlay can be faded without being unloaded.</summary>
    public float Opacity { get; set; } = 1f;

    /// <summary>Deepest level this source actually serves, taken from its schema.</summary>
    public int MaxLevel { get; private set; } = int.MaxValue;

    /// <summary>
    /// The level used as an emergency stand-in. When a tile has neither its own texture nor any
    /// resident ancestor, its ancestor at this level is requested as well, so a jump to somewhere
    /// new shows blurry ground after one round trip instead of the background. A handful of these
    /// cover a whole view, and the texture cache evicts them last.
    /// </summary>
    public int CoarseCoverageLevel { get; set; } = 6;

    /// <summary>
    /// How many levels a tile with no imagery of its own may climb to borrow a coarser ancestor's,
    /// stretched over it.
    ///
    /// Generous for imagery: a blurry tile beats a hole while the sharp one loads, and however
    /// coarse the ancestor, a photograph of the right place is still a photograph of the right
    /// place. For content that is drawn rather than photographed the distance matters. A stand-in
    /// eight levels up holds a continent, so the few dark pixels a polygon occupies there magnify
    /// into a smear hundreds of pixels across; two levels is a four-fold blur in the right place,
    /// which is what carries such a layer across a zoom without it blinking out.
    /// </summary>
    public int MaxBorrowLevels { get; set; } = 10;

    /// <summary>
    /// Whether a tile with nothing to draw should also ask for a far coarser stand-in, and whether
    /// a dead-end key should walk up looking for one. Both exist so a jump somewhere new shows
    /// something immediately rather than starting black. A layer that is mostly empty has no use
    /// for either: the stand-in would be fetched, cached and never drawn.
    /// </summary>
    public bool RequestsCoarseCoverage { get; set; } = true;

    public bool HasSource => Source is not null && Loader is not null;
    public int TextureCount => Textures?.Count ?? 0;

    /// <summary>
    /// True when this tile has its own texture rather than borrowing a coarser ancestor's. The
    /// difference is what sharp looks like, and <see cref="TryResolve"/> deliberately hides it.
    /// </summary>
    public bool HasOwnTexture(TileKey key) => Textures?.Contains(Clamp(key)) ?? false;
    public int InFlight => Loader?.InFlightCount ?? 0;

    /// <summary>Tiles this layer has given up on, or is backing off from.</summary>
    public int FailedCount => Loader?.FailedCount ?? 0;

    /// <summary>Decoded tiles waiting to be uploaded.</summary>
    public int PendingDecoded => Loader?.PendingDecoded ?? 0;

    /// <summary>Total tiles ever requested. Should stop climbing once a view has settled.</summary>
    public long RequestCount => Loader?.RequestCount ?? 0;

    /// <summary>Fetches abandoned because the tile left the view before they landed.</summary>
    public long CancelledCount => Loader?.CancelledCount ?? 0;

    /// <summary>Textures evicted to stay under capacity.</summary>
    public long EvictionCount => Textures?.EvictionCount ?? 0;

    /// <summary>
    /// Swaps the source. GL work is deferred: the context is not current on this path.
    ///
    /// Setting the same instance again does nothing. That is not just an optimisation: a swap
    /// drops every texture and disposes the old loader — which disposes the source with it — so a
    /// caller that re-sets the same source on, say, every tick of an opacity slider would refetch
    /// the whole layer each time and then hand back a disposed source.
    /// </summary>
    public void SetSource(ITileByteSource? source)
    {
        if (ReferenceEquals(Source, source)) return;

        var old = Loader;
        Source = source;
        if (source is null)
        {
            Loader = null;
            MaxLevel = int.MaxValue;
        }
        else
        {
            Loader = new TileLoader<DecodedTile>(source, _decode);
            Loader.TileReady += _onTileReady;
            MaxLevel = source.Schema.Resolutions.Count > 0
                ? source.Schema.Resolutions.Keys.Max()
                : int.MaxValue;
        }

        if (old is not null)
        {
            old.TileReady -= _onTileReady;
            old.Dispose();
        }
        _clearPending = true;
    }

    public void InitializeGl(IGlDevice device) => Textures = new TileTextureStore(device, Capacity);

    /// <summary>Drops GL handles without calling delete, for when the context has already gone.</summary>
    public void Forget()
    {
        Textures?.Forget();
        Textures = null;
    }

    /// <summary>Releases GL objects while the context is still current.</summary>
    public void ShutdownGl()
    {
        Textures?.Dispose();
        Textures = null;
    }

    /// <summary>Marks the texture cache for clearing on the next frame, from any thread.</summary>
    public void RequestClear() => _clearPending = true;

    /// <summary>Call at the top of a frame, on the GL thread.</summary>
    public void BeginFrame()
    {
        if (Textures is null) return;
        if (_clearPending)
        {
            Textures.Clear();
            _clearPending = false;
        }
        Textures.BeginFrame();
        Textures.Capacity = Capacity;
    }

    /// <summary>Uploads decoded tiles, up to a cap. Returns how many went to the GPU.</summary>
    public int Upload(int max)
    {
        if (Loader is null || Textures is null) return 0;
        int n = 0;
        foreach (var decoded in Loader.TakeDecoded(max))
        {
            Textures.Upload(decoded);
            n++;
        }
        return n;
    }

    public void Trim() => Textures?.Trim();

    /// <summary>
    /// The deepest key this source can actually serve for a selected tile. Selection runs against
    /// the base schema, so an overlay that stops shallower is asked for its deepest ancestor
    /// instead — stretched roads beat no roads.
    /// </summary>
    public TileKey Clamp(TileKey key)
    {
        var cursor = key;
        while (cursor.Level > MaxLevel && cursor.Parent is { } p) cursor = p;
        return cursor;
    }

    /// <summary>
    /// Finds a texture to draw this tile with: its own, or the nearest resident ancestor sampled
    /// through a sub-rectangle. Never returns an ancestor's full quad, which would overlap its
    /// siblings and z-fight once the ground is displaced.
    /// </summary>
    public bool TryResolve(TileKey key, out uint texture, out float scale, out float u0, out float v0)
    {
        texture = 0; scale = 1f; u0 = 0f; v0 = 0f;
        if (Textures is null) return false;

        var cursor = Clamp(key);
        for (int i = 0; i <= MaxBorrowLevels; i++)
        {
            if (Textures.TryGet(cursor, out texture) && Textures.IsReady(texture))
            {
                int shift = key.Level - cursor.Level;
                scale = 1f / (1 << shift);
                u0 = (key.Col - (cursor.Col << shift)) * scale;
                v0 = (key.Row - (cursor.Row << shift)) * scale;
                return true;
            }
            if (cursor.Parent is not { } p) break;
            cursor = p;
        }
        texture = 0;
        return false;
    }

    /// <summary>
    /// Asks for whatever this layer still needs to cover the selection, and records every key
    /// worth keeping in <paramref name="wanted"/> so it survives cancellation.
    ///
    /// A tile that has permanently failed — a 404, or a rejected "no data" placeholder — is not
    /// simply skipped: the nearest ancestor that has not failed is requested instead. Without
    /// that, jumping straight to a deep zoom outside the source's coverage shows background,
    /// because nothing coarser was ever resident to borrow from.
    /// </summary>
    public void RequestCoverage(IReadOnlyList<SelectedTile> selected, HashSet<TileKey> wanted)
    {
        if (Loader is null || Textures is null || Source is null) return;

        foreach (var tile in selected)
        {
            var key = Clamp(tile.Key);
            wanted.Add(key);

            if (Textures.Contains(key)) continue;

            // Nothing at all to draw this tile with? Ask for a coarse ancestor too. Without it
            // the view stays empty until the exact level arrives, which is what makes a jump to
            // a new place start as a black screen. A layer that does not borrow has no use for
            // one: it would be fetched, cached and never drawn.
            if (RequestsCoarseCoverage && !TryResolve(tile.Key, out _, out _, out _, out _))
            {
                var coarse = AncestorAt(key, CoarseCoverageLevel);
                if (coarse is { } ck)
                {
                    wanted.Add(ck);
                    if (!Textures.Contains(ck) && !Loader.HasFailed(ck)
                        && TilePyramid.TryGetExtent(Source.Schema, ck, out var coarseExtent))
                        Loader.Request(ck, coarseExtent);
                }
            }

            if (!Loader.HasFailed(key))
            {
                if (TilePyramid.TryGetExtent(Source.Schema, key, out var extent))
                    Loader.Request(key, extent);
                continue;
            }

            // This key is a dead end. Walk up to something that is not, so the tile has
            // *some* imagery rather than none.
            if (!RequestsCoarseCoverage) continue;
            var cursor = key;
            for (int i = 0; i < 10 && cursor.Parent is { } p; i++)
            {
                cursor = p;
                wanted.Add(cursor);
                if (Textures.Contains(cursor)) break;
                if (Loader.HasFailed(cursor)) continue;
                if (TilePyramid.TryGetExtent(Source.Schema, cursor, out var ancestorExtent))
                    Loader.Request(cursor, ancestorExtent);
                break;
            }
        }
    }

    /// <summary>This tile's ancestor at <paramref name="level"/>, or null if it is not above it.</summary>
    private static TileKey? AncestorAt(TileKey key, int level)
    {
        if (key.Level <= level) return null;
        int shift = key.Level - level;
        return new TileKey(level, key.Col >> shift, key.Row >> shift);
    }

    public void CancelExcept(HashSet<TileKey> wanted) => Loader?.CancelExcept(wanted);

    public void Dispose()
    {
        if (Loader is not null) Loader.TileReady -= _onTileReady;
        Loader?.Dispose();   // the loader owns the source and disposes it
        Loader = null;
        Source = null;
        Forget();
    }
}
