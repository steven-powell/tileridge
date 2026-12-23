using System.Numerics;
using Xunit;
using TileRidge.Scene;

namespace TileRidge.Core.Tests;

/// <summary>
/// Where a wall's windows sit, and which facade a building wears.
///
/// The coordinates are worked out when the mesh is built, not in the shader, because only the
/// mesh knows how long a wall is. A shader given a position can only project it onto some axis,
/// and that puts the first pane's edge wherever the model origin falls — a sliced pane at both
/// ends of every wall, which is what this used to look like.
/// </summary>
public class FacadeTests
{
    private static List<Vector2> Rect(float w, float d) =>
        [new(0, 0), new(w, 0), new(w, d), new(0, d)];

    /// <summary>Wall vertices only: a roof is measured in plan and is fractional by design.</summary>
    private static (Vector3 P, Vector2 Wall)[] Vertices(MeshBuilder m)
    {
        var v = m.Vertices;
        var all = new List<(Vector3, Vector2)>();
        for (var i = 0; i < v.Length; i += MeshBuilder.Stride)
        {
            // A wall faces sideways; a cap or a roof slope does not.
            if (MathF.Abs(v[i + 5]) > 0.01f) continue;
            all.Add((new Vector3(v[i], v[i + 1], v[i + 2]), new Vector2(v[i + 8], v[i + 9])));
        }
        return all.ToArray();
    }

    [Fact]
    public void A_roof_is_measured_in_plan_so_a_block_of_them_is_not_one_flat_tone()
    {
        // Roofs have no wall to run along. Left at the default they all came out at (0, 0),
        // which made the mottle one constant for every roof in a city and left the shader's
        // "no window light on a roof" factor with nothing to switch off.
        var m = new MeshBuilder { BayMetres = 3f, StoreyMetres = 3.4f };
        m.AddExtrudedPolygon(Rect(30, 20), 0, 12);

        var v = m.Vertices;
        var capWall = new List<Vector2>();
        for (var i = 0; i < v.Length; i += MeshBuilder.Stride)
            if (MathF.Abs(v[i + 5]) > 0.5f)
                capWall.Add(new Vector2(v[i + 8], v[i + 9]));

        Assert.NotEmpty(capWall);
        Assert.True(capWall.Distinct().Count() > 2, "every cap vertex got the same coordinate");
        Assert.Contains(capWall, w => w.X > 1f || w.Y > 1f);
    }

    [Fact]
    public void Every_wall_carries_a_whole_number_of_bays_and_storeys()
    {
        // A wall 10 long with 3-metre bays gets three of them, not 3.33: whole at both corners.
        var m = new MeshBuilder { BayMetres = 3f, StoreyMetres = 3.4f };
        m.AddExtrudedPolygon(Rect(10, 7), 0, 12);

        foreach (var (_, wall) in Vertices(m))
        {
            Assert.Equal(MathF.Round(wall.X), wall.X, 3);
            Assert.Equal(MathF.Round(wall.Y), wall.Y, 3);
        }
    }

    [Fact]
    public void A_wall_gets_the_bay_count_its_length_asks_for()
    {
        var m = new MeshBuilder { BayMetres = 3f, StoreyMetres = 4f };
        m.AddExtrudedPolygon(Rect(12, 6), 0, 12);
        var bays = Vertices(m).Select(v => v.Wall.X).Where(x => x > 0).Distinct().ToList();
        // The 12-long walls take four bays, the 6-long ones two.
        Assert.Contains(4f, bays);
        Assert.Contains(2f, bays);
        // And three storeys up a 12-metre wall at four metres each.
        Assert.Contains(3f, Vertices(m).Select(v => v.Wall.Y).Distinct());
    }

    [Fact]
    public void A_wall_shorter_than_one_bay_still_gets_a_whole_one()
    {
        // Rounding to nought would divide by zero in the shader and stripe the whole wall.
        var m = new MeshBuilder { BayMetres = 10f, StoreyMetres = 10f };
        m.AddExtrudedPolygon(Rect(2, 2), 0, 2);
        foreach (var (_, wall) in Vertices(m)) Assert.True(wall.X <= 1f && wall.Y <= 1f);
        Assert.Contains(1f, Vertices(m).Select(v => v.Wall.X));
    }

