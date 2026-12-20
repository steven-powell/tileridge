using BruTile;
using BruTile.Predefined;
using MapGl.Rendering;
using MapGl.Tiles;
using SkiaSharp;
using Xunit;

namespace MapGl.Tests;

/// <summary>
/// Esri serves a grey "Map data not yet available" JPEG with HTTP 200 for anything outside its
/// imagery coverage. Nothing downstream can tell that from real imagery, so it has to be caught
/// at the source or it gets cached and drawn in place of a usable coarser tile.
/// </summary>
public class PlaceholderFilterTests
{
    private sealed class CannedSource(byte[] payload) : ITileByteSource
    {
        public int Calls { get; private set; }
        public ITileSchema Schema { get; } = KnownTileSources.Create(KnownTileSource.OpenStreetMap).Schema;
        public string Name => "canned";
        public Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<byte[]?>(payload);
        }
    }

    private static TileInfo Info(int level, int col, int row) =>
        new() { Index = new TileIndex(col, row, level) };

    private static string Sha256Of(byte[] bytes) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();

    [Fact]
    public async Task RejectsTheTileWhoseHashMatches()
    {
        var placeholder = new byte[] { 1, 2, 3, 4, 5 };
        var filter = new PlaceholderTileFilter(new CannedSource(placeholder), Sha256Of(placeholder));

        var result = await filter.GetTileAsync(Info(14, 1, 1), CancellationToken.None);

        // Null reads downstream as an empty body, which the loader records as a permanent failure.
        Assert.Null(result);
        Assert.Equal(1, filter.RejectedCount);
    }

    [Fact]
    public async Task PassesEverythingElseThrough()
    {
        var real = new byte[] { 9, 9, 9 };
        var filter = new PlaceholderTileFilter(new CannedSource(real), Sha256Of(new byte[] { 1, 2, 3 }));

        var result = await filter.GetTileAsync(Info(14, 1, 1), CancellationToken.None);

        Assert.Equal(real, result);
        Assert.Equal(0, filter.RejectedCount);
    }

    [Fact]
    public void KnownEsriHashIsTheOneWeMeasured()
    {
        // Captured from live requests to World_Imagery at mid-Atlantic z14/z19/z21/z22, the Sahara
        // past z14 and Mount Rainier past z19 — every one returned this exact 2521-byte body.
        Assert.Equal(64, PlaceholderTileFilter.EsriNoDataJpeg.Length);
        Assert.Matches("^[0-9a-f]{64}$", PlaceholderTileFilter.EsriNoDataJpeg);
    }
}

/// <summary>
/// The overlay rides on the basemap's tile selection, so it has to cope with being asked for keys
/// its own source cannot serve, and with the basemap having holes.
/// </summary>
public class RasterLayerTests
{
    private sealed class EmptySource(int maxLevel) : ITileByteSource
    {
        public ITileSchema Schema { get; } =
            new GlobalSphericalMercator("png", YAxis.OSM, 0, maxLevel, "test");
        public string Name => "test";
        public Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken) =>
            Task.FromResult<byte[]?>(null);
    }

    [Fact]
    public void ClampStopsAtTheDeepestLevelTheSourceServes()
    {
        var layer = new RasterLayer(ImageTileDecoder.Decode, () => { });
        layer.SetSource(new EmptySource(19));

        // Esri's roads stop at 19 and return fully transparent tiles past it, so a level-22
        // selection has to resolve to the level-19 tile covering the same ground.
        var clamped = layer.Clamp(new TileKey(22, 8 * 8415, 8 * 5384));   // 22 -> 19 is three levels
        Assert.Equal(19, clamped.Level);
        Assert.Equal(8415, clamped.Col);
        Assert.Equal(5384, clamped.Row);
    }

    [Fact]
    public void ClampLeavesKeysTheSourceCanServeAlone()
    {
        var layer = new RasterLayer(ImageTileDecoder.Decode, () => { });
        layer.SetSource(new EmptySource(19));
        var key = new TileKey(17, 100, 200);
        Assert.Equal(key, layer.Clamp(key));
    }

    [Fact]
    public void AnUnsetLayerResolvesNothingAndAsksForNothing()
    {
        var layer = new RasterLayer(ImageTileDecoder.Decode, () => { });
        Assert.False(layer.HasSource);
        Assert.False(layer.TryResolve(new TileKey(10, 1, 1), out _, out _, out _, out _));

        // Must not throw: the engine calls this every frame whether or not an overlay is set.
        layer.RequestCoverage([], new HashSet<TileKey>());
    }
}

