using TileRidge.ModelFiles;
using TileRidge.Scene;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// The seam between a planted wood and the meshes it is drawn from.
/// </summary>
public class TreeModelSetTests
{
    private static TreePlant Plant(TreeSpecies species, uint order = 1234u) =>
        new(100f, 200f, 10f, 0.5f, species, 0.2f, 0.5f, 0.3f, order);

    [Fact]
    public void The_built_in_set_is_the_seven_meshes_the_engine_always_had()
    {
        var set = TreeModelSet.BuiltIn;
        Assert.Equal(7, set.Slots);
        Assert.Equal(5, set.Variants.Count);
        Assert.Null(set.Attribution);
        Assert.Equal(0f, set.ShadeJitter);

        // The slot a species' canopy sits in has not moved, which is what keeps a wood drawn
        // exactly as it was before the models could be swapped.
        foreach (var species in Enum.GetValues<TreeSpecies>())
        {
            var variant = set.Variant(species, 7u);
            Assert.Equal(species, variant.Species);
            Assert.Contains(TreeScatter.CanopySlot(species), variant.PartSlots);
            var trunk = TreeScatter.TrunkSlot(species);
            if (trunk < 0) Assert.Single(variant.PartSlots);
            else Assert.Contains(trunk, variant.PartSlots);
        }
    }

    [Fact]
    public void A_built_in_canopy_takes_the_colour_the_scatter_gave_the_tree()
    {
        var set = TreeModelSet.BuiltIn;
        var canopy = set.Parts[TreeScatter.CanopySlot(TreeSpecies.Broadleaf)];
        var trunk = set.Parts[TreeScatter.TrunkSlot(TreeSpecies.Broadleaf)];
        Assert.True(canopy.TakesPlantColour);
        Assert.False(trunk.TakesPlantColour);
        Assert.Equal(Models.BarkColour.R, trunk.Colour.R, 5);
    }

    [Fact]
    public void The_built_in_set_shades_nothing_so_a_colour_is_passed_through_untouched()
    {
        // The jitter multiplies every part of a tree. At zero it has to be exactly one, or
        // every built-in wood drawn since before the models existed would shift a shade.
        Assert.Equal(1f, TreeScatter.Shade(0f, 12345u));
        Assert.Equal(1f, TreeScatter.Shade(0f, 0u));

        var plant = Plant(TreeSpecies.Broadleaf);
        var packed = TreeScatter.Pack([plant], 0, 0, 4096, 1, 1, 1, (_, _) => 0f);
        var canopy = packed.Slots[TreeScatter.CanopySlot(TreeSpecies.Broadleaf)][0];
        Assert.Equal(plant.R, canopy.Red);
        Assert.Equal(plant.G, canopy.Green);
        Assert.Equal(plant.B, canopy.Blue);
    }

    [Fact]
    public void A_set_that_shades_moves_a_tree_off_its_model_colour_but_not_far()
    {
        var set = Imported(shadeJitter: 0.2f);
        var colours = new List<float>();
        for (var i = 0u; i < 200u; i++)
        {
            var packed = TreeScatter.Pack([Plant(TreeSpecies.Broadleaf, i)],
                0, 0, 4096, 1, 1, 1, (_, _) => 0f, set);
            foreach (var slot in packed.Slots)
                if (slot.Length > 0) colours.Add(slot[0].Red);
        }
        Assert.True(colours.Distinct().Count() > 20, "every tree came out the same colour");
        // Within the jitter of the one material colour the model actually has.
        foreach (var r in colours) Assert.InRange(r, 0.5f * 0.8f, 0.5f * 1.2f);
    }

    [Fact]
    public void Every_part_of_a_tree_is_filled_together_so_no_canopy_floats_without_its_trunk()
    {
        var set = Imported();
        var plants = new List<TreePlant>();
        for (var i = 0u; i < 300u; i++) plants.Add(Plant(TreeSpecies.Broadleaf, i * 7919u));
        plants.Sort((a, b) => a.Order.CompareTo(b.Order));

        var packed = TreeScatter.Pack(plants, 0, 0, 4096, 1, 1, 1, (_, _) => 0f, set);
        var variant = set.Variant(TreeSpecies.Broadleaf, plants[0].Order);

        // Every part of the chosen variant holds the same number at every level: the prefix is
        // a threshold on the tree's order, not on the part.
        for (var level = 0; level < TreeScatter.Levels; level++)
        {
            var counts = variant.PartSlots
                .Select(slot => packed.Prefix[slot * TreeScatter.Levels + level])
                .Distinct().ToArray();
            Assert.Single(counts);
        }
    }

    [Fact]
    public void A_tile_reports_what_it_costs_at_each_level_rather_than_how_many_trees_it_has()
    {
        var set = Imported();
        var plants = new List<TreePlant>();
        for (var i = 0u; i < 400u; i++) plants.Add(Plant(TreeSpecies.Broadleaf, i * 7919u));
        plants.Sort((a, b) => a.Order.CompareTo(b.Order));

        var packed = TreeScatter.Pack(plants, 0, 0, 4096, 1, 1, 1, (_, _) => 0f, set);
        Assert.Equal(TreeScatter.Levels, packed.TrianglesAtLevel.Length);
        for (var level = 1; level < TreeScatter.Levels; level++)
            Assert.True(packed.TrianglesAtLevel[level] >= packed.TrianglesAtLevel[level - 1]);

        // The coarsest level is the whole tile: one variant of two triangles per tree here.
        Assert.Equal(plants.Count * 2, packed.TrianglesAtLevel[TreeScatter.Levels - 1]);
    }