    [Theory]
    // A low building covering a lot of ground is a shed whatever is inside it.
    [InlineData(8, 3000, 0, BuildingStyle.Unknown, FacadeVariant.Blank)]
    // A tall one is an office or a tower block.
    [InlineData(60, 900, 0, BuildingStyle.Unknown, FacadeVariant.CurtainWall)]
    // The ordinary street.
    [InlineData(9, 200, 0, BuildingStyle.Unknown, FacadeVariant.Domestic)]
    // What the classifier knows wins over the shape.
    [InlineData(9, 200, 0, BuildingStyle.Industrial, FacadeVariant.Blank)]
    [InlineData(9, 200, 0, BuildingStyle.Civic, FacadeVariant.Tall)]
    [InlineData(40, 200, 0, BuildingStyle.Residential, FacadeVariant.CurtainWall)]
    public void The_variant_comes_from_shape_and_is_refined_by_use(
        double height, double area, double minHeight, BuildingStyle style, FacadeVariant expected)
    {
        Assert.Equal(expected, FacadeVariants.For(Square(height, area, minHeight), style));
    }

    /// <summary>A square footprint of the given area: the plainest outline there is.</summary>
    private static BuildingShape Square(
        double height, double area, double minHeight = 0, int slices = 0) =>
        new(height, minHeight, area, 4 * Math.Sqrt(area), slices);

    [Fact]
    public void A_variant_is_chosen_even_when_nothing_classified_the_building()
    {
        // Classification only runs when the colour switch is on, and even then it places about
        // a third of a dense centre — which is exactly where facades are seen. So the variant
        // must never depend on it.
        foreach (var height in new double[] { 4, 9, 20, 45, 120 })
        {
            var v = FacadeVariants.For(Square(height, 400), BuildingStyle.Unknown);
            Assert.True(FacadeVariants.BayMetres(v) > 0);
            Assert.True(FacadeVariants.StoreyMetres(v) > 0);
        }
    }

    [Theory]
    // Measured from the tiles these rules were designed against, to the metre, including what
    // the hide_3d outline around each building says about it. Named cases, because every other
    // check here is relative and a relative check passed a whole session with Fresnel inverted.
    //
    // The CN Tower, Toronto. The tile publishes no outline around it, so there is no site: shaft,
    // one of the three legs, and two antenna segments. None has a storey in it.
    [InlineData(440, 0, 281, 63, 0, false, FacadeVariant.Mast)]      // the shaft, ground to pod
    [InlineData(330, 0, 149, 55, 0, false, FacadeVariant.Mast)]      // a leg
    [InlineData(530, 505, 38, 23, 0, false, FacadeVariant.Mast)]     // the antenna, 25 m at 505
    [InlineData(457, 440, 413, 73, 0, false, FacadeVariant.Mast)]    // the widest antenna segment
    // The Bank of America Tower, New York, 2009: slabs and fins from the pavement, no tier above
    // the ground anywhere in it, tallest floorplate 240 m. The whole thing wears one skin.
    [InlineData(240, 0, 1098, 127, 240, true, FacadeVariant.Glass)]  // a shaft
    [InlineData(236, 0, 1031, 136, 240, true, FacadeVariant.Glass)]  // the other shaft
    [InlineData(257, 0, 274, 73, 240, true, FacadeVariant.Glass)]    // a facet, as slender as a mast
    [InlineData(245, 0, 225, 65, 240, true, FacadeVariant.Glass)]    // and another
    [InlineData(366, 0, 26, 20, 240, true, FacadeVariant.Mast)]      // the spire, clear above it all
    [InlineData(30, 0, 3843, 419, 240, true, FacadeVariant.CurtainWall)]  // the podium is not the tower
    // 30 Hudson Yards, New York, 2019.
    [InlineData(395, 0, 1562, 157, 395, true, FacadeVariant.Glass)]
    // The Empire State Building, 1931. Its two ground-rising parts are the same shape as a modern
    // tower and nothing about them alone says otherwise; what says otherwise is the six
    // floorplate-sized tiers stacked above them, which make the whole site not glass.
    [InlineData(330, 0, 769, 113, 330, false, FacadeVariant.CurtainWall)]
    [InlineData(320, 0, 1157, 121, 330, false, FacadeVariant.CurtainWall)]
    [InlineData(444, 330, 56, 30, 330, false, FacadeVariant.Mast)]   // its own mast
    public void Named_buildings_get_the_facade_they_were_measured_for(
        double height, double minHeight, double area, double perimeter,
        double siteFloorplate, bool siteIsGlass, FacadeVariant expected)
    {
        var shape = new BuildingShape(height, minHeight, area, perimeter, siteFloorplate, siteIsGlass);
        Assert.Equal(expected, FacadeVariants.For(shape, BuildingStyle.Unknown));
    }

