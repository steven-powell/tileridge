using BruTile;
using BruTile.Predefined;
using TileRidge.Geo;
using TileRidge.Tiles;

namespace TileRidge.Data;

/// <summary>
/// Draws a <see cref="ValueGrid"/> into map tiles, so numbers from anywhere can be shown through
/// the same path a basemap takes.
///
/// <para>This is what makes a field out of a table. The engine knows how to fetch, cache, evict,
/// borrow a coarser ancestor, drape over terrain and curve onto a globe - all of it keyed on tiles
/// - so rather than teach it a second way to draw things, a grid pretends to be a tile server.
/// Nothing goes over the network and nothing is encoded: the bytes handed back are the pixels,
/// behind a four-byte mark so the decoder can tell them from a PNG.</para>
///
/// <para>Cost is a quarter of a million samples a tile at face value, which it is not: longitude
/// depends only on the column and latitude only on the row, so the projection runs 512 times for
/// a 256-pixel tile rather than 65,536, and what is left is a bilinear mix and a ramp lookup.</para>
/// </summary>
public sealed class GridFieldSource : ITileByteSource
{
    /// <summary>The mark that says these bytes are already pixels. Not a PNG, deliberately.</summary>
    public static ReadOnlySpan<byte> Magic => "TRG1"u8;

    public const int TileSize = 256;
    private const int HeaderBytes = 8;

    private readonly ColourRamp _ramp;
    private volatile ValueGrid? _grid;

    public GridFieldSource(string name, ColourRamp ramp, int maxLevel = 7)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        _ramp = ramp ?? throw new ArgumentNullException(nameof(ramp));
        // A modelled field has no detail to give past a few levels: Open-Meteo's grid is about
        // 11 km, which is one pixel at level 7 and nothing finer. Asking for level 12 would draw
        // the same bilinear slope across 32 times as many tiles.
        Schema = new GlobalSphericalMercator("rgba", YAxis.OSM, 0, maxLevel, name);
    }

    public ITileSchema Schema { get; }
    public string Name { get; }

    /// <summary>
    /// How many times the grid has been replaced. The engine drops its tiles when this moves,
    /// which is how a new forecast reaches the screen without restarting anything.
    /// </summary>
    public int Generation { get; private set; }

    /// <summary>The grid being drawn, or null until one arrives. Replacing it is the update.</summary>
    public ValueGrid? Grid
    {
        get => _grid;
        set { _grid = value; Generation++; }
    }

    public Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken)
    {
        var grid = _grid;
        if (grid is null) return Task.FromResult<byte[]?>(null);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<byte[]?>(Render(grid, tileInfo.Extent));
    }

    private byte[] Render(ValueGrid grid, Extent extent)
    {
        var bytes = new byte[HeaderBytes + TileSize * TileSize * 4];
        Magic.CopyTo(bytes);
        bytes[4] = (byte)(TileSize & 0xFF);
        bytes[5] = (byte)(TileSize >> 8);
        bytes[6] = (byte)(TileSize & 0xFF);
        bytes[7] = (byte)(TileSize >> 8);

        // Longitude per column and latitude per row, once each, rather than per pixel.
        var lons = new double[TileSize];
        var lats = new double[TileSize];
        var spanX = extent.MaxX - extent.MinX;
        var spanY = extent.MaxY - extent.MinY;
        for (var px = 0; px < TileSize; px++)
            lons[px] = GeoJson.ToLonLat(extent.MinX + (px + 0.5) / TileSize * spanX, 0).Lon;
        for (var py = 0; py < TileSize; py++)
            lats[py] = GeoJson.ToLonLat(0, extent.MaxY - (py + 0.5) / TileSize * spanY).Lat;

        var at = HeaderBytes;
        for (var py = 0; py < TileSize; py++)
        {
            var lat = lats[py];
            for (var px = 0; px < TileSize; px++)
            {
                var (r, g, b, a) = _ramp.At(grid.Sample(lons[px], lat));
                // Premultiplied, like the overlay and the vector layer: the shader composites
                // base * (1 - a) + rgb, so the colour has to arrive already scaled by coverage.
                bytes[at++] = (byte)(Math.Clamp(r * a, 0f, 1f) * 255f + 0.5f);
                bytes[at++] = (byte)(Math.Clamp(g * a, 0f, 1f) * 255f + 0.5f);
                bytes[at++] = (byte)(Math.Clamp(b * a, 0f, 1f) * 255f + 0.5f);
                bytes[at++] = (byte)(Math.Clamp(a, 0f, 1f) * 255f + 0.5f);
            }
        }
        return bytes;
    }

    /// <summary>
    /// Turns bytes into a tile whether they are a PNG from a weather service or pixels this class
    /// made, which is what lets one raster layer carry either kind without being rebuilt.
    ///
    /// The mark is checked rather than guessed at: a PNG begins with a byte no text starts with,
    /// so sniffing would work, but a field whose first four pixels happened to spell the magic
    /// would be a bad afternoon.
    /// </summary>
    public static DecodedTile? Decode(TileKey key, byte[] bytes)
    {
        if (bytes is null || bytes.Length < HeaderBytes) return null;
        if (bytes[0] != Magic[0] || bytes[1] != Magic[1] || bytes[2] != Magic[2] || bytes[3] != Magic[3])
            return ImageTileDecoder.DecodePremultiplied(key, bytes);

        var width = bytes[4] | (bytes[5] << 8);
        var height = bytes[6] | (bytes[7] << 8);
        if (width <= 0 || height <= 0 || bytes.Length != HeaderBytes + width * height * 4) return null;
        var pixels = new byte[width * height * 4];
        Array.Copy(bytes, HeaderBytes, pixels, 0, pixels.Length);
        return new DecodedTile { Key = key, Width = width, Height = height, Pixels = pixels };
    }
}
