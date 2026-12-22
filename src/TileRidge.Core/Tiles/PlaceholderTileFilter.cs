using System.Security.Cryptography;
using BruTile;

namespace TileRidge.Tiles;

/// <summary>
/// Drops "no data here" tiles that a server returns with HTTP 200.
///
/// Esri's World_Imagery answers every out-of-coverage request — mid-ocean at any zoom, or past
/// the depth imagery exists for — with a byte-identical grey "Map data not yet available" JPEG
/// and a 200 status. Nothing downstream can tell that from real imagery, so it would be cached,
/// drawn, and would replace the blurrier-but-real ancestor tile that should show instead.
///
/// Matching on a content hash is exact and cheap. If a server changes its placeholder the hash
/// stops matching and the tile is merely drawn as before, so a stale entry costs nothing.
/// </summary>
public sealed class PlaceholderTileFilter : ITileByteSource, IDisposable
{
    private readonly ITileByteSource _inner;
    private readonly HashSet<string> _hashes;

    /// <summary>
    /// Esri's "Map data not yet available" tile: 2521 bytes, served with HTTP 200 for every
    /// request outside imagery coverage. Verified against mid-Atlantic, Sahara past z14 and
    /// Mount Rainier past z19 — all returned this exact content.
    /// </summary>
    public const string EsriNoDataJpeg = "9eafd300d61393184a4abc1d458564cfd1cd9b6f9c4e9c74687045c0a0e5b858";

    /// <summary>
    /// USGS imagery's blank tile: 2419 bytes, a pure white JPEG served with HTTP 200 everywhere
    /// outside the United States. Verified byte-identical over Ottawa, Vancouver, Yellowknife and
    /// Halifax, at every level that answers 200 at all.
    ///
    /// Past level 12 outside the United States the service answers 404 instead, which needs no
    /// filter: the loader already treats a 404 as permanent and falls back to a coarser tile.
    /// </summary>
    public const string UsgsNoDataJpeg = "1f5180c99f5f7bbd5faf0204f3f5f4a1ba5269b62d885f1ef784ce3edaa1512b";

    public PlaceholderTileFilter(ITileByteSource inner, params string[] sha256Hex)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _hashes = new HashSet<string>(sha256Hex.Select(h => h.ToLowerInvariant()), StringComparer.Ordinal);
    }

    public ITileSchema Schema => _inner.Schema;
    public string Name => _inner.Name;

    /// <summary>Tiles rejected so far. A large count means the view is outside the source's coverage.</summary>
    public int RejectedCount { get; private set; }

    public async Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken)
    {
        var bytes = await _inner.GetTileAsync(tileInfo, cancellationToken).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0) return bytes;
        if (!IsPlaceholder(bytes)) return bytes;

        RejectedCount++;
        // Null reads downstream as an empty body, which the loader already treats as a permanent
        // failure. That is what we want: never ask for this tile again, and fall back to an ancestor.
        return null;
    }

    public bool IsPlaceholder(ReadOnlySpan<byte> bytes)
    {
        if (_hashes.Count == 0) return false;
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(bytes, digest);
        return _hashes.Contains(Convert.ToHexString(digest).ToLowerInvariant());
    }

    public void Dispose() => (_inner as IDisposable)?.Dispose();
}
