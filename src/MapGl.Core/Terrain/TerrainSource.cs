using BruTile;
using BruTile.Predefined;
using BruTile.Web;
using MapGl.Tiles;

namespace MapGl.Terrain;

/// <summary>Elevation tile sources. Any XYZ source on the standard Mercator quadtree will do.</summary>
public static class TerrainSource
{
    /// <summary>
    /// AWS Terrain Tiles (Mapzen Terrarium), public and keyless, levels 0-15.
    /// Hosted by the AWS Open Data programme; see the README for attribution.
    /// </summary>
    public static ITileByteSource AwsTerrarium(
        string userAgent = "MapGl/0.1 (+https://github.com/unknown/mapgl)",
        HttpClient? httpClient = null,
        int maxZoomLevel = 15)
    {
        var schema = new GlobalSphericalMercator("png", YAxis.OSM, 0, maxZoomLevel, "terrarium");
        var source = new HttpTileSource(
            schema,
            "https://s3.amazonaws.com/elevation-tiles-prod/terrarium/{z}/{x}/{y}.png",
            name: "AWS Terrain Tiles (Terrarium)");
        return new BruTileByteSource(source, httpClient, userAgent);
    }

    /// <summary>
    /// Decodes a Terrarium tile's bytes into a <see cref="HeightTile"/>, holding *raw* heights.
    /// The sea-level clamp is deliberately not baked in here: it is a display choice that can be
    /// changed at runtime, and baking it would mean refetching every tile to undo it.
    /// </summary>
    public static Func<TileKey, byte[], HeightTile?> Decoder() => (key, bytes) =>
    {
        var (pixels, w, h) = ImageTileDecoder.DecodeToRgba(bytes);
        if (pixels is null) return null;
        var heights = TerrariumDecoder.DecodeRgba(pixels, w, h, clampBelowSeaLevelTo: null);
        var tile = new HeightTile { Key = key, Width = w, Height = h, Heights = heights };
        tile.ComputeRange();
        return tile;
    };
}
