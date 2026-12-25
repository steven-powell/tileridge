using System.Numerics;
using TileRidge.Scene;
using TileRidge.Tiles;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// Grouping a building's published parts under the outline the schema marks hide_3d, and judging
/// the building as a whole rather than part by part.
///
/// The grouping exists for two numbers. One is a count of parts that start above the ground,
/// which is what separates a setback skyscraper from a plain shaft — nothing else in the geometry
/// does, because the Empire State Building's own tower and the Bank of America Tower's are the
/// same shape to within a few per cent. The other is how high the building's floorplates reach,
/// which is what stops a tower's own glazed fin being read as a mast standing beside it.
///
/// Coordinates here are metres, with one tile unit to the metre, so the figures read as the rules
/// are written.
/// </summary>
public class BuildingSitesTests
{
    private static Vector2[] Box(float x0, float y0, float x1, float y1) =>
        [new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1)];

    /// <summary>The same rectangle as <see cref="Box"/>, with each side cut into fifty.</summary>
    private static Vector2[] ManySided(float x0, float y0, float x1, float y1)
    {
        const int PerSide = 50;
        var ring = new Vector2[PerSide * 4];
        for (var i = 0; i < PerSide; i++)
        {
            var t = (float)i / PerSide;
            ring[i] = new(x0 + (x1 - x0) * t, y0);
            ring[PerSide + i] = new(x1, y0 + (y1 - y0) * t);
            ring[PerSide * 2 + i] = new(x1 - (x1 - x0) * t, y1);
            ring[PerSide * 3 + i] = new(x0, y1 - (y1 - y0) * t);
        }
        return ring;
    }

    private static TileBuilding Part(float x0, float y0, float x1, float y1, float h, float min) =>
        new(Box(x0, y0, x1, y1), h, min);

    private static BuildingSites Group(List<TileSite> sites, List<TileBuilding> parts) =>
        new(sites, parts, 1.0);

    [Fact]
    public void Tiers_are_counted_only_above_the_ground_and_only_when_they_are_a_real_floorplate()
    {
        var site = new TileSite(Box(0, 0, 100, 100), 400);
        var parts = new List<TileBuilding>
        {
            Part(5, 5, 95, 95, 100, 0),        // rises from the pavement: not a tier
            Part(10, 10, 90, 90, 200, 100),    // a tier, 6400 m2
            Part(15, 15, 85, 85, 300, 200),    // a tier, 4900 m2
            Part(20, 20, 80, 80, 400, 300),    // a tier, 3600 m2
            Part(48, 48, 52, 52, 440, 400),    // an antenna: 16 m2, too small to be a tier
        };
        var shape = Group([site], parts).SiteOf(parts[0].Ring);
        Assert.Equal(3, shape.SetbackTiers);
        Assert.False(shape.AllGlass);          // three tiers is a setback skyscraper
    }

    [Fact]
    public void A_part_outside_the_outline_is_not_counted_against_it()
    {
        var site = new TileSite(Box(0, 0, 100, 100), 400);
        var inside = Part(5, 5, 95, 95, 200, 50);
        var outside = Part(300, 300, 390, 390, 200, 50);
        var sites = Group([site], [inside, outside]);
        Assert.Equal(1, sites.SiteOf(inside.Ring).SetbackTiers);
        Assert.Equal(0, sites.SiteOf(outside.Ring).SetbackTiers);
    }

    [Fact]
    public void A_building_no_outline_surrounds_is_judged_on_its_own()
    {
        // Most of the world. Only a multi-part building gets an outline at all, so the common
        // case has to be the quiet one.
        var lone = Part(10, 10, 50, 50, 30, 0);
        Assert.Equal(SiteShape.Ungrouped, Group([], [lone]).SiteOf(lone.Ring));
        Assert.Equal(SiteShape.Ungrouped, BuildingSites.None.SiteOf(lone.Ring));
    }

    [Fact]
    public void An_L_shaped_outline_does_not_claim_what_sits_in_its_notch()
    {
        // The bounding box is the whole square; the outline is only the L. A part in the notch
        // is a different building and must not be counted, which is the bounding-box prefilter
        // being a prefilter rather than the answer.
        var l = new TileSite(
            [new(0, 0), new(100, 0), new(100, 40), new(40, 40), new(40, 100), new(0, 100)], 200);
        var inArm = Part(2, 45, 38, 98, 150, 50);
        var inNotch = Part(55, 55, 95, 95, 150, 50);
        var sites = Group([l], [inArm, inNotch]);
        Assert.Equal(1, sites.SiteOf(inArm.Ring).SetbackTiers);
        Assert.Equal(0, sites.SiteOf(inNotch.Ring).SetbackTiers);
    }

    [Fact]
    public void A_tower_of_slabs_from_the_pavement_is_glass_all_over_and_so_are_its_fins()
    {
        // The Bank of America Tower in miniature: two shafts with a floorplate, a thin facet
        // beside them, a spire above them and a podium under them. Judged part by part the
        // facet came out a mast and the podium a stone block, which is a tower glass up one
        // side and not the other.
        var site = new TileSite(Box(0, 0, 120, 120), 240);
        var shaft = Part(10, 10, 45, 45, 240, 0);          // 1225 m2, 240 m
        var otherShaft = Part(50, 10, 83, 43, 236, 0);     // 1089 m2
        var facet = Part(90, 10, 102, 32, 257, 0);         // 264 m2, slender, plain
        var spire = Part(58, 58, 63, 63, 366, 0);          // 25 m2, clear above everything
        var podium = Part(5, 90, 115, 115, 30, 0);
        var sites = Group([site], [shaft, otherShaft, facet, spire, podium]);

        var shape = sites.SiteOf(shaft.Ring);
        Assert.True(shape.AllGlass);
        Assert.Equal(240, shape.FloorplateMetres);

        FacadeVariant Of(TileBuilding b)
        {
            var s = sites.SiteOf(b.Ring);
            var m = BuildingSites.Measure(b, 1.0);
            return FacadeVariants.For(
                m with { SiteFloorplateMetres = s.FloorplateMetres, SiteIsGlass = s.AllGlass },
                BuildingStyle.Unknown);
        }

        Assert.Equal(FacadeVariant.Glass, Of(shaft));
        Assert.Equal(FacadeVariant.Glass, Of(otherShaft));
        Assert.Equal(FacadeVariant.Glass, Of(facet));
        Assert.Equal(FacadeVariant.Mast, Of(spire));       // 366 m against a 240 m floorplate
        Assert.NotEqual(FacadeVariant.Glass, Of(podium));  // a 30 m podium is not the tower
    }

    [Fact]
    public void Every_footprint_is_measured_from_itself_and_not_from_the_one_before_it()
    {
        // This shipped. The layer measured the ring variable before refilling it, so every
        // building in a tile was given its neighbour's footprint and the first was given none —
        // which meant the facade on a building had nothing to do with that building. The fix is
        // structural: the measurement is taken from the TileBuilding, so there is no order for
        // it to depend on. These are deliberately very different in size.
        var wide = Part(0, 0, 100, 60, 20, 0);     // 6000 m2, perimeter 320
        var narrow = Part(0, 0, 10, 10, 150, 0);   // 100 m2, perimeter 40, far too slender for floors
        var measured = new[] { wide, narrow, wide }
            .Select(b => BuildingSites.Measure(b, 1.0)).ToArray();

        Assert.Equal(6000, measured[0].FootprintSquareMetres, 1);
        Assert.Equal(320, measured[0].PerimeterMetres, 1);
        Assert.Equal(100, measured[1].FootprintSquareMetres, 1);
        Assert.Equal(40, measured[1].PerimeterMetres, 1);
        Assert.Equal(6000, measured[2].FootprintSquareMetres, 1);

        // And the shape each one implies is its own: a 150 m stick on 100 m2 is a mast, a 20 m
        // shed on 6000 m2 is not. With the bug the stick was measured as the shed.
        Assert.Equal(FacadeVariant.Mast, FacadeVariants.For(measured[1], BuildingStyle.Unknown));
        Assert.NotEqual(FacadeVariant.Mast, FacadeVariants.For(measured[0], BuildingStyle.Unknown));
    }

    [Fact]
    public void A_footprint_measured_in_tile_units_comes_out_in_ground_metres()
    {
        // Tile units are not metres, and the rules are all in metres. At 2 metres to the unit a
        // 50-unit square is a hundred metres across and ten thousand square metres in area.
        var square = Part(0, 0, 50, 50, 40, 0);
        var m = BuildingSites.Measure(square, 2.0);
        Assert.Equal(10000, m.FootprintSquareMetres, 1);
        Assert.Equal(400, m.PerimeterMetres, 1);
    }

    [Fact]
    public void The_reader_returns_the_hidden_outlines_without_ever_returning_them_as_buildings()
    {
        var tile = File.ReadAllBytes(Path.Combine(
            AppContext.BaseDirectory, "assets", "openfreemap-whitehorse-14-2045-4691.pbf"));

        var withoutSites = VectorTileReader.ReadBuildings(tile, out _);
        var outlines = new List<TileSite>();
        var withSites = VectorTileReader.ReadBuildings(tile, out _, outlines);

        // Asking for the outlines must not change what is extruded by one footprint.
        Assert.Equal(withoutSites.Count, withSites.Count);
        // The fixture's building layer has four features tagged hide_3d, and between them they
        // hold five outer rings — an outline is a multipolygon like any other footprint. Five is
        // what an independent Python decoder counts in this file, not what this reader said.
        Assert.Equal(5, outlines.Count);
        Assert.All(outlines, o => Assert.True(o.Ring.Length >= 3));
        Assert.All(outlines, o => Assert.True(o.HeightMetres > 0));
    }

    [Fact]
    public void Grouping_a_dense_tile_is_cheap_enough_to_do_on_every_tile()
    {
        // A planet tile over a city centre holds a couple of hundred outlines and a few thousand
        // parts. Walking every outline's vertices for every part is the shape of loop that cost
        // this project 14 ms a tile once already, so the bounding box comes first.
        var sites = new List<TileSite>();
        var parts = new List<TileBuilding>();
        for (int i = 0; i < 200; i++)
        {
            float x = i % 20 * 200, y = i / 20 * 200;
            // Outlines with a real number of corners, not four.
            //
            // The shape is the same square either way, and what changes is only how much a miss
            // costs when nothing rejects it first: the box test turns an outline away on four
            // comparisons whatever its outline is made of, while walking it costs a vertex each.
            // With four-cornered outlines a build with the box test deleted ran about four times
            // slower than a healthy one, which is too narrow a window for a wall clock to find
            // on a busy machine - it is why this failed once during an ordinary run with five
            // other sessions on the box, and why every attempt to steady it by taking the best
            // of several readings stopped it noticing the deletion at all: repeating the loop
            // warms it, and the broken version gains more from that than the healthy one does.
            //
            // A tile's real outlines have dozens of corners. Giving them that widens the gap to
            // twenty times, and a threshold in the middle of a gap that wide does not care much
            // what else the machine is doing.
            sites.Add(new TileSite(ManySided(x, y, x + 180, y + 180), 100));
        }
        for (int i = 0; i < 4000; i++)
        {
            float x = i % 64 * 62, y = i / 64 * 62;
            parts.Add(Part(x, y, x + 40, y + 40, 80, i % 3 == 0 ? 20 : 0));
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var grouped = Group(sites, parts);
        foreach (var p in parts) grouped.SiteOf(p.Ring);
        sw.Stop();
        // Two hundred: four times what a healthy run costs and a quarter of what a broken one
        // does. Measured on a machine with five other sessions on it, healthy came in at 37, 39
        // and 45 ms and the same code with the box test deleted at 819, 879 and 820.
        Assert.True(sw.Elapsed.TotalMilliseconds < 200,
            $"grouping 4000 parts under 200 outlines took {sw.Elapsed.TotalMilliseconds:F1} ms");
    }
}
