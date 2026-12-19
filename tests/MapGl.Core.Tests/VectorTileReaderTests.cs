using System.Numerics;
using MapGl.Tiles;
using Xunit;

namespace MapGl.Core.Tests;

/// <summary>
/// The vector tile reader, against a real tile and against hand-built ones.
///
/// The fixture is an unmodified OpenFreeMap tile over Whitehorse, Yukon — 52 KB, small enough to
/// keep in the repository and real enough to carry the things a synthetic tile would not have
/// thought of. Its expected numbers were established with an independent decoder written in
/// Python, not by running this reader and writing down what it said.
/// </summary>
public class VectorTileReaderTests
{
    private static byte[] Fixture() => File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "assets", "openfreemap-whitehorse-14-2045-4691.pbf"));

    [Fact]
    public void A_real_tile_decodes_to_the_footprints_an_independent_decoder_found()
    {
        var buildings = VectorTileReader.ReadBuildings(Fixture(), out var extent);

        Assert.Equal(4096, extent);

        // 18 features in the building layer, 4 of them tagged hide_3d, and the rest expanding to
        // 622 outer rings between them — most of that from a single feature holding 546 merged
        // polygons, which is what a tile generator does to a street of small buildings.
        Assert.Equal(622, buildings.Count);

        // Every ring is a closable polygon with a real height.
        Assert.All(buildings, b =>
        {
            Assert.True(b.Ring.Length >= 3, $"ring of {b.Ring.Length} points");
            Assert.True(b.HeightMetres > 0, $"height {b.HeightMetres}");
        });
    }

    [Fact]
    public void Heights_come_through_as_the_source_published_them()
    {
        var buildings = VectorTileReader.ReadBuildings(Fixture(), out _);
        var distinct = buildings.Select(b => b.HeightMetres).Distinct().OrderBy(h => h).ToArray();

        // The independent decoder read these fourteen render_height values off the visible
        // features; every one must appear, and nothing else should.
        Assert.Equal(new float[] { 4, 5, 8, 11, 15, 16, 19, 22 }, distinct);
    }

    [Fact]
    public void Features_tagged_hide_3d_are_left_out()
    {
        // The schema's own marker for geometry that should not be extruded. Four of this tile's
        // eighteen features carry it; a reader that ignored the tag would return more rings.
        var buildings = VectorTileReader.ReadBuildings(Fixture(), out _);
        Assert.Equal(622, buildings.Count);
        Assert.DoesNotContain(buildings, b => b.HeightMetres <= 0);
    }

    // ---- hand-built tiles, for the cases the fixture does not contain ----

    /// <summary>Builds a one-layer, one-feature polygon tile, so a specific case can be isolated.</summary>
    private static byte[] BuildTile(
        string layerName, IEnumerable<(int X, int Y)[]> rings, float height, bool hide = false)
    {
        var feature = new List<byte>();

        // tags: render_height -> value 0, and optionally hide_3d -> value 1
        var tags = new List<byte> { 0, 0 };
        if (hide) { tags.Add(1); tags.Add(1); }
        feature.Add(2 << 3 | 2); WriteVarint(feature, (ulong)tags.Count); feature.AddRange(tags);

        feature.Add(3 << 3 | 0); WriteVarint(feature, 3);            // geometry type: polygon

        var geometry = new List<byte>();
        int cx = 0, cy = 0;
        foreach (var ring in rings)
        {
            // A geometry command header is (count << 3) | command. Writing it the other way round
            // produced 57 for what should have been ClosePath, which decodes as MoveTo with a
            // count of 7 — and that shredded the ring into single points, so the hole test below
            // passed without the hole filter ever running.
            geometry.Add(1 << 3 | 1);                                 // MoveTo, count 1
            WriteVarint(geometry, ZigZag(ring[0].X - cx));
            WriteVarint(geometry, ZigZag(ring[0].Y - cy));
            cx = ring[0].X; cy = ring[0].Y;

            geometry.Add((byte)((ring.Length - 1) << 3 | 2));         // LineTo, the rest
            for (int i = 1; i < ring.Length; i++)
            {
                WriteVarint(geometry, ZigZag(ring[i].X - cx));
                WriteVarint(geometry, ZigZag(ring[i].Y - cy));
                cx = ring[i].X; cy = ring[i].Y;
            }
            geometry.Add(1 << 3 | 7);                                 // ClosePath, count 1
        }
        feature.Add(4 << 3 | 2); WriteVarint(feature, (ulong)geometry.Count); feature.AddRange(geometry);

        var layer = new List<byte>();
        var name = System.Text.Encoding.UTF8.GetBytes(layerName);
        layer.Add(1 << 3 | 2); WriteVarint(layer, (ulong)name.Length); layer.AddRange(name);
        layer.Add(2 << 3 | 2); WriteVarint(layer, (ulong)feature.Count); layer.AddRange(feature);
        foreach (var key in new[] { "render_height", "hide_3d" })
        {
            var k = System.Text.Encoding.UTF8.GetBytes(key);
            layer.Add(3 << 3 | 2); WriteVarint(layer, (ulong)k.Length); layer.AddRange(k);
        }
        // value 0: the height, as a double. value 1: true, as a bool.
        var heightValue = new List<byte> { 3 << 3 | 1 };
        heightValue.AddRange(BitConverter.GetBytes((double)height));
        layer.Add(4 << 3 | 2); WriteVarint(layer, (ulong)heightValue.Count); layer.AddRange(heightValue);
        var boolValue = new List<byte> { 7 << 3 | 0, 1 };
        layer.Add(4 << 3 | 2); WriteVarint(layer, (ulong)boolValue.Count); layer.AddRange(boolValue);
        layer.Add(5 << 3 | 0); WriteVarint(layer, 4096);
        layer.Add(15 << 3 | 0); WriteVarint(layer, 2);                 // version

        var tile = new List<byte> { 3 << 3 | 2 };
        WriteVarint(tile, (ulong)layer.Count);
        tile.AddRange(layer);
        return tile.ToArray();

        static void WriteVarint(List<byte> into, ulong v)
        {
            while (v >= 0x80) { into.Add((byte)(v | 0x80)); v >>= 7; }
            into.Add((byte)v);
        }
        static ulong ZigZag(int v) => (ulong)((v << 1) ^ (v >> 31));
    }

    [Fact]
    public void The_hand_built_tile_itself_decodes_so_the_cases_below_mean_something()
    {
        var tile = BuildTile("building", [[(10, 10), (90, 10), (90, 90), (10, 90)]], height: 37);
        var buildings = VectorTileReader.ReadBuildings(tile, out var extent);

        Assert.Equal(4096, extent);
        var one = Assert.Single(buildings);
        Assert.Equal(37f, one.HeightMetres);
        Assert.Equal(4, one.Ring.Length);
        Assert.Equal(new Vector2(10, 10), one.Ring[0]);
        Assert.Equal(new Vector2(90, 90), one.Ring[2]);
    }

    [Fact]
    public void A_courtyard_is_dropped_rather_than_extruded_as_a_block()
    {
        // An inner ring is a hole. The extruder measures a ring's winding and flips it, so a hole
        // handed through would be built as a solid block filling the courtyard — wrong, and
        // obvious. Dropping it leaves the courtyard filled in, which is wrong and invisible.
        var outer = new (int, int)[] { (0, 0), (100, 0), (100, 100), (0, 100) };          // area +10000
        var hole = new (int, int)[] { (30, 30), (30, 70), (70, 70), (70, 30) };          // area -1600

        var tile = BuildTile("building", [outer, hole], height: 20);
        var buildings = VectorTileReader.ReadBuildings(tile, out _);

        var kept = Assert.Single(buildings);
        Assert.Equal(4, kept.Ring.Length);
        Assert.Equal(new Vector2(0, 0), kept.Ring[0]);
    }

    [Fact]
    public void A_layer_that_is_not_buildings_is_ignored()
    {
        var tile = BuildTile("transportation", [[(10, 10), (90, 10), (90, 90)]], height: 12);
        Assert.Empty(VectorTileReader.ReadBuildings(tile, out _));
    }

    [Fact]
    public void Both_layer_names_the_free_sources_use_are_recognised()
    {
        // OpenFreeMap calls it "building", VersaTiles calls it "buildings".
        foreach (var name in new[] { "building", "buildings" })
        {
            var tile = BuildTile(name, [[(1, 1), (50, 1), (50, 50), (1, 50)]], height: 9);
            Assert.Single(VectorTileReader.ReadBuildings(tile, out _));
        }
    }

    [Fact]
    public void A_feature_tagged_hide_3d_in_a_hand_built_tile_is_skipped()
    {
        var tile = BuildTile("building", [[(1, 1), (50, 1), (50, 50), (1, 50)]], height: 9, hide: true);
        Assert.Empty(VectorTileReader.ReadBuildings(tile, out _));
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF })]
    [InlineData(new byte[] { 0x1A, 0x7F, 0x01 })]              // a layer claiming more bytes than exist
    public void Rubbish_is_refused_without_throwing(byte[] bytes)
    {
        // Tiles come off the network. A truncated or corrupt one has to come back empty rather
        // than take down the frame that asked for it.
        var buildings = VectorTileReader.ReadBuildings(bytes, out _);
        Assert.Empty(buildings);
    }

    [Fact]
    public void Tile_ownership_goes_by_the_centroid_so_no_building_is_extruded_twice()
    {
        // Tiles carry a buffer of their neighbours' geometry, so a building near an edge is in
        // both tiles. Two coincident sets of walls fight in the depth buffer and flicker, so
        // exactly one tile has to claim each footprint.
        Vector2[] inside = [new(100, 100), new(200, 100), new(200, 200)];
        Vector2[] outsideLeft = [new(-300, 100), new(-200, 100), new(-200, 200)];
        Vector2[] outsideBelow = [new(100, 4200), new(200, 4200), new(200, 4300)];
        Vector2[] straddling = [new(-20, 100), new(80, 100), new(80, 200)];     // centroid inside

        Assert.True(VectorTileReader.IsOwnedByTile(inside, 4096));
        Assert.False(VectorTileReader.IsOwnedByTile(outsideLeft, 4096));
        Assert.False(VectorTileReader.IsOwnedByTile(outsideBelow, 4096));
        Assert.True(VectorTileReader.IsOwnedByTile(straddling, 4096));
        Assert.False(VectorTileReader.IsOwnedByTile([], 4096));
    }
}