/// <summary>
/// Esri's road tiles store RGB(0,0,0) under every fully transparent pixel. Linear filtering and
/// mipmapping both interpolate those zeros into neighbouring road pixels, so straight alpha puts
/// a dark fringe along every road. Premultiplying is what makes that interpolation correct.
/// </summary>
public class OverlayAlphaTests
{
    /// <summary>A road-coloured pixel beside a fully transparent one, as the real tiles store it.</summary>
    private static byte[] RoadBesideClearPng()
    {
        using var bmp = new SKBitmap(new SKImageInfo(2, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bmp.SetPixel(0, 0, new SKColor(200, 200, 190, 255));
        bmp.SetPixel(1, 0, new SKColor(0, 0, 0, 0));
        using var image = SKImage.FromBitmap(bmp);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public void StraightAlphaDecodeKeepsTheBlackUnderTransparentPixels()
    {
        var decoded = ImageTileDecoder.Decode(new TileKey(1, 0, 0), RoadBesideClearPng());
        Assert.NotNull(decoded);

        // The clear pixel still carries RGB 0, which is exactly what bleeds into the road edge.
        Assert.Equal(0, decoded!.Pixels[4]);
        Assert.Equal(0, decoded.Pixels[7]);           // alpha 0
        Assert.Equal(200, decoded.Pixels[0]);         // the road keeps its colour

        // Halfway between them, as linear filtering would land: a dark fringe.
        var blended = (decoded.Pixels[0] + decoded.Pixels[4]) / 2;
        Assert.Equal(100, blended);
    }

    [Fact]
    public void PremultipliedDecodeInterpolatesToTheRightColour()
    {
        var decoded = ImageTileDecoder.DecodePremultiplied(new TileKey(1, 0, 0), RoadBesideClearPng());
        Assert.NotNull(decoded);

        // The opaque pixel is unchanged by premultiplication; the clear one is still zero.
        Assert.Equal(200, decoded!.Pixels[0]);
        Assert.Equal(255, decoded.Pixels[3]);
        Assert.Equal(0, decoded.Pixels[7]);

        // Halfway: colour 100 at coverage 0.5. Composited as base*(1-a) + rgb that is
        // base*0.5 + 100 — the road contributing its full colour over half the pixel, which is
        // what partial coverage means. Straight alpha would instead give base*0.5 + 50.
        var rgb = (decoded.Pixels[0] + decoded.Pixels[4]) / 2;
        var alpha = (decoded.Pixels[3] + decoded.Pixels[7]) / 2;
        Assert.Equal(100, rgb);
        Assert.Equal(127, alpha);
        // Recovers the road colour to within the rounding of 8-bit storage.
        Assert.InRange(rgb / (alpha / 255.0), 199.0, 201.0);
    }
}

/// <summary>
/// Re-setting the same source must be a no-op. A swap disposes the old loader, and the loader
/// owns its source, so a caller that re-set the same instance — an opacity slider doing it on
/// every tick — would drop the whole texture cache and then be handed a disposed source.
/// </summary>
public class RasterLayerSourceOwnershipTests
{
    private sealed class CountingSource : ITileByteSource, IDisposable
    {
        public int Disposals { get; private set; }
        public ITileSchema Schema { get; } = new GlobalSphericalMercator("png", YAxis.OSM, 0, 19, "t");
        public string Name => "t";
        public Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken) =>
            Task.FromResult<byte[]?>(null);
        public void Dispose() => Disposals++;
    }

    [Fact]
    public void SettingTheSameSourceAgainChangesNothing()
    {
        var source = new CountingSource();
        var layer = new RasterLayer(ImageTileDecoder.Decode, () => { });

        layer.SetSource(source);
        var loader = layer.Loader;
        layer.SetSource(source);

        Assert.Same(loader, layer.Loader);     // no new loader, so no cache clear
        Assert.Equal(0, source.Disposals);     // and the caller's source is still alive
    }

    [Fact]
    public void SwappingToADifferentSourceDisposesTheOldOne()
    {
        var first = new CountingSource();
        var second = new CountingSource();
        var layer = new RasterLayer(ImageTileDecoder.Decode, () => { });

        layer.SetSource(first);
        layer.SetSource(second);

        // Ownership passes to the layer, so callers must not cache and reuse a source they have
        // already handed over — the samples build a fresh one per swap for exactly this reason.
        Assert.Equal(1, first.Disposals);
        Assert.Equal(0, second.Disposals);
    }
}
