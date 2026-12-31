using BruTile;
using BruTile.Predefined;
using TileRidge.Tiles;

namespace TileRidge.Planets;

/// <summary>
/// Serves Web Mercator tiles built out of somebody else's equirectangular ones.
///
/// <para>Planetary imagery is almost all simple cylindrical: NASA's Solar System Treks and the
/// USGS planetary services both publish a grid that is linear in longitude <i>and</i> in
/// latitude, two tiles across and one down at level zero, each tile covering 180 degrees square.
/// The engine's map space is Web Mercator, which is linear in longitude and logarithmic in
/// latitude. The two are both cylindrical and share their columns exactly, so the whole of the
/// difference between them is which row of the source a row of the output comes from.</para>
///
/// <para>That is why this is a tile source and not a change to the engine. Reprojecting here
/// means the pyramid, the camera, the terrain drape, the globe warp, the levelling and all three
/// backends carry over to another planet without a line of change - and the alternative, a second
/// map space that is linear in latitude, would have touched every one of them.</para>
///
/// <para><b>Mercator cannot reach a pole</b>, and this does not pretend otherwise: the pyramid
/// stops at 85.051 degrees, so a cap of about five degrees at each end is not drawn, exactly as
/// on the earth. On a planet that is more noticeable than it sounds, because polar caps are
/// often the most recognisable thing on the body - so set <see cref="TileRidge.Camera.GlobeOptions.CapColour"/>
/// to suit, which is what <see cref="PlanetView"/> does.</para>
///
/// <para>Cost is one row lookup per output row and a bilinear mix per pixel, over at most four
/// source tiles - a Mercator tile never spans more than two source rows and two source columns
/// once the levels are matched. Source tiles are held briefly, because the four neighbours of
/// any output tile ask for the same ones.</para>
/// </summary>
public sealed class EquirectangularSource : ITileByteSource, IDisposable
{
    /// <summary>Output tile edge in pixels, matching the rest of the pyramid.</summary>
    public const int TileSize = 256;

    private readonly ITileByteSource _source;
    private readonly int _sourceTileSize;
    private readonly int _sourceMaxLevel;
    private readonly bool _ownsSource;

    private readonly object _gate = new();
    private readonly Dictionary<(int Z, int X, int Y), SourceTile?> _cache = new();
    private readonly Queue<(int Z, int X, int Y)> _order = new();
    private const int CacheCapacity = 64;

    private sealed record SourceTile(byte[] Pixels, int Width, int Height);

