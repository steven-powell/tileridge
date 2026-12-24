using System.Numerics;
using TileRidge.Scene;
using TileRidge.Tiles;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// Reading the wooded ground out of a tile, and planting it.
///
/// The fixture is the same unmodified OpenFreeMap tile over Whitehorse the reader's other tests
/// use. Its expected numbers were established with an independent decoder written in Python — 22
/// polygon features expanding to 27 outer rings and no holes — not by running this reader and
/// writing down what it said.
/// </summary>
public class TreeTests
{
    private static byte[] Fixture() => File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "assets", "openfreemap-whitehorse-14-2045-4691.pbf"));

    /// <summary>
    /// A second real tile: a glacier high on Mount Rainier. Ice, scree, bare rock and a national
    /// park's boundary, and not one thing growing on it. Planting the park layer would cover all
    /// of it in trees — this is the tile that says so.
    /// </summary>
    private static byte[] Glacier() => File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "assets", "openfreemap-rainier-14-2652-5774.pbf"));

    /// <summary>A z14 tile at this latitude is about 2.4 km across 4096 units.</summary>
    private const double MetresPerUnit = 0.6;

    /// <summary>
    /// A generous cap by default. The cap thins a tile evenly rather than cropping it, so a test
    /// about spacing or species that let the cap bind would be measuring the cap instead.
    /// </summary>
    private static TreeOptions Options(double density = 1.0, bool bushes = true, int cap = 200_000) =>
        new() { Density = density, Bushes = bushes, MaxPerTile = cap };

    private static List<TreePlant> PlantInto(
        IReadOnlyList<TileGreen> areas, double latitude = 45, double density = 1.0,
        bool bushes = true, int extent = 4096, int cap = 200_000)
    {
        var plants = new List<TreePlant>();
        TreeScatter.Plant(areas, extent, MetresPerUnit, latitude, Options(density, bushes, cap),
            seed: 0x1234_5678u, plants);
        return plants;
    }

    private static Vector2[] Box(float minX, float minY, float maxX, float maxY) =>
        [new(minX, minY), new(maxX, minY), new(maxX, maxY), new(minX, maxY)];

    private static Vector2[] BoxReversed(float minX, float minY, float maxX, float maxY) =>
        [new(minX, minY), new(minX, maxY), new(maxX, maxY), new(maxX, minY)];

    // ---- the reader ---------------------------------------------------------------

    [Fact]
    public void A_real_tile_yields_the_greenery_an_independent_decoder_found()
    {
        var green = VectorTileReader.ReadGreenery(Fixture(), out var extent);

        Assert.Equal(4096, extent);
        // 27 outer rings in the tile's landcover and park layers; the two in the park layer are
        // a nature reserve, which is not read at all — protection is not ground cover.
        Assert.Equal(25, green.Count);
        Assert.All(green, g => Assert.True(g.Outer.Length >= 3, $"ring of {g.Outer.Length}"));
        // The tile has no multi-ring polygons, which is why holes need a built tile to test.
        Assert.Equal(0, green.Sum(g => g.Holes.Length));

        var byClass = green.GroupBy(g => (g.Class, g.Subclass))
                           .ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(12, byClass[("wood", "wood")]);
        Assert.Equal(7, byClass[("grass", "grass")]);
        Assert.Equal(5, byClass[("grass", "park")]);
        Assert.False(byClass.ContainsKey(("nature_reserve", "")));
        Assert.Equal(1, byClass[("grass", "flowerbed")]);
    }

    [Fact]
    public void The_greenery_layers_are_not_folded_into_land_use()
    {
        // Land use feeds the building classifier. Woodland and lawns appearing in it would change
        // what colour buildings come out, which is why these are read separately.
        var (_, areas) = VectorTileReader.ReadLandUse(Fixture(), out _);
        Assert.DoesNotContain(areas, a => a.Class is "wood" or "grass");
    }

    [Fact]
    public void Nothing_grows_on_a_glacier_inside_a_national_park()
    {
        // An independent decoder finds 15 polygon features in this tile: 10 of scree, 5 of
        // glacier with 6 holes between them, one of bare rock, and one national park boundary
        // covering the lot. Planting that boundary would put trees on all of it.
        var green = VectorTileReader.ReadGreenery(Glacier(), out var extent);
        Assert.NotEmpty(green);
        Assert.DoesNotContain(green, g => g.Class is "wood");

        var plants = new List<TreePlant>();
        TreeScatter.Plant(green, extent, MetresPerUnit, 46.83, Options(), 11u, plants);
        Assert.Empty(plants);
    }

    // ---- what grows where ----------------------------------------------------------

    [Theory]
    [InlineData("wood", "wood", TreeCover.Woodland)]
    [InlineData("wood", "forest", TreeCover.Woodland)]
    [InlineData("grass", "park", TreeCover.Parkland)]
    [InlineData("grass", "garden", TreeCover.Parkland)]
    [InlineData("grass", "scrub", TreeCover.Scrub)]
    [InlineData("grass", "shrubbery", TreeCover.Scrub)]
    // Protection is not ground cover: a national park's boundary covers glaciers and scree.
    [InlineData("nature_reserve", "", TreeCover.None)]
    [InlineData("protected_area", "", TreeCover.None)]
    [InlineData("national_park", "", TreeCover.None)]
    // The ones that must stay bare, and the reasons they are easy to get wrong: a lawn and a
    // park are both class "grass", a marine reserve is in the same layer as a nature reserve,
    // and sand and rock are in the same layer as woodland.
    [InlineData("grass", "grass", TreeCover.None)]
    [InlineData("grass", "flowerbed", TreeCover.None)]
    [InlineData("grass", "pitch", TreeCover.None)]
    [InlineData("marine", "", TreeCover.None)]
    [InlineData("wetland", "wetland", TreeCover.None)]
    [InlineData("sand", "beach", TreeCover.None)]
    [InlineData("rock", "bare_rock", TreeCover.None)]
    [InlineData("ice", "glacier", TreeCover.None)]
    [InlineData("water", "lake", TreeCover.None)]
    public void Land_grows_what_its_class_says(string cls, string subclass, TreeCover expected)
        => Assert.Equal(expected, TreeRules.For(cls, subclass).Cover);

    [Fact]
    public void A_wood_is_planted_more_densely_than_a_park()
    {
        var wood = TreeRules.For("wood", "wood").SpacingMetres;
        var park = TreeRules.For("grass", "park").SpacingMetres;
        Assert.True(wood < park, $"wood {wood} m, park {park} m");
    }

    // ---- the scatter ---------------------------------------------------------------

    [Fact]
    public void Nothing_is_planted_in_a_hole()
    {
        // A wood with a lake in it: one feature, an outline and an inner ring. Planting the inner
        // ring would put a forest on the water, which is the single most visible thing a scatter
        // over tile polygons can get wrong.
        var area = new TileGreen(
            Box(500, 500, 1500, 1500),
            [BoxReversed(800, 800, 1200, 1200)],
            "wood", "wood");

        var plants = PlantInto([area]);

        Assert.NotEmpty(plants);
        var inHole = plants.Count(p => p.X > 800 && p.X < 1200 && p.Y > 800 && p.Y < 1200);
        Assert.Equal(0, inHole);
        // And the ring around it is planted, so the test is not passing because nothing grew.
        Assert.True(plants.Count > 100, $"{plants.Count} trees around the hole");
    }

    [Fact]
    public void A_hole_wound_the_same_way_as_its_outline_is_still_a_hole_to_the_reader()
    {
        // Winding is compared within a feature rather than against an absolute direction, so a
        // generator that winds the other way round is read the same.
        var same = new TileGreen(Box(500, 500, 1500, 1500),
            [Box(800, 800, 1200, 1200)], "wood", "wood");
        // Even-odd filling does not care which way a ring is wound, so this must behave as a hole.
        var plants = PlantInto([same]);
        Assert.Equal(0, plants.Count(p => p.X > 820 && p.X < 1180 && p.Y > 820 && p.Y < 1180));
    }

    [Fact]
    public void Planting_is_identical_twice_over()
    {
        // Everything about a tree comes from a hash of the tile and the cell, so a tile dropped
        // and refetched comes back the same wood — which is what makes a rendered flight
        // reproducible frame for frame.
        var green = VectorTileReader.ReadGreenery(Fixture(), out var extent);
        var first = new List<TreePlant>();
        var second = new List<TreePlant>();
        TreeScatter.Plant(green, extent, MetresPerUnit, 60.7, Options(), 99u, first);
        TreeScatter.Plant(green, extent, MetresPerUnit, 60.7, Options(), 99u, second);

        Assert.NotEmpty(first);
        Assert.Equal(first, second);
    }

    [Fact]
    public void A_different_tile_plants_a_different_wood()
    {
        var area = new TileGreen(Box(100, 100, 2000, 2000), [], "wood", "wood");
        var a = new List<TreePlant>();
        var b = new List<TreePlant>();
        TreeScatter.Plant([area], 4096, MetresPerUnit, 45, Options(), 1u, a);
        TreeScatter.Plant([area], 4096, MetresPerUnit, 45, Options(), 2u, b);

        Assert.NotEmpty(a);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Nothing_is_planted_outside_the_tile()
    {
        // Tiles carry a buffer of their neighbours' ground, so a wood crossing an edge appears in
        // both. Clamping to the tile is what stops one tree being planted twice.
        var area = new TileGreen(Box(-900, -900, 5000, 5000), [], "wood", "wood");
        var plants = PlantInto([area], extent: 4096);

        Assert.NotEmpty(plants);
        Assert.All(plants, p =>
        {
            Assert.InRange(p.X, 0f, 4095.999f);
            Assert.InRange(p.Y, 0f, 4095.999f);
        });
    }

    [Fact]
    public void Density_puts_more_trees_in_the_same_wood()
    {
        var area = new TileGreen(Box(200, 200, 1800, 1800), [], "wood", "wood");
        var sparse = PlantInto([area], density: 0.5).Count;
        var normal = PlantInto([area], density: 1.0).Count;
        var dense = PlantInto([area], density: 2.0).Count;

        Assert.True(sparse < normal, $"{sparse} then {normal}");
        Assert.True(normal < dense, $"{normal} then {dense}");
    }

    [Fact]
    public void A_tile_cannot_plant_more_than_its_cap()
    {
        var area = new TileGreen(Box(0, 0, 4096, 4096), [], "wood", "wood");
        var plants = new List<TreePlant>();
        TreeScatter.Plant([area], 4096, MetresPerUnit, 45,
            new TreeOptions { MaxPerTile = 250 }, 7u, plants);

        // At most the cap, and close to it: the thinning rate is a probability per cell, so it
        // lands a little under rather than exactly on the cap.
        Assert.InRange(plants.Count, 200, 250);
    }

    [Fact]
    public void The_cap_thins_a_wood_instead_of_cropping_it()
    {
        // Planting rows until the cap is reached fills the north of a wood and leaves the south
        // bare. The first version of this did exactly that: a tile-wide forest capped at 4,000
        // was planted across its top thirty rows and nothing below them.
        var area = new TileGreen(Box(0, 0, 4000, 4000), [], "wood", "wood");
        var plants = new List<TreePlant>();
        TreeScatter.Plant([area], 4096, MetresPerUnit, 48,
            new TreeOptions { MaxPerTile = 1500 }, 3u, plants);

        Assert.InRange(plants.Count, 1000, 1500);
        // Spread over the whole wood, not over a strip of it: every quarter of it is planted.
        for (var qx = 0; qx < 2; qx++)
            for (var qy = 0; qy < 2; qy++)
            {
                var inQuarter = plants.Count(p =>
                    p.X >= qx * 2000 && p.X < (qx + 1) * 2000 &&
                    p.Y >= qy * 2000 && p.Y < (qy + 1) * 2000);
                Assert.True(inQuarter > plants.Count / 8,
                    $"quarter ({qx},{qy}) holds {inQuarter} of {plants.Count}");
            }
    }

    [Fact]
    public void Scrub_gets_bushes_and_woodland_does_not()
    {
        var scrub = new TileGreen(Box(300, 300, 1200, 1200), [], "grass", "scrub");
        var wood = new TileGreen(Box(300, 300, 1200, 1200), [], "wood", "wood");

        Assert.All(PlantInto([scrub]), p => Assert.Equal(TreeSpecies.Bush, p.Species));
        Assert.DoesNotContain(PlantInto([wood]), p => p.Species == TreeSpecies.Bush);
        Assert.Empty(PlantInto([scrub], bushes: false));
    }

    [Fact]
    public void A_bush_is_shorter_than_a_tree()
    {
        var scrub = new TileGreen(Box(300, 300, 1200, 1200), [], "grass", "scrub");
        var wood = new TileGreen(Box(300, 300, 1200, 1200), [], "wood", "wood");

        Assert.All(PlantInto([scrub]), p => Assert.InRange(p.HeightMetres, 0.5f, 3f));
        Assert.All(PlantInto([wood]), p => Assert.InRange(p.HeightMetres, 5f, 30f));
    }

    [Fact]
    public void Palms_grow_in_the_tropics_and_nowhere_else()
    {
        // A palm on a Toronto boulevard is the most obvious thing a latitude-blind scatter does.
        var park = new TileGreen(Box(200, 200, 3800, 3800), [], "grass", "park");

        Assert.Contains(PlantInto([park], latitude: 25), p => p.Species == TreeSpecies.Palm);
        Assert.DoesNotContain(PlantInto([park], latitude: 43.7), p => p.Species == TreeSpecies.Palm);
        Assert.DoesNotContain(PlantInto([park], latitude: -51), p => p.Species == TreeSpecies.Palm);
        // Southern latitudes are the same as northern ones; the sign must not decide anything.
        Assert.Contains(PlantInto([park], latitude: -22), p => p.Species == TreeSpecies.Palm);
    }

    [Fact]
    public void Conifers_take_over_going_north()
    {
        var wood = new TileGreen(Box(200, 200, 2400, 2400), [], "wood", "wood");
        double Share(double latitude)
        {
            var plants = PlantInto([wood], latitude);
            return plants.Count(p => p.Species == TreeSpecies.Conifer) / (double)plants.Count;
        }

        Assert.True(Share(20) < 0.02, $"{Share(20):P0} conifer at 20 degrees");
        Assert.InRange(Share(45), 0.3, 0.7);
        Assert.True(Share(63) > 0.7, $"{Share(63):P0} conifer at 63 degrees");
    }

    [Fact]
    public void Every_tree_faces_its_own_way()
    {
        // A wood of identically oriented crowns reads as a pattern rather than as trees.
        var plants = PlantInto([new TileGreen(Box(200, 200, 2000, 2000), [], "wood", "wood")]);
        Assert.True(plants.Select(p => p.Yaw).Distinct().Count() > plants.Count / 2);
        Assert.All(plants, p => Assert.InRange(p.Yaw, 0f, MathF.PI * 2f));
    }

    [Fact]
    public void A_wood_is_not_one_shade_of_green()
    {
        var plants = PlantInto([new TileGreen(Box(200, 200, 2000, 2000), [], "wood", "wood")]);
        var greens = plants.Select(p => p.G).Distinct().Count();
        Assert.True(greens > 20, $"{greens} shades across {plants.Count} trees");
        Assert.All(plants, p =>
        {
            Assert.InRange(p.R, 0f, 1f);
            Assert.InRange(p.G, 0f, 1f);
            Assert.InRange(p.B, 0f, 1f);
            // Green, not grey or brown: the middle channel leads.
            Assert.True(p.G > p.R && p.G > p.B, $"({p.R:F2},{p.G:F2},{p.B:F2})");
        });
    }

    // ---- packing for the card --------------------------------------------------------

    [Fact]
    public void A_tree_is_packed_where_it_stands()
    {
        // One tree at a known tile coordinate, in a tile one map unit to the tile unit, so the
        // arithmetic is readable: tile rows run north to south, so y flips on the way out.
        var plant = new TreePlant(X: 100, Y: 300, HeightMetres: 20, Yaw: 1f,
            Species: TreeSpecies.Broadleaf, R: 0.2f, G: 0.4f, B: 0.2f, Order: 0);
        var packed = TreeScatter.Pack([plant],
            originX: 1000, originY: 2000, northEdgeY: 6000,
            scaleX: 1, scaleY: 1, unitsPerMetre: 1.4, sampleGround: (_, _) => 55f);

        var canopy = packed.Slots[TreeScatter.CanopySlot(TreeSpecies.Broadleaf)];
        Assert.Single(canopy);
        Assert.Equal(100f, canopy[0].EastMetres, 3);
        // 6000 - 300 is the world y; 2000 is the tile's south edge.
        Assert.Equal(3700f, canopy[0].NorthMetres, 3);
        Assert.Equal(55f, canopy[0].UpMetres, 3);          // metres: the shader exaggerates it
        Assert.Equal(28f, canopy[0].Scale, 3);             // 20 m at 1.4 units to the metre
        Assert.False(packed.GroundMissing);

        // The trunk stands in the same place, in bark rather than leaf.
        var trunk = packed.Slots[TreeScatter.TrunkSlot(TreeSpecies.Broadleaf)];
        Assert.Single(trunk);
        Assert.Equal(canopy[0].EastMetres, trunk[0].EastMetres, 3);
        Assert.Equal(canopy[0].NorthMetres, trunk[0].NorthMetres, 3);
        Assert.Equal(canopy[0].Scale, trunk[0].Scale, 3);
        Assert.Equal(Models.BarkColour.R, trunk[0].Red, 3);
    }

    [Fact]
    public void A_tree_whose_ground_has_not_arrived_is_noted()
    {
        var plant = new TreePlant(10, 10, 12, 0, TreeSpecies.Conifer, 0.2f, 0.3f, 0.2f, 0);
        Assert.True(TreeScatter.Pack([plant], 0, 0, 4096, 1, 1, 1, (_, _) => null).GroundMissing);
        Assert.False(TreeScatter.Pack([plant], 0, 0, 4096, 1, 1, 1, (_, _) => 0f).GroundMissing);
    }

    [Fact]
    public void A_bush_is_packed_without_a_trunk()
    {
        var bush = new TreePlant(10, 10, 1.4f, 0, TreeSpecies.Bush, 0.3f, 0.4f, 0.2f, 0);
        var packed = TreeScatter.Pack([bush], 0, 0, 4096, 1, 1, 1, (_, _) => 0f);

        Assert.Single(packed.Slots[TreeScatter.CanopySlot(TreeSpecies.Bush)]);
        Assert.Empty(packed.Slots[5]);
        Assert.Empty(packed.Slots[6]);
    }

    [Fact]
    public void Thinning_draws_a_canopy_exactly_when_it_draws_its_trunk()
    {
        // Drawing fewer instances is how the budget is kept. Each slot is measured against the
        // same thresholds on a tree's hashed order, so a trunk can never be drawn on its own.
        var plants = PlantInto([new TileGreen(Box(100, 100, 3000, 3000), [], "wood", "wood")],
            latitude: 48);
        plants.Sort(static (a, b) => a.Order.CompareTo(b.Order));
        var packed = TreeScatter.Pack(plants, 0, 0, 4096, 1, 1, 1, (_, _) => 0f);

        for (var level = 0; level < TreeScatter.Levels; level++)
        {
            var threshold = TreeScatter.OrderThreshold(level);
            var wanted = plants.Where(p => p.Order <= threshold).ToList();

            var canopies = 0;
            for (var species = 0; species < 5; species++)
                canopies += packed.Prefix[species * TreeScatter.Levels + level];
            var trunks = packed.Prefix[5 * TreeScatter.Levels + level]
                       + packed.Prefix[6 * TreeScatter.Levels + level];

            Assert.Equal(wanted.Count, canopies);
            Assert.Equal(wanted.Count(p => p.Species != TreeSpecies.Bush), trunks);
        }

        // The coarsest level is everything, and each level is a superset of the one below it.
        Assert.Equal(plants.Count(p => p.Species != TreeSpecies.Bush),
            packed.Prefix[5 * TreeScatter.Levels + TreeScatter.Levels - 1]);
        for (var slot = 0; slot < TreeModelSet.BuiltIn.Slots; slot++)
            for (var level = 1; level < TreeScatter.Levels; level++)
                Assert.True(
                    packed.Prefix[slot * TreeScatter.Levels + level]
                    >= packed.Prefix[slot * TreeScatter.Levels + level - 1],
                    $"slot {slot} level {level} is smaller than the one below it");
    }

    [Fact]
    public void A_slot_is_packed_in_hashed_order_so_a_prefix_is_an_even_sample()
    {
        var plants = PlantInto([new TileGreen(Box(100, 100, 3000, 3000), [], "wood", "wood")]);
        plants.Sort(static (a, b) => a.Order.CompareTo(b.Order));

        // A quarter of the trees, taken as a prefix, must be spread over the whole wood rather
        // than clustered in whichever part of it was planted first.
        var quarter = plants.Take(plants.Count / 4).ToList();
        Assert.True(quarter.Min(p => p.X) < 500, $"nearest to the west edge {quarter.Min(p => p.X)}");
        Assert.True(quarter.Max(p => p.X) > 2600, $"nearest to the east edge {quarter.Max(p => p.X)}");
        Assert.True(quarter.Min(p => p.Y) < 500, $"nearest to the north edge {quarter.Min(p => p.Y)}");
        Assert.True(quarter.Max(p => p.Y) > 2600, $"nearest to the south edge {quarter.Max(p => p.Y)}");
    }

    // ---- the models -------------------------------------------------------------------

    [Fact]
    public void Every_tree_model_is_one_unit_tall_and_narrower_than_it_is_high()
    {
        // The whole tree is modelled between z 0 and 1 and the instance's scale is its height, so
        // one canopy mesh serves a five-metre birch and a forty-metre fir. A mesh that broke that
        // would grow or shrink every tree of its species by a constant factor.
        var models = new (string Name, MeshBuilder Mesh, float Top)[]
        {
            ("conifer", Models.ConiferCanopy(), 1f),
            ("broadleaf", Models.BroadleafCanopy(), 1f),
            ("columnar", Models.ColumnarCanopy(), 1f),
            ("palm", Models.PalmCanopy(), 1f),
            ("bush", Models.BushCanopy(), 1f),
            ("trunk", Models.TreeTrunk(), 0.30f),
            ("palm trunk", Models.PalmTrunk(), 0.68f),
        };

        foreach (var (name, mesh, top) in models)
        {
            var v = mesh.Vertices;
            Assert.True(mesh.TriangleCount > 0, name);
            float minZ = float.MaxValue, maxZ = float.MinValue, maxR = 0;
            for (var i = 0; i < v.Length; i += MeshBuilder.Stride)
            {
                var (x, y, z) = (v[i], v[i + 1], v[i + 2]);
                minZ = MathF.Min(minZ, z); maxZ = MathF.Max(maxZ, z);
                maxR = MathF.Max(maxR, MathF.Sqrt(x * x + y * y));
                // Nothing wears a facade: style zero is what keeps windows off a canopy.
                Assert.Equal(0f, v[i + 7]);
            }
            Assert.True(minZ >= -0.001f, $"{name} dips below the ground at {minZ}");
            Assert.Equal(top, maxZ, 2);
            Assert.True(maxR < 0.5f, $"{name} is {maxR * 2:F2} wide against 1 tall");
        }
    }

    [Fact]
    public void A_trunk_ends_under_every_canopy_that_stands_on_it()
    {
        // The trunk is one mesh for every species but the palm, so each of those canopies has to
        // start at or below where it ends, or a bare pole pokes out of the leaves.
        static float Lowest(MeshBuilder mesh)
        {
            var v = mesh.Vertices;
            var min = float.MaxValue;
            for (var i = 0; i < v.Length; i += MeshBuilder.Stride) min = MathF.Min(min, v[i + 2]);
            return min;
        }
        static float Highest(MeshBuilder mesh)
        {
            var v = mesh.Vertices;
            var max = float.MinValue;
            for (var i = 0; i < v.Length; i += MeshBuilder.Stride) max = MathF.Max(max, v[i + 2]);
            return max;
        }

        var trunkTop = Highest(Models.TreeTrunk());
        Assert.True(Lowest(Models.ConiferCanopy()) <= trunkTop);
        Assert.True(Lowest(Models.BroadleafCanopy()) <= trunkTop);
        Assert.True(Lowest(Models.ColumnarCanopy()) <= trunkTop);
        // The palm has its own, because its crown starts most of the way up.
        Assert.True(Lowest(Models.PalmCanopy()) <= Highest(Models.PalmTrunk()));
    }
}
