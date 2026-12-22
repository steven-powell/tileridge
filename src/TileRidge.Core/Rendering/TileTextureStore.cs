using TileRidge.Gl;
using TileRidge.Tiles;

namespace TileRidge.Rendering;

/// <summary>
/// GL textures for tiles, with least-recently-used eviction.
/// Every method here must run on the GL thread: creating or deleting a texture from the loader
/// thread is the classic source of silent corruption and driver crashes.
/// </summary>
public sealed class TileTextureStore : IDisposable
{
    private sealed class Entry
    {
        public uint Texture;
        public long LastUsedFrame;
    }

    private readonly IGlDevice _device;
    private readonly Dictionary<TileKey, Entry> _entries = new();
    private long _frame;

    public TileTextureStore(IGlDevice device, int capacity = 512)
    {
        _device = device;
        Capacity = capacity;
    }

    public int Capacity { get; set; }

    /// <summary>Textures thrown away to stay under capacity. Climbing while the camera merely
    /// turns means the cache is smaller than the area being swept.</summary>
    public long EvictionCount { get; private set; }

    /// <summary>
    /// Tiles at or below this level are evicted last. They are the stand-ins that keep a view
    /// from going empty, a handful of them cover the whole screen, and refetching them is what
    /// makes panning flash black.
    /// </summary>
    public int CoarseCoverageLevel { get; set; } = 6;
    public int Count => _entries.Count;

    public void BeginFrame() => _frame++;

    public bool TryGet(TileKey key, out uint texture)
    {
        if (_entries.TryGetValue(key, out var e))
        {
            e.LastUsedFrame = _frame;
            texture = e.Texture;
            return true;
        }
        texture = 0;
        return false;
    }

    public bool Contains(TileKey key) => _entries.ContainsKey(key);

    /// <summary>
    /// Whether this handle's pixels have reached the card.
    ///
    /// Always true where uploads are inline. Asked at resolve time rather than at upload time
    /// because a handle becomes ready on its own, with nothing to notify the store.
    /// </summary>
    public bool IsReady(uint texture) => _device.IsTextureReady(texture);

    public void Upload(DecodedTile tile)
    {
        if (_entries.ContainsKey(tile.Key)) return;
        var tex = _device.CreateTexture(tile.Width, tile.Height, tile.Pixels);
        _entries[tile.Key] = new Entry { Texture = tex, LastUsedFrame = _frame };
    }

    /// <summary>Evicts least-recently-used textures down to capacity. GL thread only.</summary>
    public void Trim()
    {
        if (_entries.Count <= Capacity) return;
        // Deep tiles go first: a coarse one is cheap to keep and expensive to be without, since
        // it is what stands in for everything below it.
        var victims = _entries.OrderBy(kv => kv.Key.Level <= CoarseCoverageLevel ? 1 : 0)
                              .ThenBy(kv => kv.Value.LastUsedFrame)
                              .Take(_entries.Count - Capacity)
                              .Select(kv => kv.Key)
                              .ToList();
        foreach (var key in victims)
        {
            if (_entries.Remove(key, out var e))
            {
                _device.DeleteTexture(e.Texture);
                EvictionCount++;
            }
        }
    }

    public void Clear()
    {
        foreach (var e in _entries.Values) _device.DeleteTexture(e.Texture);
        _entries.Clear();
    }

    /// <summary>Forgets handles without deleting them; use after the context is lost and they are already gone.</summary>
    public void Forget() => _entries.Clear();

    public void Dispose() => Clear();
}
