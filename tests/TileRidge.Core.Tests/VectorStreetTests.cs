using System.Numerics;
using TileRidge.Tiles;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// Reading roads out of a real vector tile — the same tile the building tests use, so what is
/// checked here is the file a live service actually sends rather than one written to suit.
/// </summary>
public class VectorStreetTests
{
    private static byte[] Tile() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "assets",
                                       "openfreemap-whitehorse-14-2045-4691.pbf"));

    [Fact]
    public void Streets_are_found_in_a_real_tile()
    {
        var streets = VectorTileReader.ReadStreets(Tile(), out var extent);
        Assert.Equal(4096, extent);
        Assert.NotEmpty(streets);
        Assert.All(streets, s => Assert.True(s.Length >= 2));
    }

    [Fact]
    public void A_street_is_an_open_line_not_a_closed_ring()
    {
        // The building reader closes its rings. A road that came back closed would mean the line
        // decoder was the ring decoder wearing a different name, and traffic would drive in
        // circles round every block.
        var streets = VectorTileReader.ReadStreets(Tile(), out _);
        var open = streets.Count(s => Vector2.Distance(s[0], s[^1]) > 1f);
        Assert.True(open > streets.Count / 2, $"only {open} of {streets.Count} streets are open lines");
    }

    [Fact]
    public void Streets_and_buildings_share_the_same_tile_coordinates()
    {
        // Both are converted to the world with the same arithmetic, so a disagreement here would
        // put the traffic in the next tile along.
        var streets = VectorTileReader.ReadStreets(Tile(), out var streetExtent);
        VectorTileReader.ReadBuildings(Tile(), out var buildingExtent);
        Assert.Equal(buildingExtent, streetExtent);

        // Tiles carry a buffer beyond their own edges, so a little outside is expected; a long
        // way outside would mean the coordinates were being accumulated wrongly.
        var points = streets.SelectMany(s => s).ToList();
        Assert.All(points, p =>
        {
            Assert.InRange(p.X, -streetExtent, streetExtent * 2);
            Assert.InRange(p.Y, -streetExtent, streetExtent * 2);
        });
    }

    [Fact]
    public void Railways_and_footpaths_are_left_out()
    {
        // Nothing asserts the exact count, which would just pin down this one tile. What matters
        // is that the class filter does something: the layer holds more lines than this.
        var streets = VectorTileReader.ReadStreets(Tile(), out _);
        Assert.NotEmpty(streets);
        Assert.True(streets.Count < 4000, $"{streets.Count} streets looks like the filter did nothing");
    }

    [Fact]
    public void A_tile_with_nothing_in_it_yields_no_streets()
    {
        Assert.Empty(VectorTileReader.ReadStreets([], out _));
        Assert.Empty(VectorTileReader.ReadStreets([0x00, 0x01, 0x02], out _));
    }
}
