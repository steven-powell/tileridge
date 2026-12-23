using Xunit;
using TileRidge.Scene;
using TileRidge.Tiles;

namespace TileRidge.Core.Tests;

/// <summary>
/// Working out what a building is for, against a real tile rather than a made-up one.
///
/// The tile is Whitehorse, already in this repository for the street tests: 627 buildings, 341
/// points of interest and nine pieces of land. Made-up geometry would prove the point-in-polygon
/// test and nothing about whether the data says anything useful, which is the actual question —
/// there is no building type in these tiles at all.
/// </summary>
public class BuildingClassifierTests
{
    private static byte[] Tile() => File.ReadAllBytes(
        Path.Combine(AppContext.BaseDirectory, "assets", "openfreemap-whitehorse-14-2045-4691.pbf"));

    private static (List<TileBuilding> Buildings, List<TilePoi> Points, List<TileLandUse> Areas) Read()
    {
        var tile = Tile();
        var buildings = VectorTileReader.ReadBuildings(tile, out _);
        var (points, areas) = VectorTileReader.ReadLandUse(tile, out _);
        return (buildings, points, areas);
    }

    [Fact]
    public void The_tile_carries_points_and_land_as_well_as_footprints()
    {
        var (buildings, points, areas) = Read();
        Assert.True(buildings.Count > 100, $"{buildings.Count} buildings");
        Assert.True(points.Count > 100, $"{points.Count} points of interest");
        Assert.True(areas.Count > 0, $"{areas.Count} pieces of land");
        // Both layers come out of the same bytes the footprints did: no second fetch.
        Assert.Contains(points, p => p.Class.Length > 0);
        Assert.Contains(areas, a => a.Class.Length > 0 && a.Ring.Length >= 3);
    }

    [Fact]
    public void Most_of_a_small_town_gets_a_style()
    {
        var (buildings, points, areas) = Read();
        var styles = BuildingClassifier.Classify(buildings, points, areas);
        Assert.Equal(buildings.Count, styles.Length);

        var known = styles.Count(s => s != BuildingStyle.Unknown);
        // Four fifths. The measured figure here is about 97%, and the bar is well under it so
        // that an OpenFreeMap rebuild moving a few polygons does not fail the suite — what is
        // being checked is that the join works at all, not a number to three figures.
        Assert.True(known > buildings.Count * 0.8,
            $"only {known} of {buildings.Count} got a style");

        // And a town is mostly housing, which is the answer that makes the colouring worth
        // having: if everything came back one style the picture would say nothing.
        var residential = styles.Count(s => s == BuildingStyle.Residential);
        Assert.True(residential > known / 2, $"{residential} residential of {known} classed");
        Assert.True(styles.Distinct().Count() >= 3, "a town is not all one thing");
    }

    [Fact]
    public void A_tenant_on_the_footprint_beats_the_land_it_stands_on()
    {
        // A shop in a residential street is a shop. Without this the land polygon, which covers
        // whole neighbourhoods, would overrule every tenant inside it.
        var (buildings, points, areas) = Read();
        var withBoth = BuildingClassifier.Classify(buildings, points, areas);
        var landOnly = BuildingClassifier.Classify(buildings, [], areas);

        var overruled = withBoth.Where((s, i) => s != landOnly[i]).Count();
        Assert.True(overruled > 10, $"only {overruled} buildings took their tenant's style");
    }

    [Fact]
    public void Street_furniture_is_not_a_tenant()
    {
        // Waste baskets, bollards, bicycle parking and bus stops are the commonest classes in
        // these tiles by a wide margin. A bin by a door does not make a building a bin shop, so
        // the classifier works from a whitelist; this proves the whitelist is doing something.
        var (buildings, points, areas) = Read();
        var furniture = points.Count(p =>
            p.Class is "waste_basket" or "bollard" or "bicycle_parking" or "bus" or "gate");
        Assert.True(furniture > 0, "the fixture has no street furniture to ignore");

        var withLandOnly = BuildingClassifier.Classify(buildings, [], areas);
        var withEverything = BuildingClassifier.Classify(buildings, points, areas);
        // Furniture is a good share of the points, so if it counted, far more buildings would
        // move away from their land's answer than the real tenants account for.
        var moved = withEverything.Where((s, i) => s != withLandOnly[i]).Count();
        Assert.True(moved < points.Count, $"{moved} moved against {points.Count} points");
    }

    [Fact]
    public void Nothing_to_go_on_is_a_real_answer_rather_than_a_guess()
    {
        var (buildings, _, _) = Read();
        var styles = BuildingClassifier.Classify(buildings, [], []);
        Assert.All(styles, s => Assert.Equal(BuildingStyle.Unknown, s));
    }

    [Fact]
    public void A_style_rides_in_the_vertices_rather_than_the_instance()
    {
        // The channel this depends on. A building tile is one mesh drawn as one instance, so an
        // instance colour can only say one thing about the thousands of buildings in it; the
        // style has to be in the vertex or two buildings in a tile can never differ.
        var mesh = new MeshBuilder();
        mesh.Style = (float)BuildingStyle.Industrial;
        mesh.AddBox(new System.Numerics.Vector3(0, 0, 0), 10, 10, 10);
        mesh.Style = (float)BuildingStyle.Residential;
        mesh.AddBox(new System.Numerics.Vector3(40, 0, 0), 10, 10, 10);

        var v = mesh.Vertices;
        var styles = new List<float>();
        for (var i = 0; i < v.Length; i += MeshBuilder.Stride) styles.Add(v[i + 7]);
        Assert.Contains((float)BuildingStyle.Industrial, styles);
        Assert.Contains((float)BuildingStyle.Residential, styles);
    }
}
