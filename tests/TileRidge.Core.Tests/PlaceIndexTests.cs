using TileRidge.Places;
using Xunit;

namespace TileRidge.Core.Tests;

public class PlaceIndexTests
{
    private static PlaceIndex Sample() => new(
    [
        // In population order, as the baked file is.
        new Place("Tokyo", "Tokyo", "JP", 35.6895, 139.6917, 9_733_276),
        new Place("São Paulo", "Sao Paulo", "BR", -23.5475, -46.6361, 12_400_232),
        new Place("Paris", "Paris", "FR", 48.8534, 2.3488, 2_138_551),
        new Place("Zürich", "Zurich", "CH", 47.3667, 8.55, 341_730),
        new Place("Whitehorse", "Whitehorse", "CA", 60.7161, -135.0537, 28_201),
        new Place("Paris", "Paris", "US", 33.6609, -95.5555, 24_782),
        new Place("East Paris", "East Paris", "US", 42.9, -85.5, 1_000),
    ], PlaceIndex.GeoNamesAttribution);

    [Fact]
    public void A_prefix_match_comes_before_one_that_merely_contains_the_text()
    {
        var hits = Sample().Search("paris", 5);
        Assert.Equal("Paris", hits[0].Name);
        Assert.Equal("FR", hits[0].Country);
        Assert.Equal("Paris", hits[1].Name);
        Assert.Equal("US", hits[1].Country);
        Assert.Equal("East Paris", hits[2].Name);
    }

    [Fact]
    public void Accents_are_ignored_both_ways_round()
    {
        Assert.Equal("São Paulo", Sample().Search("sao paulo")[0].Name);
        Assert.Equal("Zürich", Sample().Search("zurich")[0].Name);
        // And the accented spelling finds it too, which is the half that is easy to forget.
        Assert.Equal("Zürich", Sample().Search("zürich")[0].Name);
    }

    [Fact]
    public void Folding_does_not_need_ICU()
    {
        // String.Normalize throws on a runtime built without ICU, which is the ordinary case in
        // the browser. Nothing here may depend on it.
        Assert.Equal("sao paulo", PlaceIndex.Fold("São Paulo"));
        Assert.Equal("zurich", PlaceIndex.Fold("ZÜRICH"));
        Assert.Equal("malmo", PlaceIndex.Fold("Malmö"));
    }

    [Fact]
    public void Searching_for_nothing_returns_nothing()
    {
        Assert.Empty(Sample().Search(""));
        Assert.Empty(Sample().Search("   "));
        Assert.Empty(Sample().Search("tokyo", limit: 0));
        Assert.Empty(Sample().Search("qqzzxx"));
    }

    [Fact]
    public void The_limit_is_honoured()
    {
        Assert.Single(Sample().Search("paris", 1));
        Assert.Equal(2, Sample().Search("paris", 2).Count);
    }

    [Fact]
    public void A_place_knows_where_it_is_in_Mercator()
    {
        var tokyo = Sample().Search("tokyo")[0].ToMercator();
        Assert.InRange(tokyo.X, 15_500_000, 15_600_000);
        Assert.InRange(tokyo.Y, 4_200_000, 4_300_000);
    }

    [Fact]
    public void A_written_index_reads_back_identically()
    {
        var before = Sample();
        using var ms = new MemoryStream();
        PlaceIndex.Write(ms, before.All, before.Attribution);
        ms.Position = 0;

        var after = PlaceIndex.Load(ms);
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before.Attribution, after.Attribution);
        for (var i = 0; i < before.Count; i++)
        {
            Assert.Equal(before.All[i].Name, after.All[i].Name);
            Assert.Equal(before.All[i].Country, after.All[i].Country);
            Assert.Equal(before.All[i].Latitude, after.All[i].Latitude, 4);
            Assert.Equal(before.All[i].Longitude, after.All[i].Longitude, 4);
            Assert.Equal(before.All[i].Population, after.All[i].Population);
        }
    }

    [Fact]
    public void A_gzipped_index_and_a_plain_one_both_load()
    {
        var before = Sample();
        using var plain = new MemoryStream();
        PlaceIndex.Write(plain, before.All, before.Attribution);

        using var zipped = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(zipped, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            PlaceIndex.Write(gz, before.All, before.Attribution);

        plain.Position = 0;
        zipped.Position = 0;
        Assert.Equal(before.Count, PlaceIndex.Load(plain).Count);
        Assert.Equal(before.Count, PlaceIndex.Load(zipped).Count);
    }

    [Fact]
    public void Rubbish_is_refused_rather_than_read_as_a_vast_list()
    {
        Assert.Throws<FormatException>(() => PlaceIndex.Load(new MemoryStream(new byte[64])));
        Assert.Throws<EndOfStreamException>(() => PlaceIndex.Load(new MemoryStream()));
    }

    [Fact]
    public void The_credit_the_licence_requires_travels_with_the_data()
    {
        Assert.Contains("GeoNames", Sample().Attribution);
        Assert.Contains("CC BY 4.0", Sample().Attribution);
    }
}

/// <summary>The file that actually ships, rather than one written to suit the test.</summary>
public class BakedPlaceFileTests
{
    private static string Path =>
        System.IO.Path.Combine(AppContext.BaseDirectory, "places", "places.bin.gz");

    [Fact]
    public void The_baked_file_holds_a_world_of_places()
    {
        Assert.True(File.Exists(Path), $"the baked place file is missing: {Path}");
        using var s = File.OpenRead(Path);
        var index = PlaceIndex.Load(s);
        Assert.True(index.Count > 20_000, $"only {index.Count} places");
        Assert.Contains("GeoNames", index.Attribution);
    }

    [Fact]
    public void Typing_a_few_letters_finds_the_city_meant()
    {
        using var s = File.OpenRead(Path);
        var index = PlaceIndex.Load(s);
        foreach (var (typed, expected, country) in new[]
        {
            ("tokyo", "Tokyo", "JP"),
            ("whitehorse", "Whitehorse", "CA"),
            ("sao paulo", "São Paulo", "BR"),
            ("vancouv", "Vancouver", "CA"),
        })
        {
            var hits = index.Search(typed, 5);
            Assert.True(hits.Count > 0, $"\"{typed}\" found nothing");
            Assert.Equal(expected, hits[0].Name);
            Assert.Equal(country, hits[0].Country);
        }
    }
}