    [Fact]
    public void Variants_are_spread_evenly_through_the_thinning_rather_than_sorted_by_it()
    {
        // The order a tree is thinned on must not also choose its model, or dropping to a
        // quarter detail would drop whole variants instead of a quarter of each.
        var counts = new int[3];
        for (var i = 0u; i < 3000u; i++)
        {
            var order = (uint)((long)i * uint.MaxValue / 3000L);
            counts[TreeScatter.VariantIndex(order, 3)]++;
        }
        foreach (var c in counts) Assert.InRange(c, 850, 1150);
    }

    [Theory]
    [InlineData("low-poly-pine-tree", TreeSpecies.Conifer)]
    [InlineData("low-poly-oak-tree", TreeSpecies.Broadleaf)]
    [InlineData("low-poly-round-tree", TreeSpecies.Broadleaf)]
    [InlineData("low-poly-birch-tree", TreeSpecies.Columnar)]
    [InlineData("low-poly-palm-tree", TreeSpecies.Palm)]
    [InlineData("low-poly-berry-bush", TreeSpecies.Bush)]
    [InlineData("low-poly-grass-clump", TreeSpecies.Bush)]
    public void A_file_name_says_what_kind_of_tree_it_is(string name, TreeSpecies species)
    {
        Assert.Equal(species, TreeModelSet.SpeciesFromName(name));
    }

    [Theory]
    // A stump and a dead tree both have "tree" in the name and neither belongs in a wood: the
    // first is not a tree at all and the second is bare and grey among the living ones.
    // An autumn tree is a good model that is the wrong colour eleven months of the year.
    [InlineData("low-poly-autumn-tree")]
    [InlineData("low-poly-tree-stump")]
    [InlineData("low-poly-dead-tree")]
    [InlineData("low-poly-fallen-log")]
    [InlineData("low-poly-boulder")]
    [InlineData("low-poly-rock-cluster")]
    [InlineData("low-poly-cliff")]
    [InlineData("low-poly-mushrooms")]
    [InlineData("low-poly-flower-patch")]
    public void Scenery_that_is_not_a_tree_is_turned_away_by_its_name(string name)
    {
        Assert.Null(TreeModelSet.SpeciesFromName(name));
    }

    [Fact]
    public void A_species_the_pack_says_nothing_about_falls_back_to_that_species_own_shape()
    {
        // The escape hatch for a model that does not suit: take the file out of the folder and
        // that species goes back to the shape generated in code. It must be that species' own
        // shape — a pack of broadleaves and no palm must not put oaks in the tropics.
        var set = Imported();   // one broadleaf and nothing else
        foreach (var species in Enum.GetValues<TreeSpecies>())
        {
            var variant = set.Variant(species, 9u);
            Assert.Equal(species, variant.Species);
            if (species == TreeSpecies.Broadleaf)
            {
                Assert.Equal("stand-in", variant.Name);
                continue;
            }
            Assert.Equal($"built-in {species}", variant.Name);
            // The same geometry as the built-in set draws, part for part.
            var builtIn = TreeModelSet.BuiltIn.Variant(species, 9u);
            Assert.Equal(builtIn.PartSlots.Length, variant.PartSlots.Length);
            Assert.Equal(builtIn.TriangleCount, variant.TriangleCount);
            for (var i = 0; i < variant.PartSlots.Length; i++)
                Assert.Same(TreeModelSet.BuiltIn.Parts[builtIn.PartSlots[i]],
                            set.Parts[variant.PartSlots[i]]);
        }
    }

    [Fact]
    public void A_models_own_credit_line_becomes_the_sets_attribution()
    {
        // CC BY wants the author named wherever the work is shown, and asset.copyright is where
        // a glTF file says so. Carrying it is most of what honouring it takes.
        var model = StandIn("spruce", "\"Spruce\" by somebody, CC BY 4.0");
        var set = TreeModelSet.FromModels([(TreeSpecies.Conifer, model)]);
        Assert.Equal("\"Spruce\" by somebody, CC BY 4.0", set.Attribution);
    }

    [Fact]
    public void A_variant_naming_a_part_that_does_not_exist_is_refused()
    {
        var part = new TreeModelPart
        {
            Vertices = new float[MeshBuilder.Stride * 3],
            Indices = [0, 1, 2],
            Colour = new ShapeColour(0.5f, 0.5f, 0.5f),
        };
        var bad = new TreeModelVariant
        {
            Species = TreeSpecies.Broadleaf, PartSlots = [4], TriangleCount = 1, Name = "bad",
        };
        Assert.Throws<ArgumentException>(() => new TreeModelSet([part], [bad]));
    }

    /// <summary>A stand-in model: one material, two triangles, one unit tall.</summary>
    private static ModelMesh StandIn(string name = "stand-in", string? copyright = null)
    {
        var mesh = new MeshBuilder();
        mesh.AddQuad(
            new System.Numerics.Vector3(-0.5f, 0f, 0f), new System.Numerics.Vector3(0.5f, 0f, 0f),
            new System.Numerics.Vector3(0.5f, 0f, 1f), new System.Numerics.Vector3(-0.5f, 0f, 1f));
        return new ModelMesh
        {
            Parts =
            [
                new ModelPart
                {
                    Vertices = mesh.Vertices, Indices = mesh.Indices,
                    Colour = new ShapeColour(0.5f, 0.5f, 0.5f), MaterialName = "leaf",
                },
            ],
            Min = new System.Numerics.Vector3(-0.5f, 0f, 0f),
            Max = new System.Numerics.Vector3(0.5f, 0f, 1f),
            Name = name,
            Copyright = copyright,
        };
    }

    /// <summary>A stand-in pack: one broadleaf and nothing else.</summary>
    private static TreeModelSet Imported(float shadeJitter = 0.16f) =>
        TreeModelSet.FromModels([(TreeSpecies.Broadleaf, StandIn())], shadeJitter, "test pack");
}
