using TileRidge.Gl;
using TileRidge.Tiles;

namespace TileRidge.Rendering;

/// <summary>
/// Per-tile vertex height buffers, with least-recently-used eviction.
///
/// Like textures, these are GL objects: create and delete only on the GL thread, drop them
/// without deleting after a context loss, and defer any clear requested from elsewhere.
/// </summary>
public sealed class TileHeightBuffers : IDisposable
{
    private sealed class Entry
    {
        public uint Buffer;
        public long LastUsedFrame;
        public int SourceLevel = -1;     // elevation level these heights came from
        public int NeighbourMask;        // which neighbouring elevation tiles the slopes used
        public float Min, Max;
    }

    private readonly IGlDevice _device;
    private readonly Dictionary<TileKey, Entry> _entries = new();
    private long _frame;

    public TileHeightBuffers(IGlDevice device, int capacity = 512)
    {
        _device = device;
        Capacity = capacity;
    }

    public int Capacity { get; set; }
    public int Count => _entries.Count;

    public void BeginFrame() => _frame++;

    public bool TryGet(TileKey key, out uint buffer, out float min, out float max)
    {
        if (_entries.TryGetValue(key, out var e))
        {
            e.LastUsedFrame = _frame;
            buffer = e.Buffer; min = e.Min; max = e.Max;
            return true;
        }
        buffer = 0; min = 0; max = 0;
        return false;
    }

    /// <summary>
    /// True when this tile already has heights from an elevation tile this good or better, built
    /// with at least these neighbours.
    ///
    /// The neighbour test only ever asks for *more*: a mesh is rebuilt when a neighbour that was
    /// missing has since arrived, never because one is still absent. Without that, a tile at the
    /// edge of the loaded area — whose neighbour may never come — would rebuild every frame and
    /// consume the whole per-frame budget for good.
    /// </summary>
    public bool HasAtLeast(TileKey key, int sourceLevel, int neighbourMask = 0)
        => _entries.TryGetValue(key, out var e)
           && e.SourceLevel >= sourceLevel
           && (neighbourMask & ~e.NeighbourMask) == 0;

    public void Upload(TileKey key, float[] heights, int sourceLevel, int neighbourMask = 0)
    {
        var (min, max) = Terrain.TerrainGrid.Range(heights);

        if (!_entries.TryGetValue(key, out var entry))
        {
            entry = new Entry { Buffer = _device.CreateVertexBuffer(heights) };
            _entries[key] = entry;
        }
        else _device.UpdateVertexBuffer(entry.Buffer, heights);

        entry.LastUsedFrame = _frame;
        entry.SourceLevel = sourceLevel;
        entry.NeighbourMask = neighbourMask;
        entry.Min = min;
        entry.Max = max;
    }

    public void Trim()
    {
        if (_entries.Count <= Capacity) return;
        foreach (var key in _entries.OrderBy(kv => kv.Value.LastUsedFrame)
                                    .Take(_entries.Count - Capacity)
                                    .Select(kv => kv.Key).ToList())
            if (_entries.Remove(key, out var e)) _device.DeleteVertexBuffer(e.Buffer);
    }

    public void Clear()
    {
        foreach (var e in _entries.Values) _device.DeleteVertexBuffer(e.Buffer);
        _entries.Clear();
    }

    /// <summary>Forgets handles without deleting them, after the context has gone.</summary>
    public void Forget() => _entries.Clear();

    public void Dispose() => Clear();
}
