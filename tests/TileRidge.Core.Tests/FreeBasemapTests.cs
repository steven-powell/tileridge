using BruTile;
using BruTile.Predefined;
using TileRidge.Tiles;
using Xunit;

namespace TileRidge.Tests;

/// <summary>
/// The free sources are only usable if their schema matches what the tile selector assumes: a
/// 256-pixel EPSG:3857 quadtree with OSM row order. A source whose levels or row order are wrong
/// does not fail loudly — it draws the wrong part of the world, or nothing.
/// </summary>
public class FreeBasemapTests
{
    public static TheoryData<string, ITileByteSource, int> Sources() => new()
    {
        { "Sentinel-2 cloudless", Basemaps.Sentinel2Cloudless(), 18 },
        { "Canada base map",      Basemaps.CanadaBaseMap(),      15 },
        { "Canada labels",        Basemaps.CanadaBaseMapLabels(), 15 },
        { "Canada labels (fr)",   Basemaps.CanadaBaseMapLabels(french: true), 15 },
        { "USGS imagery",         Basemaps.UsgsImagery(),        16 },
        { "USGS topo",            Basemaps.UsgsTopo(),           16 },
    };

    [Theory]
    [MemberData(nameof(Sources))]
    public void Each_free_source_is_a_web_mercator_quadtree(string label, ITileByteSource source, int maxLevel)
    {
        var schema = source.Schema;
        Assert.Equal("EPSG:3857", schema.Srs);
        Assert.Equal(YAxis.OSM, schema.YAxis);
        Assert.False(string.IsNullOrWhiteSpace(source.Name), $"{label} needs a name: it keys the disk cache folder");

        // Powers of two from a single root tile, which is what the selector walks.
        var levels = schema.Resolutions.Keys.OrderBy(k => k).ToList();
        Assert.Equal(0, levels.First());
        Assert.Equal(maxLevel, levels.Last());

        var top = schema.Resolutions[levels.First()];
        Assert.Equal(156543.034, top.UnitsPerPixel, 2);
        Assert.Equal(256, top.TileWidth);

        foreach (var l in levels.Skip(1))
            Assert.Equal(schema.Resolutions[l - 1].UnitsPerPixel / 2, schema.Resolutions[l].UnitsPerPixel, 6);
    }

    /// <summary>
    /// The hash is checked against the real bytes, not against itself.
    ///
    /// This exists because a plausible-looking hash is worse than no hash: it stops matching
    /// silently, and the tile it was meant to reject is then cached and drawn as if it were
    /// imagery — pure white over the whole of Canada, in this case. Asserting only the length and
    /// alphabet would not catch that, because a wrong hash is still 64 hex characters.
    ///
    /// The fixture is the actual 2419-byte tile the service returns for a Canadian request.
    /// </summary>
    [Fact]
    public void The_usgs_hash_matches_the_tile_the_service_really_sends()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "assets", "usgs-nodata.jpg");
        Assert.True(File.Exists(path), $"missing fixture: {path}");

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(2419, bytes.Length);

        var filter = new PlaceholderTileFilter(new NullSource(), PlaceholderTileFilter.UsgsNoDataJpeg);
        Assert.True(filter.IsPlaceholder(bytes), "the constant no longer matches the real blank tile");

        // And it must not reject everything it is shown.
        Assert.False(filter.IsPlaceholder("not a tile"u8.ToArray()));
    }

    private sealed class NullSource : ITileByteSource
    {
        public ITileSchema Schema { get; } = new GlobalSphericalMercator("jpg", YAxis.OSM, 0, 20, "null");
        public string Name => "null";
        public Task<byte[]?> GetTileAsync(TileInfo t, CancellationToken c) => Task.FromResult<byte[]?>(null);
    }

    [Theory]
    [InlineData(PlaceholderTileFilter.EsriNoDataJpeg)]
    [InlineData(PlaceholderTileFilter.UsgsNoDataJpeg)]
    public void Placeholder_hashes_are_full_sha256(string hash)
    {
        Assert.Equal(64, hash.Length);
        Assert.All(hash, c => Assert.True(char.IsAsciiDigit(c) || (c >= 'a' && c <= 'f'),
            $"'{c}' is not lower-case hex"));
    }

    [Fact]
    public void The_usgs_placeholder_is_distinct_from_esris()
    {
        Assert.NotEqual(PlaceholderTileFilter.EsriNoDataJpeg, PlaceholderTileFilter.UsgsNoDataJpeg);
    }

    /// <summary>
    /// Attribution is a licence condition for the Canadian and EOX layers, so an empty constant is
    /// a compliance bug rather than a cosmetic one. EOX's wording is prescribed by the licence.
    /// </summary>
    [Fact]
    public void Attribution_strings_are_present_and_name_their_source()
    {
        Assert.Contains("Natural Resources Canada", Basemaps.CanadaBaseMapAttribution);
        Assert.Contains("EOX", Basemaps.Sentinel2CloudlessAttribution);
        Assert.Contains("Sentinel data 2016", Basemaps.Sentinel2CloudlessAttribution);
        Assert.Contains("USGS", Basemaps.UsgsImageryAttribution);
        Assert.Contains("USGS", Basemaps.UsgsTopoAttribution);
    }
}
