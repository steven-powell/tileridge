using System.Numerics;
using Xunit;
using TileRidge.Scene;

namespace TileRidge.Core.Tests;

/// <summary>
/// Putting a pitched roof on the buildings that look like houses.
///
/// The rule is a guess about shape and size, because there is no roof shape in the tiles and
/// barely any in OpenStreetMap. What these check is not that the guess is right — it cannot be,
/// for every building — but that it is applied where it is meant to be, that it never changes
/// how tall a building is, and that everything it declines to touch comes out byte for byte as
/// it did before.
/// </summary>
public class RoofTests
{
    private static List<Vector2> Rect(float width, float depth) =>
    [
        new(0, 0), new(width, 0), new(width, depth), new(0, depth),
    ];

    private static float TopOf(MeshBuilder m)
    {
        var v = m.Vertices;
        var top = float.MinValue;
        for (var i = 0; i < v.Length; i += MeshBuilder.Stride) top = Math.Max(top, v[i + 2]);
        return top;
    }

    [Fact]
    public void A_roofed_building_is_exactly_as_tall_as_a_flat_one()
    {
        // The tiles publish one height for the whole building, roof included. If the roof were
        // added on top instead of carved out of it, every house in a street would grow.
        var ring = Rect(10, 8);
        var flat = new MeshBuilder();
        flat.AddExtrudedPolygon(ring, 0, 9);

        var roofed = new MeshBuilder();
        roofed.AddExtrudedPolygonWithRoof(ring, 0, 9, roofHeight: 2.5f, inset: 4f);

        Assert.Equal(TopOf(flat), TopOf(roofed), 3);
    }

    [Fact]
    public void Roof_faces_are_marked_as_roof_and_walls_are_not()
    {
        // A 32-degree slope still has a normal pointing most of the way up, so the shaders
        // cannot tell roof from wall by the normal alone: they read this bit.
        var m = new MeshBuilder();
        m.Style = (float)BuildingStyle.Residential;
        m.AddExtrudedPolygonWithRoof(Rect(12, 8), 0, 9, roofHeight: 2.5f, inset: 4f);

        var v = m.Vertices;
        int roofVerts = 0, wallVerts = 0;
        for (var i = 0; i < v.Length; i += MeshBuilder.Stride)
        {
            var style = v[i + 7];
            if (style >= MeshBuilder.RoofBit) roofVerts++; else wallVerts++;
            // The style itself survives the flag in either case.
            Assert.Equal((float)BuildingStyle.Residential, style % MeshBuilder.RoofBit);
        }
        Assert.True(roofVerts > 0, "no roof vertices");
        Assert.True(wallVerts > 0, "no wall vertices");
    }

    [Fact]
    public void A_long_building_gets_a_ridge_and_a_square_one_gets_a_hip()
    {
        // The same few lines give both: the inset ring collapses towards a line on a long
        // rectangle and stays a rectangle on a square one.
        var rules = new RoofRules { Enabled = true };
        var longHouse = rules.For(Rect(24, 7), 8, 0);
        var squareHouse = rules.For(Rect(14, 14), 8, 0);
        Assert.NotNull(longHouse);
        Assert.NotNull(squareHouse);

        // The narrow one is limited by its width, the square one by the depth ceiling.
        Assert.True(longHouse!.Value.InsetMetres <= 3.6f, $"inset {longHouse.Value.InsetMetres}");
        Assert.True(squareHouse!.Value.RoofHeightMetres <= 4.01f, $"roof {squareHouse.Value.RoofHeightMetres}");
    }

    [Theory]
    // Too tall: a gable on an eight-storey block looks like a toy.
    [InlineData(20, 14, 30, 0)]
    // Too big a footprint: a warehouse is low and simple too, and a 4,000 square metre gable
    // is a circus tent.
    [InlineData(60, 60, 8, 0)]
    // A part that starts above the ground is a tower on a podium, not a building with a roof.
    [InlineData(12, 10, 30, 10)]
    // Too thin to carry one.
    [InlineData(40, 2, 6, 0)]
    public void The_rule_declines_what_is_not_a_house(float w, float d, double height, double minHeight)
    {
        var rules = new RoofRules { Enabled = true };
        Assert.Null(rules.For(Rect(w, d), height, minHeight));
    }

    [Fact]
    public void Off_by_default_and_nothing_changes_when_it_is()
    {
        Assert.Null(new RoofRules().For(Rect(10, 8), 8, 0));
    }

    [Fact]
    public void A_building_the_rule_declines_is_built_byte_for_byte_as_before()
    {
        // The whole of a city is in this case, so the one thing that must not change is the
        // mesh for everything the rule does not touch.
        var ring = Rect(50, 40);
        var before = new MeshBuilder();
        before.AddExtrudedPolygon(ring, 0, 40);

        var after = new MeshBuilder();
        var rules = new RoofRules { Enabled = true };
        var roof = rules.For(ring, 40, 0);
        Assert.Null(roof);
        after.AddExtrudedPolygon(ring, 0, 40);

        Assert.Equal(before.Vertices, after.Vertices);
        Assert.Equal(before.Indices, after.Indices);
    }

    [Fact]
    public void Building_a_roof_says_whether_it_built_one()
    {
        // The fallback to a flat top is silent by design, so counting the rule's yeses instead
        // of what was built reported 1,738 roofs on a suburb where about a thousand were made.
        var m = new MeshBuilder();
        Assert.True(m.AddExtrudedPolygonWithRoof(Rect(12, 9), 0, 9, 2.5f, 3.5f));
        Assert.False(m.AddExtrudedPolygonWithRoof(Rect(12, 9), 0, 9, 2f, 500f));
    }

    [Fact]
    public void A_narrow_arm_gets_a_shallower_roof_rather_than_none()
    {
        // An L-shaped house has an arm narrower than the whole footprint's half-width, so the
        // inset the rule works out folds there. Before the retry the whole building went flat.
        List<System.Numerics.Vector2> ell =
        [
            new(0, 0), new(20, 0), new(20, 6), new(7, 6), new(7, 18), new(0, 18),
        ];
        var m = new MeshBuilder();
        Assert.True(m.AddExtrudedPolygonWithRoof(ell, 0, 9, roofHeight: 2.5f, inset: 4f),
            "an L-shaped house got no roof at all");
    }

    [Fact]
    public void An_impossible_inset_falls_back_to_a_flat_top_rather_than_a_crease()
    {
        // Asked to pull the outline further in than it can go. A collapsed ring would be a
        // fold through itself; a flat top is the honest answer.
        var ring = Rect(10, 8);
        var flat = new MeshBuilder();
        flat.AddExtrudedPolygon(ring, 0, 9);

        var silly = new MeshBuilder();
        silly.AddExtrudedPolygonWithRoof(ring, 0, 9, roofHeight: 2f, inset: 50f);

        Assert.Equal(flat.Vertices, silly.Vertices);
    }

    [Fact]
    public void A_spiky_outline_is_left_alone()
    {
        // The inset that makes the roof is a straight offset, which behaves on a simple ring
        // and folds through itself on a star.
        var star = new List<Vector2>();
        for (var i = 0; i < 12; i++)
        {
            var a = i * Math.PI / 6;
            var r = i % 2 == 0 ? 8.0 : 2.0;
            star.Add(new Vector2((float)(Math.Cos(a) * r), (float)(Math.Sin(a) * r)));
        }
        Assert.Null(new RoofRules { Enabled = true }.For(star, 8, 0));
    }
}
