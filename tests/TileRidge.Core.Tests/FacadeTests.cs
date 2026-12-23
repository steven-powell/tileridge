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
        Assert.Equal(expected, FacadeVariants.For(height, area, minHeight, style));
    }

    [Fact]
    public void A_variant_is_chosen_even_when_nothing_classified_the_building()
    {
        // Classification only runs when the colour switch is on, and even then it places about
        // a third of a dense centre — which is exactly where facades are seen. So the variant
        // must never depend on it.
        foreach (var height in new double[] { 4, 9, 20, 45, 120 })
        {
            var v = FacadeVariants.For(height, 400, 0, BuildingStyle.Unknown);
            Assert.True(FacadeVariants.BayMetres(v) > 0);
            Assert.True(FacadeVariants.StoreyMetres(v) > 0);
        }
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