    /// <param name="source">Where the equirectangular tiles come from.</param>
    /// <param name="name">What to call the result.</param>
    /// <param name="sourceMaxLevel">
    /// The deepest level the source publishes, read from its WMTS capabilities rather than
    /// guessed. Asking past it gives blank tiles, which look like a renderer fault.
    /// </param>
    /// <param name="maxLevel">The deepest Mercator level to offer. See <see cref="MercatorLevelFor"/>.</param>
    /// <param name="sourceTileSize">Source tile edge in pixels; 256 for every planetary service seen so far.</param>
    /// <param name="ownsSource">Whether to dispose <paramref name="source"/> with this.</param>
    public EquirectangularSource(
        ITileByteSource source,
        string name,
        int sourceMaxLevel,
        int maxLevel,
        int sourceTileSize = 256,
        bool ownsSource = true)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        Name = name ?? throw new ArgumentNullException(nameof(name));
        _sourceMaxLevel = Math.Max(0, sourceMaxLevel);
        _sourceTileSize = sourceTileSize > 0 ? sourceTileSize : 256;
        _ownsSource = ownsSource;
        Schema = new GlobalSphericalMercator("rgba", YAxis.OSM, 0, Math.Max(0, maxLevel), name);
    }

    public ITileSchema Schema { get; }
    public string Name { get; }

    /// <summary>
    /// How many degrees of latitude a Mercator tile is at its own level and row, which is what
    /// decides how deep to read from an equirectangular source.
    ///
    /// <para>Mercator and equirectangular agree about longitude and disagree about latitude by
    /// sec(lat), so a Mercator tile near the equator covers more latitude than one near the
    /// pole. Matching the source level to the output level alone would read the equator too
    /// coarsely and the high latitudes too finely; matching it to the latitude span reads each
    /// at the detail it is actually drawn with.</para>
    /// </summary>
    public static int SourceLevelFor(int mercatorLevel, double degreesOfLatitude, int sourceMaxLevel)
    {
        // A source tile at level L is 180 / 2^L degrees tall. Choose the L whose tile is about as
        // tall as the span this output tile needs, so one output pixel is about one source pixel.
        if (degreesOfLatitude <= 0) return sourceMaxLevel;
        var wanted = Math.Log2(180.0 / degreesOfLatitude);
        var level = (int)Math.Round(wanted);
        return Math.Clamp(level, 0, sourceMaxLevel);
    }

    /// <summary>
    /// The deepest Mercator level worth offering for a source that stops at
    /// <paramref name="sourceMaxLevel"/>.
    ///
    /// <para>At the equator a Mercator level-z tile is 360/2^z degrees wide and a source level-L
    /// tile is 180/2^L, so the two have the same pixel scale when z = L + 1. Offering deeper
    /// would only magnify the source.</para>
    /// </summary>
    public static int MercatorLevelFor(int sourceMaxLevel) => Math.Max(0, sourceMaxLevel + 1);

    public async Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken)
    {
        var extent = tileInfo.Extent;
        var level = tileInfo.Index.Level;

        // Latitude for every output row and longitude for every output column, once each rather
        // than per pixel: the projection depends only on the row and the longitude only on the
        // column. That is 512 inverse projections for a tile, not 65,536.
        var lats = new double[TileSize];
        var lons = new double[TileSize];
        var spanX = extent.MaxX - extent.MinX;
        var spanY = extent.MaxY - extent.MinY;
        for (var py = 0; py < TileSize; py++)
            lats[py] = Mercator.LatitudeOf(extent.MaxY - (py + 0.5) / TileSize * spanY);
        for (var px = 0; px < TileSize; px++)
            lons[px] = Mercator.LongitudeOf(extent.MinX + (px + 0.5) / TileSize * spanX);

        var latSpan = Math.Abs(lats[0] - lats[TileSize - 1]);
        var sourceLevel = SourceLevelFor(level, latSpan, _sourceMaxLevel);

        var across = 2 << sourceLevel;          // 2 * 2^level tiles around
        var down = 1 << sourceLevel;            // 1 * 2^level tiles pole to pole
        var widthPx = across * _sourceTileSize;
        var heightPx = down * _sourceTileSize;

        // Where each output row and column lands in the source grid, again once each. The
        // fractions are kept beside the integers so the pixel loop has no arithmetic left in it
        // beyond the mix itself.
        var sx = new int[TileSize];
        var fx = new double[TileSize];
        var sy = new int[TileSize];
        var fy = new double[TileSize];
        for (var px = 0; px < TileSize; px++)
        {
            var u = (lons[px] + 180.0) / 360.0 * widthPx - 0.5;
            sx[px] = (int)Math.Floor(u);
            fx[px] = u - sx[px];
        }
        for (var py = 0; py < TileSize; py++)
        {
            var v = (90.0 - lats[py]) / 180.0 * heightPx - 0.5;
            sy[py] = (int)Math.Floor(v);
            fy[py] = v - sy[py];
        }

        // Fetch every source tile this one needs before touching a pixel. Awaiting inside the
        // pixel loop would be 65,536 awaits and 65,536 dictionary lookups for a tile; the set of
        // tiles involved is tiny - two or three each way at a matched level - and is read in
        // parallel, which is also the only way the four fetches overlap on the wire.
        var needed = new HashSet<(int X, int Y)>();
        for (var py = 0; py < TileSize; py++)
        {
            for (var dy = 0; dy <= 1; dy++)
            {
                var gy = Math.Clamp(sy[py] + dy, 0, heightPx - 1) / _sourceTileSize;
                for (var px = 0; px < TileSize; px++)
                    for (var dx = 0; dx <= 1; dx++)
                    {
                        var gx = sx[px] + dx;
                        gx = ((gx % widthPx) + widthPx) % widthPx;
                        needed.Add((gx / _sourceTileSize, gy));
                    }
            }
        }

        // Any one of these throwing takes the whole tile with it, which is right: half a tile
        // cached is worse than none, because the half that is missing is baked in black.
        var fetched = new Dictionary<(int X, int Y), SourceTile?>(needed.Count);
        var jobs = needed.Select(async k => (k, await TileAsync(sourceLevel, k.X, k.Y, cancellationToken).ConfigureAwait(false)));
        foreach (var (k, tile) in await Task.WhenAll(jobs).ConfigureAwait(false)) fetched[k] = tile;
        if (fetched.Values.All(t => t is null)) return null;

        var bytes = new byte[RawTile.SizeOf(TileSize, TileSize)];
        RawTile.WriteHeader(bytes, TileSize, TileSize);
        var drew = false;

        for (var py = 0; py < TileSize; py++)
        {
            var gy0 = Math.Clamp(sy[py], 0, heightPx - 1);
            var gy1 = Math.Clamp(sy[py] + 1, 0, heightPx - 1);
            var wy = fy[py];

            for (var px = 0; px < TileSize; px++)
            {
                var gx0 = sx[px];
                var gx1 = gx0 + 1;
                gx0 = ((gx0 % widthPx) + widthPx) % widthPx;
                gx1 = ((gx1 % widthPx) + widthPx) % widthPx;
                var wx = fx[px];

                var c00 = Read(fetched, gx0, gy0);
                if (c00 is null) continue;
                var c10 = Read(fetched, gx1, gy0) ?? c00;
                var c01 = Read(fetched, gx0, gy1) ?? c00;
                var c11 = Read(fetched, gx1, gy1) ?? c10;

                double Mix(double a, double b, double c, double d)
                    => (a * (1 - wx) + b * wx) * (1 - wy) + (c * (1 - wx) + d * wx) * wy;

                var at = RawTile.HeaderBytes + (py * TileSize + px) * 4;
                bytes[at] = (byte)Math.Clamp(Mix(c00.Value.R, c10.Value.R, c01.Value.R, c11.Value.R) + 0.5, 0, 255);
                bytes[at + 1] = (byte)Math.Clamp(Mix(c00.Value.G, c10.Value.G, c01.Value.G, c11.Value.G) + 0.5, 0, 255);
                bytes[at + 2] = (byte)Math.Clamp(Mix(c00.Value.B, c10.Value.B, c01.Value.B, c11.Value.B) + 0.5, 0, 255);
                bytes[at + 3] = 255;
                drew = true;
            }
        }

        // Nothing at all came back, which is a fetch failure rather than a blank part of the
        // body. Answering with a black tile would record it as drawn and it would never retry.
        return drew ? bytes : null;
    }

    /// <summary>One source pixel, in whole-grid pixel coordinates, from tiles already in hand.</summary>
    private (byte R, byte G, byte B)? Read(Dictionary<(int X, int Y), SourceTile?> fetched, int gx, int gy)
    {
        var tx = gx / _sourceTileSize;
        var ty = gy / _sourceTileSize;
        if (!fetched.TryGetValue((tx, ty), out var tile) || tile is null) return null;

        var inX = gx - tx * _sourceTileSize;
        var inY = gy - ty * _sourceTileSize;
        // A source tile that is not the size we assumed still reads correctly if we scale into it.
        if (tile.Width != _sourceTileSize || tile.Height != _sourceTileSize)
        {
            inX = (int)((double)inX / _sourceTileSize * tile.Width);
            inY = (int)((double)inY / _sourceTileSize * tile.Height);
        }
        inX = Math.Clamp(inX, 0, tile.Width - 1);
        inY = Math.Clamp(inY, 0, tile.Height - 1);

        var at = (inY * tile.Width + inX) * 4;
        return (tile.Pixels[at], tile.Pixels[at + 1], tile.Pixels[at + 2]);
    }

    private async Task<SourceTile?> TileAsync(int level, int tx, int ty, CancellationToken ct)
    {
        var key = (level, tx, ty);
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var hit)) return hit;
        }

        SourceTile? tile = null;
        try
        {
            var info = new TileInfo { Index = new TileIndex(tx, ty, level) };
            var bytes = await _source.GetTileAsync(info, ct).ConfigureAwait(false);
            if (bytes is { Length: > 0 })
            {
                // Decode rather than DecodeToRgba, so a source that hands over pixels it made
                // itself works as well as one answering with a JPEG. That is not only for tests:
                // it is what lets one of these be stacked on another.
                var decoded = ImageTileDecoder.Decode(new TileKey(level, tx, ty), bytes);
                if (decoded is not null && decoded.Width > 0 && decoded.Height > 0)
                    tile = new SourceTile(decoded.Pixels, decoded.Width, decoded.Height);
            }
        }
        catch (OperationCanceledException) { throw; }
        // Transient failures are NOT caught, and that is the point. Swallowing one here gives a
        // tile with a black rectangle in it, which the loader then caches as though it were the
        // ground - a network hiccup becoming a permanent hole in the planet. Letting it out
        // leaves the tile missing, which is the state the loader already knows how to retry.
        // Only a genuine null from the source below is cached, and that means the service said
        // 404: there is nothing there.

        lock (_gate)
        {
            if (_cache.TryAdd(key, tile))
            {
                _order.Enqueue(key);
                while (_order.Count > CacheCapacity && _order.TryDequeue(out var old)) _cache.Remove(old);
            }
        }
        return tile;
    }

    public void Dispose()
    {
        if (_ownsSource && _source is IDisposable d) d.Dispose();
    }
}

/// <summary>The forward and inverse of Web Mercator, in degrees, on a unit of the map's own span.</summary>
internal static class Mercator
{
    public const double HalfWorld = 20037508.342789244;

    public static double LongitudeOf(double worldX) => worldX / HalfWorld * 180.0;

    public static double LatitudeOf(double worldY)
        => Math.Atan(Math.Sinh(worldY / HalfWorld * Math.PI)) * 180.0 / Math.PI;
}
