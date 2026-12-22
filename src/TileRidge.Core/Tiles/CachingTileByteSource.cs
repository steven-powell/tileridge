using BruTile;

namespace TileRidge.Tiles;

/// <summary>
/// A source that can be told to forget a tile it handed over. Implemented by
/// <see cref="CachingTileByteSource"/>; the loader checks for it so that bytes which do not decode
/// are dropped from the cache rather than served again on the next launch.
/// </summary>
public interface IEvictableTileSource
{
    /// <summary>Forgets any stored bytes for this tile.</summary>
    /// <returns>True if stored bytes were actually removed.</returns>
    bool Evict(TileInfo tileInfo);
}

/// <summary>
/// Serves tile bytes from a <see cref="DiskTileCache"/> when they are there, and from the wrapped
/// source when they are not, storing what it fetches.
///
/// Wrap the <i>outermost</i> source. With a filter such as
/// <see cref="PlaceholderTileFilter"/> underneath, a rejected tile arrives here as an empty body
/// and is never stored, so Esri's grey "no data" JPEGs do not persist on disk and start being
/// served as if they were imagery. Wrapping the other way round would cache them.
/// </summary>
public sealed class CachingTileByteSource : ITileByteSource, IEvictableTileSource, IDisposable
{
    private readonly ITileByteSource _inner;

    public CachingTileByteSource(ITileByteSource inner, DiskTileCache cache)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        Cache = cache ?? throw new ArgumentNullException(nameof(cache));
    }

    /// <summary>The cache behind this source, for stats, <c>Clear()</c> and its location.</summary>
    public DiskTileCache Cache { get; }

    public ITileSchema Schema => _inner.Schema;
    public string Name => _inner.Name;

    public async Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken)
    {
        var cached = Cache.Find(tileInfo.Index);
        if (cached is not null) return cached;

        var bytes = await _inner.GetTileAsync(tileInfo, cancellationToken).ConfigureAwait(false);

        // An empty or absent body is a real answer — "nothing here" — but not one worth storing:
        // the loader already remembers it for the session, and a cached empty file would come back
        // as a permanent absence on every later launch.
        if (bytes is { Length: > 0 }) Cache.Store(tileInfo.Index, bytes);
        return bytes;
    }

    public bool Evict(TileInfo tileInfo) => Cache.Evict(tileInfo.Index);

    public void Dispose() => (_inner as IDisposable)?.Dispose();
}

public static class TileCacheExtensions
{
    /// <summary>
    /// Wraps a source so its tiles are kept on disk between runs.
    ///
    /// In a browser this returns the source unchanged: WebAssembly's filesystem lives in memory and
    /// is gone when the tab closes, so a "disk" cache there would only duplicate what the browser's
    /// own HTTP cache already does, in the one place memory is tightest.
    /// </summary>
    /// <param name="cacheKey">
    /// Names the folder. Defaults to the source's <c>Name</c>, which is fine for the built-in
    /// sources because theirs are distinct; pass your own if you have two sources that might share
    /// a name, since one folder means each serves the other's tiles.
    /// </param>
    /// <param name="format">File extension for cached tiles. Defaults to the schema's own.</param>
    /// <param name="expiry">
    /// How long a tile stays usable. Null keeps it indefinitely, which suits imagery and elevation
    /// that are only redrawn every few years; set it for anything that updates.
    /// </param>
    public static ITileByteSource WithDiskCache(this ITileByteSource source, string? cacheKey = null,
        string? format = null, TimeSpan? expiry = null, string? root = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (OperatingSystem.IsBrowser()) return source;

        var key = string.IsNullOrWhiteSpace(cacheKey) ? source.Name : cacheKey;
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException(
                "The source has no Name to key a cache folder by; pass cacheKey.", nameof(cacheKey));

        var ext = format ?? source.Schema.Format;
        if (string.IsNullOrWhiteSpace(ext)) ext = "png";

        return new CachingTileByteSource(source, DiskTileCache.For(key, ext, expiry, root));
    }
}