    [Fact]
    public void A_stadium_roof_is_not_a_glass_tower()
    {
        // Eighteen storeys high, six thousand square metres on the ground and round enough to
        // pass every other test. Without a lower bound on how tall it is for its base, a dome
        // came out mirror-glazed.
        var dome = new BuildingShape(63, 0, 6424, 290);
        Assert.NotEqual(FacadeVariant.Glass, FacadeVariants.For(dome, BuildingStyle.Unknown));
    }

    [Fact]
    public void A_mast_stays_a_mast_whatever_the_classifier_says_about_it()
    {
        // The classifier only runs with the colour switch on. If the mast test sat below it, the
        // CN Tower would grow windows the moment someone turned colouring on.
        var shaft = new BuildingShape(440, 0, 281, 63, 0);
        foreach (var style in Enum.GetValues<BuildingStyle>())
            Assert.Equal(FacadeVariant.Mast, FacadeVariants.For(shaft, style));
    }

    [Fact]
    public void A_glazed_fin_is_not_mistaken_for_a_mast()
    {
        // As slender as a mast and nowhere near as plain: these are the facets of the Bank of
        // America Tower, measured. A blank stripe down the face of a glass tower is worse than
        // a window grid on it.
        foreach (var (h, area, perim) in new[] { (279.0, 175.0, 70.0), (262.0, 305.0, 117.0) })
            Assert.NotEqual(
                FacadeVariant.Mast,
                FacadeVariants.For(new BuildingShape(h, 0, area, perim, 0), BuildingStyle.Unknown));
    }

    [Fact]
    public void A_thin_slice_high_up_is_not_counted_as_eighteen_floors()
    {
        // The CN Tower's observation decks are 8 to 22 metres thick and sit 330 metres up.
        // Measured from the ground they are a hundred storeys; measured from their own underside
        // they are two or three, which is what they are.
        foreach (var (h, min, area, perim) in
                 new[] { (370.0, 360.0, 1146.0, 120.0), (338.0, 330.0, 1400.0, 133.0) })
            Assert.NotEqual(
                FacadeVariant.Glass,
                FacadeVariants.For(new BuildingShape(h, min, area, perim, 0), BuildingStyle.Unknown));
    }

    [Fact]
    public void The_style_and_the_variant_share_one_float_without_treading_on_each_other()
    {
        // The three shaders read the palette index as the low three bits. A style written wider
        // than that would index past the end of an eight-entry palette, and a variant written
        // lower would change a building's colour.
        for (var style = 0; style < MeshBuilder.StyleCount; style++)
        for (var variant = 0; variant < 4; variant++)
        {
            var packed = style + variant * MeshBuilder.VariantScale;
            Assert.Equal(style, (int)(packed % MeshBuilder.StyleCount));
            Assert.Equal(variant, (int)MathF.Floor(packed / MeshBuilder.VariantScale % 8f));
            // And a roof on top of both.
            var roofed = packed + MeshBuilder.RoofBit;
            Assert.Equal(style, (int)(roofed % MeshBuilder.StyleCount));
            Assert.True(roofed >= MeshBuilder.RoofBit);
        }
    }
}
