using System.Numerics;
using BruTile;
using TileRidge.Scene;
using TileRidge.Tiles;
using Xunit;

namespace TileRidge.Tests;

/// <summary>
/// Reading water out of a vector tile, and turning it into a surface.
///
/// The fixtures are real tiles. Miami Beach is the one that proves the sea arrives as an ordinary
/// polygon rather than as something a coastline has to be inferred from, and Whitehorse carries a
/// river, which is water that is not at sea level.
/// </summary>
public class WaterTests
{
    private static byte[] Miami() => File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "assets", "openfreemap-miami-14-4545-6976.pbf"));

    private static byte[] Whitehorse() => File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "assets", "openfreemap-whitehorse-14-2045-4691.pbf"));

    /// <summary>
    /// Burnaby Lake, east of Vancouver: a lake lying inside a wood that is published as a
    /// separate feature rather than as a hole in it.
    ///
    /// Chosen by measurement, not by guess. The scatter plants 126 of its 3,932 trees on water
    /// with nothing to stop them, which is the largest exposure of eleven real tiles tried -
    /// Miami manages two, Amsterdam twelve, Stanley Park twenty-one. A tile where the fault is
    /// one tree in four thousand would make a test that passes whatever the code does.
    /// </summary>
    private static byte[] Burnaby() => File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "assets", "openfreemap-burnaby-14-2597-5609.pbf"));

    private static double Area(Vector2[] ring)
    {
        double a = 0;
        for (var i = 0; i < ring.Length; i++)
        {
            var p = ring[i];
            var q = ring[(i + 1) % ring.Length];
            a += (double)p.X * q.Y - (double)q.X * p.Y;
        }
        return Math.Abs(a) / 2;
    }

    [Fact]
    public void The_sea_arrives_as_a_polygon_covering_most_of_a_coastal_tile()
    {
        var water = VectorTileReader.ReadWater(Miami(), out var extent);

        Assert.Equal(4096, extent);
        // What makes the sea tractable at all: it is one feature, classed, and as big as it
        // looks. Were it absent, water would need a coastline worked out from the land instead.
        var ocean = water.Where(w => w.Kind == WaterKind.Ocean).ToList();
        Assert.NotEmpty(ocean);

        var share = ocean.Sum(o => Area(o.Outer)) / ((double)extent * extent);
        Assert.True(share > 0.6 && share < 0.8,
            $"the Atlantic covers {share:P1} of this tile, which should be about two thirds");
    }

    [Fact]
    public void A_city_tile_is_mostly_swimming_pools_by_count_and_nothing_by_area()
    {
        var water = VectorTileReader.ReadWater(Miami(), out var extent);

        // Why pools are off by default. They outnumber everything else several times over, and
        // between them they are a rounding error: at any resolution where a pool is more than a
        // pixel the camera is on the roof next door.
        var pools = water.Count(w => w.Kind == WaterKind.SwimmingPool);
        Assert.True(pools > water.Count / 2, $"{pools} pools of {water.Count} bodies");

        var share = water.Where(w => w.Kind == WaterKind.SwimmingPool)
                         .Sum(w => Area(w.Outer)) / ((double)extent * extent);
        Assert.True(share < 0.01, $"pools cover {share:P2} of the tile");
    }

    [Fact]
    public void An_island_in_a_body_of_water_comes_back_as_a_hole_in_it()
    {
        // Measured against the same tiles read independently: Stanley Park's ocean has two holes
        // and one of its lakes three. Until December 2026 ReadRings dropped every negative ring
        // before anything saw it, so TileGreen.Holes and this were empty on every tile ever read
        // while the code that consumes them - the tree scatter tests holes three times over - sat
        // there working perfectly on nothing.
        //
        // No fixture here has a hole, so this asserts the shape of the contract instead: holes
        // are separate from the outline and are not returned as outlines of their own.
        var water = VectorTileReader.ReadWater(Miami(), out _);
        Assert.All(water, w =>
        {
            Assert.True(w.Outer.Length >= 3, $"outline of {w.Outer.Length} points");
            Assert.All(w.Holes, h => Assert.True(h.Length >= 3, $"hole of {h.Length} points"));
        });
    }

    [Fact]
    public void A_hole_is_not_flooded()
    {
        // An island in the middle of a square lake. The question is whether the island is
        // *covered*, which means asking whether any triangle contains a point inside it.
        //
        // The first version of this test asked whether any triangle's centroid fell inside the
        // island instead, and passed with the holes thrown away: ear-clipping a bare square gives
        // two triangles whose centroids are both off-centre, so neither lands in a hole in the
        // middle however much of it they cover between them. It is the trap this repository keeps
        // walking into - a check that cannot fail is worth less than no check - and it was caught
        // by breaking the mesh on purpose and watching this go green.
        var outer = new[]
        {
            new Vector2(0, 0), new Vector2(4000, 0), new Vector2(4000, 4000), new Vector2(0, 4000),
        };
        var hole = new[]
        {
            new Vector2(1500, 1500), new Vector2(1500, 2500),
            new Vector2(2500, 2500), new Vector2(2500, 1500),
        };

        var bands = WaterMesh.Build(
            [new TileWater(outer, [hole], WaterKind.Lake)],
            new Extent(0, 0, 4096, 4096), 4096, new WaterOptions { Enabled = true },
            (_, _) => 0f, out _);

        Assert.NotNull(bands);
        var mesh = bands![0];

        // The island's middle, in map units. Tile rows run north to south and the sheet is built
        // the other way up, so y becomes 4096 - 2000.
        var island = new Vector2(2000f, 4096f - 2000f);
        // And a point in the water, so this cannot pass on an empty mesh.
        var open = new Vector2(500f, 4096f - 500f);

        Assert.True(Covers(mesh, open), "the test point in open water is not covered at all");
        Assert.False(Covers(mesh, island), "the island is under water");
    }

    /// <summary>Whether any triangle of a sheet contains a point, by barycentric sign.</summary>
    private static bool Covers(RoadBand mesh, Vector2 p)
    {
        static float Side(Vector2 a, Vector2 b, Vector2 p)
            => (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);

        for (var i = 0; i + 2 < mesh.Indices.Length; i += 3)
        {
            var v = new Vector2[3];
            for (var k = 0; k < 3; k++)
            {
                var at = (int)mesh.Indices[i + k] * MeshBuilder.Stride;
                v[k] = new Vector2(mesh.Vertices[at], mesh.Vertices[at + 1]);
            }
            var d0 = Side(v[0], v[1], p);
            var d1 = Side(v[1], v[2], p);
            var d2 = Side(v[2], v[0], p);
            var anyNeg = d0 < 0 || d1 < 0 || d2 < 0;
            var anyPos = d0 > 0 || d1 > 0 || d2 > 0;
            if (!(anyNeg && anyPos)) return true;
        }
        return false;
    }

    [Fact]
    public void The_sea_is_at_sea_level_whatever_the_elevation_says()
    {
        // The one body that needs no sample. The terrain is clamped at sea level too, so the two
        // agree along every coast without either knowing about the other - and an ocean ring is
        // enormous, so sampling it would be the most expensive answer as well as the wrong one.
        var ocean = new TileWater(
            [new Vector2(0, 0), new Vector2(4000, 0), new Vector2(4000, 4000), new Vector2(0, 4000)],
            [], WaterKind.Ocean);

        var bands = WaterMesh.Build(
            [ocean], new Extent(0, 0, 4096, 4096), 4096, new WaterOptions { Enabled = true },
            // A sampler that would put the sea on a mountain if anybody asked it.
            (_, _) => 2000f, out var missing);

        Assert.NotNull(bands);
        Assert.False(missing);
        for (var v = 0; v < bands![0].Vertices.Length; v += MeshBuilder.Stride)
            Assert.Equal(0f, bands[0].Vertices[v + 6], 3);
    }

    [Fact]
    public void A_lake_is_level_at_its_own_height_in_metres_not_in_map_units()
    {
        // At the latitude of Oshawa, where one ground metre is 1.388 map units. The ground channel
        // is read by the scene shader and multiplied by the Mercator stretch there, so a value
        // converted here as well draws the lake at its height times the stretch squared: nothing
        // at the equator, 41 m over Ontario. Every other water test sits on a tile at the equator
        // and cannot see this, which is exactly how the same fault reached a release in the roads.
        const double oshawaY = 5_443_000;
        var extent = new Extent(0, oshawaY, 4096, oshawaY + 4096);
        var stretch = Terrain.MercatorElevation.UnitsPerMetre(extent.CenterY);
        Assert.True(stretch > 1.38, $"this fixture is meant to be far north; stretch is {stretch:F3}");

        var lake = new TileWater(
            [new Vector2(0, 0), new Vector2(4000, 0), new Vector2(4000, 4000), new Vector2(0, 4000)],
            [], WaterKind.Lake);

        var bands = WaterMesh.Build(
            [lake], extent, 4096, new WaterOptions { Enabled = true }, (_, _) => 100f, out _);

        Assert.NotNull(bands);
        for (var v = 0; v < bands![0].Vertices.Length; v += MeshBuilder.Stride)
            Assert.Equal(100f, bands[0].Vertices[v + 6], 2);
    }

    [Fact]
    public void A_sheet_faces_the_sky()
    {
        // Counter-clockwise seen from above is the winding whose normal points up. The other way
        // round is not merely culled - it is lit from underneath, so a lake comes out black.
        var lake = new TileWater(
            [new Vector2(0, 0), new Vector2(4000, 0), new Vector2(4000, 4000), new Vector2(0, 4000)],
            [], WaterKind.Lake);

        var bands = WaterMesh.Build(
            [lake], new Extent(0, 0, 4096, 4096), 4096, new WaterOptions { Enabled = true },
            (_, _) => 0f, out _);

        Assert.NotNull(bands);
        for (var v = 0; v < bands![0].Vertices.Length; v += MeshBuilder.Stride)
            Assert.True(bands[0].Vertices[v + 5] > 0.99f,
                $"normal z is {bands[0].Vertices[v + 5]}, so this face is looking at the lake bed");
    }

    [Fact]
    public void Every_vertex_of_a_sheet_says_it_is_water()
    {
        // The only channel through which the fragment shader learns that a surface is reflective:
        // a per-draw flag has nowhere to go, because the Vulkan push block is full.
        var lake = new TileWater(
            [new Vector2(0, 0), new Vector2(4000, 0), new Vector2(4000, 4000), new Vector2(0, 4000)],
            [], WaterKind.Lake);

        var bands = WaterMesh.Build(
            [lake], new Extent(0, 0, 4096, 4096), 4096, new WaterOptions { Enabled = true },
            (_, _) => 0f, out _);

        Assert.NotNull(bands);
        var expected = (float)FacadeVariant.Water * MeshBuilder.VariantScale;
        for (var v = 0; v < bands![0].Vertices.Length; v += MeshBuilder.Stride)
        {
            var style = bands[0].Vertices[v + 7];
            Assert.Equal(expected, style);
            // And the palette index has to stay zero, or the sheet takes a building colour
            // instead of the water colour the instance carries.
            Assert.Equal(0, (int)style % MeshBuilder.StyleCount);
        }
    }

    [Fact]
    public void Swimming_pools_are_left_out_unless_they_are_asked_for()
    {
        var water = VectorTileReader.ReadWater(Miami(), out var extent);
        var e = new Extent(0, 0, extent, extent);

        var without = WaterMesh.Build(water, e, extent,
            new WaterOptions { Enabled = true }, (_, _) => 0f, out _);
        var with = WaterMesh.Build(water, e, extent,
            new WaterOptions { Enabled = true, SwimmingPools = true }, (_, _) => 0f, out _);

        Assert.NotNull(without);
        Assert.NotNull(with);
        Assert.True(with![0].Indices.Length > without![0].Indices.Length,
            $"{with[0].Indices.Length / 3} triangles with pools against {without[0].Indices.Length / 3} without");
    }

    [Fact]
    public void A_body_whose_elevation_has_not_arrived_asks_to_be_built_again()
    {
        var river = VectorTileReader.ReadWater(Whitehorse(), out var extent);
        Assert.Contains(river, w => w.Kind == WaterKind.River);

        WaterMesh.Build(river, new Extent(0, 0, extent, extent), extent,
            new WaterOptions { Enabled = true }, (_, _) => null, out var missing);

        Assert.True(missing, "a river with no elevation under it has to be built again later");
    }

    [Fact]
    public void A_tree_does_not_stand_in_a_lake()
    {
        // A square wood with a square lake across the middle of it, as separate features - which
        // is how the schema usually publishes that arrangement, and the case the wood's own holes
        // cannot help with because the wood does not know the lake is there.
        var wood = new TileGreen(
            [new Vector2(0, 0), new Vector2(4000, 0), new Vector2(4000, 4000), new Vector2(0, 4000)],
            [], "wood", "wood");
        var lake = new TileWater(
            [new Vector2(1000, 1000), new Vector2(3000, 1000),
             new Vector2(3000, 3000), new Vector2(1000, 3000)],
            [], WaterKind.Lake);

        var dry = new List<TreePlant>();
        var wet = new List<TreePlant>();
        var options = new TreeOptions { Enabled = true };
        TreeScatter.Plant([wood], 4096, 1.0, 49.0, options, 1234u, wet);
        TreeScatter.Plant([wood], 4096, 1.0, 49.0, options, 1234u, dry, [lake], 4096);

        // The wood is planted at all, or the rest of this says nothing.
        Assert.True(wet.Count > 200, $"only {wet.Count} trees in the wood to begin with");

        static bool InLake(TreePlant t) => t.X > 1000 && t.X < 3000 && t.Y > 1000 && t.Y < 3000;
        var standingInIt = wet.Count(InLake);
        Assert.True(standingInIt > 50,
            $"only {standingInIt} trees fell in the lake without the exclusion, so this proves little");
        Assert.Equal(0, dry.Count(InLake));
    }

    [Fact]
    public void Over_a_real_coast_the_water_takes_trees_out_and_nothing_else()
    {
        // Burnaby Lake. With nothing to stop them the scatter stands 126 of its trees on the lake;
        // the exclusion has to take all of them off it without thinning the wood around it.
        var bytes = Burnaby();
        var green = VectorTileReader.ReadGreenery(bytes, out var greenExtent);
        var water = VectorTileReader.ReadWater(bytes, out var waterExtent);
        Assert.NotEmpty(green);
        Assert.NotEmpty(water);

        var options = new TreeOptions { Enabled = true };
        var withWater = new List<TreePlant>();
        var without = new List<TreePlant>();
        TreeScatter.Plant(green, greenExtent, 4.8, 49.2, options, 7u, without);
        TreeScatter.Plant(green, greenExtent, 4.8, 49.2, options, 7u, withWater, water, waterExtent);

        Assert.True(without.Count > 100, $"only {without.Count} trees on this tile to begin with");

        // Not by counting. Both arms come out at the tile's cap of 4,000, because a candidate
        // thrown out for standing in the sea is simply replaced by the next one in hashed order -
        // which is the scatter working as designed and is why the first version of this test
        // failed against a perfectly good exclusion. What changes is *where* the trees are.
        var wetBefore = OnWater(without, water, greenExtent, waterExtent);
        var wetAfter = OnWater(withWater, water, greenExtent, waterExtent);

        Assert.True(wetBefore > 80,
            $"only {wetBefore} of {without.Count} trees stood on water to begin with, so this proves little");
        // And nothing else is lost. This tile plants 3,932 trees, below the 4,000 cap, so an
        // excluded candidate is not replaced and the arithmetic is exact: 3,932 less the 126 that
        // stood on the lake is 3,806, which is what the second arm plants. Written as a bound
        // rather than an equality because the point is that the wood around the lake is left
        // alone, not that the figures are these particular figures.
        Assert.True(withWater.Count >= without.Count - wetBefore,
            $"{withWater.Count} trees survived against {without.Count} less the {wetBefore} on the"
            + " water, so more than the wet ones were lost");
        Assert.Equal(0, wetAfter);
    }

    /// <summary>How many of these trees are standing on water rather than on land.</summary>
    private static int OnWater(
        List<TreePlant> trees, List<TileWater> water, int greenExtent, int waterExtent)
    {
        var n = 0;
        foreach (var t in trees)
        {
            var sx = t.X * (float)waterExtent / greenExtent;
            var sy = t.Y * (float)waterExtent / greenExtent;
            foreach (var body in water)
            {
                if (body.Kind == WaterKind.SwimmingPool) continue;
                if (!InRing(body.Outer, sx, sy)) continue;
                if (body.Holes.Any(h => InRing(h, sx, sy))) continue;
                n++;
                break;
            }
        }
        return n;
    }

    /// <summary>Whether a point is inside a ring, by crossing count.</summary>
    private static bool InRing(Vector2[] ring, float x, float y)
    {
        var inside = false;
        var previous = ring[^1];
        foreach (var point in ring)
        {
            if (previous.Y <= y != point.Y <= y)
            {
                var t = (y - previous.Y) / (point.Y - previous.Y);
                if (x < previous.X + t * (point.X - previous.X)) inside = !inside;
            }
            previous = point;
        }
        return inside;
    }

    [Fact]
    public void Chop_changes_how_finely_the_surface_is_rippled()
    {
        // The setting has to reach the mesh, because there is nowhere else for it to go: the
        // Vulkan push block is full, so the ripple scale is baked into the wall channel when the
        // tile is built rather than passed as a uniform. A property that quietly did nothing
        // would be worse than no property.
        var lake = new TileWater(
            [new Vector2(0, 0), new Vector2(4000, 0), new Vector2(4000, 4000), new Vector2(0, 4000)],
            [], WaterKind.Lake);
        var extent = new Extent(0, 0, 4096, 4096);

        static float FurthestWall(RoadBand[] bands)
        {
            var most = 0f;
            for (var v = 0; v < bands[0].Vertices.Length; v += MeshBuilder.Stride)
                most = Math.Max(most, Math.Abs(bands[0].Vertices[v + 8]));
            return most;
        }

        var calm = WaterMesh.Build([lake], extent, 4096,
            new WaterOptions { Enabled = true, Chop = 0.0 }, (_, _) => 0f, out _);
        var choppy = WaterMesh.Build([lake], extent, 4096,
            new WaterOptions { Enabled = true, Chop = 1.0 }, (_, _) => 0f, out _);

        Assert.NotNull(calm);
        Assert.NotNull(choppy);
        // Choppier is a finer ripple over the same sheet, so the coordinate runs further.
        Assert.True(FurthestWall(choppy!) > FurthestWall(calm!) * 1.5,
            $"calm reaches {FurthestWall(calm!):F0} and choppy {FurthestWall(choppy!):F0}");
    }
}
