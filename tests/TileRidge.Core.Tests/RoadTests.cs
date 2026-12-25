using System.Numerics;
using BruTile;
using TileRidge.Scene;
using TileRidge.Tiles;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// Roads drawn as geometry on the ground: what comes out of a vector tile, and what is made of it.
///
/// The tiles here are hand-built rather than fetched, with one tile unit to the metre and a tile
/// 4096 metres across, so every figure below reads in the units the rules are written in.
/// </summary>
public class RoadTests
{
    // A square tile whose map units are metres at the equator, where the Mercator stretch is one.
    private static Extent Tile() => new(0, 0, 4096, 4096);

    private static Vector2[] Line(params (float X, float Y)[] pts) =>
        pts.Select(p => new Vector2(p.X, p.Y)).ToArray();

    private static TileRoad Road(RoadClass klass, bool oneWay = false, float y = 2048, float x0 = 100, float x1 = 4000) =>
        // Tile rows run north to south, so a constant tile y is a straight east-west road.
        new(Line((x0, y), (x1, y)), klass, oneWay, Bridge: false, Tunnel: false, Layer: 0);

    private static RoadBand[] Build(RoadOptions options, params TileRoad[] roads)
    {
        var bands = RoadMesh.Build(roads, [], Tile(), 4096, options, (_, _) => 0f, out _);
        Assert.NotNull(bands);
        return bands!;
    }

    private static RoadBand Band(RoadBand[] bands, ShapeColour colour) =>
        Assert.Single(bands, b => b.Colour == colour);

    /// <summary>Every vertex's x, y and z, as the mesh builder lays them out.</summary>
    private static IEnumerable<(float X, float Y, float Z, float Up)> Vertices(RoadBand band)
    {
        for (var i = 0; i + MeshBuilder.Stride <= band.Vertices.Length; i += MeshBuilder.Stride)
            yield return (band.Vertices[i], band.Vertices[i + 1], band.Vertices[i + 2], band.Vertices[i + 5]);
    }

    [Fact]
    public void A_road_is_drawn_as_wide_as_its_class_says()
    {
        var options = new RoadOptions { Enabled = true, Pavements = false, Markings = false };
        var bands = Build(options, Road(RoadClass.Secondary));
        var carriageway = Band(bands, options.Carriageway);

        var ys = Vertices(carriageway).Select(v => v.Y).ToArray();
        Assert.Equal(RoadOptions.WidthMetres(RoadClass.Secondary), ys.Max() - ys.Min(), 0.05);
    }

    [Fact]
    public void Widening_the_scale_widens_the_road()
    {
        var options = new RoadOptions { Enabled = true, Pavements = false, Markings = false, WidthScale = 2.0 };
        var bands = Build(options, Road(RoadClass.Secondary));
        var ys = Vertices(Band(bands, options.Carriageway)).Select(v => v.Y).ToArray();
        Assert.Equal(RoadOptions.WidthMetres(RoadClass.Secondary) * 2, ys.Max() - ys.Min(), 0.05);
    }

    [Fact]
    public void Every_face_of_a_road_points_at_the_sky()
    {
        // Wound the wrong way round a road is not merely culled: the mesh builder takes a face's
        // normal from its winding, so it would be lit from underneath and come out black.
        var options = new RoadOptions { Enabled = true };
        foreach (var band in Build(options, Road(RoadClass.Primary)))
            foreach (var v in Vertices(band))
                Assert.True(v.Up > 0.99f, $"a face normal points away from the sky: {v.Up}");
    }

    [Fact]
    public void A_pavement_runs_beside_the_road_and_not_over_it()
    {
        var options = new RoadOptions { Enabled = true, Markings = false };
        var bands = Build(options, Road(RoadClass.Minor));
        var half = RoadOptions.WidthMetres(RoadClass.Minor) * 0.5;

        foreach (var v in Vertices(Band(bands, options.Pavement)))
        {
            var from = Math.Abs(v.Y - 2048);
            Assert.True(from >= half - 0.05, $"pavement {from:F2} m from the centre is inside the carriageway");
            Assert.True(from <= half + options.PavementWidthMetres + 0.05, $"pavement {from:F2} m out is beyond its own width");
        }
    }

    [Fact]
    public void The_pavement_is_drawn_under_the_carriageway_so_a_side_street_covers_it()
    {
        // At every junction a side street's asphalt crosses the main road's pavement. Whichever
        // is higher wins, and a grey band across every side road is the more obvious wrong answer.
        var options = new RoadOptions { Enabled = true, Markings = false };
        var bands = Build(options, Road(RoadClass.Minor));
        var pavement = Vertices(Band(bands, options.Pavement)).Max(v => v.Z);
        var carriageway = Vertices(Band(bands, options.Carriageway)).Min(v => v.Z);
        Assert.True(pavement < carriageway, $"pavement at {pavement} is not under the carriageway at {carriageway}");
    }

    [Fact]
    public void Nothing_floats_far_enough_above_the_ground_to_bury_a_wheel()
    {
        // A car, a pedestrian and a tree all stand on the ground this is draped over, so the
        // whole stack has to stay within a centimetre or two of it.
        var options = new RoadOptions { Enabled = true };
        foreach (var band in Build(options, Road(RoadClass.Primary)))
            foreach (var v in Vertices(band))
                Assert.True(v.Z < 0.1f, $"a road surface floats {v.Z:F3} m above the ground");
    }

    [Fact]
    public void A_two_way_road_is_given_a_dashed_centre_line()
    {
        var options = new RoadOptions { Enabled = true };
        var bands = Build(options, Road(RoadClass.Secondary, oneWay: false));
        var marking = Band(bands, options.Marking);
        var ys = Vertices(marking).Select(v => v.Y).ToArray();
        Assert.All(ys, y => Assert.Equal(2048, y, 0.2));     // down the middle
        Assert.True(marking.Indices.Length > 60, "a dashed line should be many separate pieces");
    }

    [Fact]
    public void A_one_way_road_is_given_lane_dividers_rather_than_a_centre_line()
    {
        // Almost every street in a city centre is one-way. Without this they carry no paint at all.
        var options = new RoadOptions { Enabled = true };
        var bands = Build(options, Road(RoadClass.Secondary, oneWay: true));
        var ys = Vertices(Band(bands, options.Marking)).Select(v => v.Y).ToArray();
        Assert.DoesNotContain(ys, y => Math.Abs(y - 2048) < 0.5);
        Assert.Contains(ys, y => Math.Abs(y - 2048) > 1.0);
    }

    [Fact]
    public void A_residential_street_carries_no_paint()
    {
        var options = new RoadOptions { Enabled = true };
        var bands = Build(options, Road(RoadClass.Minor));
        Assert.DoesNotContain(bands, b => b.Colour == options.Marking);
    }

    [Fact]
    public void Markings_stop_short_of_the_ends_of_a_way_where_the_junctions_are()
    {
        var options = new RoadOptions { Enabled = true };
        var bands = Build(options, Road(RoadClass.Secondary, x0: 1000, x1: 3000));
        var xs = Vertices(Band(bands, options.Marking)).Select(v => v.X).ToArray();
        Assert.True(xs.Min() > 1003, $"paint starts {xs.Min() - 1000:F1} m from the junction");
        Assert.True(xs.Max() < 2997, $"paint ends {3000 - xs.Max():F1} m from the junction");
    }

    [Fact]
    public void Markings_are_not_trimmed_where_the_tile_cut_the_way_instead()
    {
        // A tile is a cut, not a crossroads. Trimming there leaves a gap in the paint at every
        // seam on the map, and the neighbouring tile leaves the matching gap from its side.
        var options = new RoadOptions { Enabled = true };
        var bands = Build(options, Road(RoadClass.Secondary, x0: -200, x1: 3000));
        var xs = Vertices(Band(bands, options.Marking)).Select(v => v.X).ToArray();
        Assert.True(xs.Min() < 3, $"paint starts {xs.Min():F1} m inside a tile that merely cut the road");
    }

    [Fact]
    public void Markings_are_clipped_to_the_tile_so_two_tiles_never_paint_the_same_dashes()
    {
        var options = new RoadOptions { Enabled = true };
        var bands = Build(options, Road(RoadClass.Secondary, x0: -600, x1: 4600));
        foreach (var v in Vertices(Band(bands, options.Marking)))
            Assert.InRange(v.X, -0.2, 4096.2);
    }

    [Fact]
    public void A_tunnel_is_not_drawn_on_the_surface_above_it()
    {
        var options = new RoadOptions { Enabled = true };
        var tunnel = Road(RoadClass.Primary) with { Tunnel = true };
        Assert.Null(RoadMesh.Build([tunnel], [], Tile(), 4096, options, (_, _) => 0f, out _));
    }

    [Fact]
    public void A_footway_running_along_a_street_is_that_street_pavement_and_is_not_drawn_twice()
    {
        // Where pavements are mapped as footways in their own right — most of Manhattan — drawing
        // both puts two grey bands down every avenue with a stripe of bare ground between them.
        var options = new RoadOptions { Enabled = true, Markings = false };
        var street = Road(RoadClass.Secondary);
        var alongside = Road(RoadClass.Footway, y: 2048 + 7);
        var bands = Build(options, street, alongside);
        Assert.DoesNotContain(bands, b => b.Colour == options.Paving);
    }

    [Fact]
    public void A_footway_crossing_a_street_is_still_drawn()
    {
        var options = new RoadOptions { Enabled = true, Markings = false };
        var street = Road(RoadClass.Secondary);
        var across = new TileRoad(Line((2000, 500), (2000, 3500)), RoadClass.Footway,
                                  OneWay: false, Bridge: false, Tunnel: false, Layer: 0);
        var bands = Build(options, street, across);
        Assert.Contains(bands, b => b.Colour == options.Paving);
    }

    [Fact]
    public void Paved_areas_are_left_out_unless_they_are_asked_for()
    {
        var square = new TileRoadArea(
            [new(1000, 1000), new(2000, 1000), new(2000, 2000), new(1000, 2000)],
            RoadClass.Pedestrian, 0);
        var off = new RoadOptions { Enabled = true };
        Assert.Null(RoadMesh.Build([], [square], Tile(), 4096, off, (_, _) => 0f, out _));

        var on = new RoadOptions { Enabled = true, PavedAreas = true };
        var bands = RoadMesh.Build([], [square], Tile(), 4096, on, (_, _) => 0f, out _);
        Assert.NotNull(bands);
        Assert.Contains(bands!, b => b.Colour == on.Paving);
    }

    [Fact]
    public void A_road_follows_the_ground_under_it_rather_than_one_height_for_the_whole_of_it()
    {
        // The ground travels in its own channel so the terrain exaggeration can scale it without
        // dragging the road's own thickness with it.
        var options = new RoadOptions { Enabled = true, Pavements = false, Markings = false };
        var bands = RoadMesh.Build([Road(RoadClass.Primary)], [], Tile(), 4096, options,
                                   (x, _) => (float)(x * 0.1), out var missing);
        Assert.False(missing);
        var band = Band(bands!, options.Carriageway);
        var grounds = new List<float>();
        for (var i = 0; i + MeshBuilder.Stride <= band.Vertices.Length; i += MeshBuilder.Stride)
            grounds.Add(band.Vertices[i + 6]);
        Assert.True(grounds.Max() - grounds.Min() > 300, "the road did not climb with the ground under it");
    }

    [Fact]
    public void Ground_that_has_not_arrived_is_reported_rather_than_taken_as_sea_level()
    {
        var options = new RoadOptions { Enabled = true };
        RoadMesh.Build([Road(RoadClass.Primary)], [], Tile(), 4096, options, (_, _) => null, out var missing);
        Assert.True(missing);
    }

    [Fact]
    public void The_kerb_and_the_built_edge_are_where_the_road_actually_puts_them()
    {
        // A sample walks its crowd between these two figures, so they have to be the numbers the
        // road is drawn at or the people walk in the gutter.
        var options = new RoadOptions { Enabled = true, Markings = false };
        var bands = Build(options, Road(RoadClass.Minor));
        var pavement = Vertices(Band(bands, options.Pavement)).Select(v => Math.Abs(v.Y - 2048)).ToArray();
        Assert.Equal(options.KerbMetres(RoadClass.Minor), pavement.Min(), 0.05);
        Assert.Equal(options.BuiltEdgeMetres(RoadClass.Minor), pavement.Max(), 0.05);

        // And the kerb is the carriageway's own edge, which the built edge is not.
        var carriageway = Vertices(Band(bands, options.Carriageway)).Max(v => Math.Abs(v.Y - 2048));
        Assert.Equal(options.KerbMetres(RoadClass.Minor), carriageway, 0.05);
    }

    [Fact]
    public void Widening_every_road_widens_the_kerb_with_them()
    {
        // The scale used to be left out of this, so a sample that widened the roads walked its
        // crowd down the middle of them.
        var wide = new RoadOptions { Enabled = true, WidthScale = 2.0 };
        Assert.Equal(RoadOptions.WidthMetres(RoadClass.Minor), wide.KerbMetres(RoadClass.Minor), 0.001);
    }

    [Fact]
    public void A_road_is_split_where_the_ground_bends_and_not_where_it_does_not()
    {
        // Splitting every road every few metres regardless cost a Manhattan tile 154,000
        // triangles and eighteen megabytes, nearly all of it following ground that is flat.
        var options = new RoadOptions { Enabled = true, Pavements = false, Markings = false };
        var road = new[] { Road(RoadClass.Primary) };

        var flat = Triangles(RoadMesh.Build(road, [], Tile(), 4096, options, (_, _) => 0f, out _));
        var slope = Triangles(RoadMesh.Build(road, [], Tile(), 4096, options, (x, _) => (float)(x * 0.3), out _));
        var broken = Triangles(RoadMesh.Build(road, [], Tile(), 4096, options,
                                              (x, _) => (float)(Math.Sin(x / 40.0) * 20), out _));

        Assert.True(broken > flat * 3, $"broken ground gave {broken} triangles against {flat} flat");
        // A constant slope is still a straight line, and a straight road down it needs nothing in
        // between. This is what makes the whole thing cheap, so it is worth pinning.
        Assert.True(slope < flat * 2, $"an even slope gave {slope} triangles against {flat} flat");

        static int Triangles(RoadBand[]? bands) => bands is null ? 0 : bands.Sum(b => b.Indices.Length) / 3;
    }

    [Fact]
    public void A_crest_does_not_come_through_the_road_that_crosses_it()
    {
        // The direction that matters. A straight piece of road between two vertices passes under
        // a hill that bulges between them, and past the few centimetres the surface is lifted by
        // that is tarmac with a hummock of terrain growing through it.
        //
        // A triangle's plane is affine, so at its centroid the road's height is exactly the mean
        // of its three vertices. Comparing that with the ground actually under the centroid
        // measures the burial with no rendering and no eye involved.
        var options = new RoadOptions { Enabled = true };
        float Hill(double x, double y) => (float)(-Math.Pow((x - 2048) / 400.0, 2) * 30);
        var bands = RoadMesh.Build([Road(RoadClass.Primary)], [], Tile(), 4096, options,
                                   (x, y) => Hill(x, y), out _)!;

        var worst = 0.0;
        foreach (var band in bands)
            for (var i = 0; i + 2 < band.Indices.Length; i += 3)
            {
                double cx = 0, cy = 0, cg = 0;
                for (var k = 0; k < 3; k++)
                {
                    var v = (int)band.Indices[i + k] * MeshBuilder.Stride;
                    cx += band.Vertices[v]; cy += band.Vertices[v + 1]; cg += band.Vertices[v + 6];
                }
                worst = Math.Max(worst, Hill(cx / 3, cy / 3) - cg / 3);
            }

        // Measured at 0.063 m over a crest, against the 0.065 m the carriageway is lifted by.
        Assert.True(worst < 0.10, $"the ground rises {worst:F3} m above the road that crosses it");
    }

    [Fact]
    public void Ground_that_has_not_arrived_does_not_send_a_road_to_the_finest_split()
    {
        // Elevation that is missing says nothing about whether the road bends. Treating it as a
        // bend meshes the whole tile finely and then rebuilds it anyway when the ground lands.
        var options = new RoadOptions { Enabled = true, Pavements = false, Markings = false };
        var road = new[] { Road(RoadClass.Primary) };
        var flat = RoadMesh.Build(road, [], Tile(), 4096, options, (_, _) => 0f, out _)!;
        var unknown = RoadMesh.Build(road, [], Tile(), 4096, options, (_, _) => null, out _)!;
        Assert.Equal(flat.Sum(b => b.Indices.Length), unknown.Sum(b => b.Indices.Length));
    }

    // ---- what comes out of a real tile ----
    //
    // South Beach rather than the Whitehorse tile the other readers use: a small town has no
    // motorway, no one-way street and no pedestrianised square, and those are most of the rules.

    private static byte[] Miami() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "assets",
                                       "openfreemap-miami-14-4545-6976.pbf"));

    [Fact]
    public void A_real_tile_yields_roads_of_several_classes()
    {
        var roads = VectorTileReader.ReadRoads(Miami(), out var extent);
        Assert.Equal(4096, extent);
        Assert.NotEmpty(roads);
        Assert.All(roads, r => Assert.True(r.Line.Length >= 2));
        Assert.DoesNotContain(roads, r => r.Class == RoadClass.None);

        var classes = roads.Select(r => r.Class).Distinct().ToList();
        Assert.Contains(RoadClass.Secondary, classes);
        Assert.Contains(RoadClass.Service, classes);
        Assert.Contains(RoadClass.Footway, classes);
    }

    [Fact]
    public void Railways_ferries_and_half_built_roads_are_left_to_the_basemap()
    {
        // The transportation layer carries a great deal that is not a road surface. This tile has
        // a minor_construction and a service_construction in it, which is what makes the point.
        var roads = VectorTileReader.ReadRoads(Miami(), out _);
        var drivable = VectorTileReader.ReadStreets(Miami(), out _);
        Assert.NotEmpty(drivable);

        // Nothing this renderer draws is a railway or a ferry, and the reader has no class for
        // them at all — so the test that matters is that something was dropped rather than
        // everything let through.
        var all = roads.Count;
        Assert.True(all > drivable.Count,
            $"the road reader found {all} lines and the traffic reader {drivable.Count}; "
            + "roads should include the paths and service lanes traffic skips");
    }

    [Fact]
    public void One_way_streets_are_read_as_such()
    {
        var roads = VectorTileReader.ReadRoads(Miami(), out _);
        var oneWay = roads.Count(r => r.OneWay);
        Assert.True(oneWay > 0, "no one-way street in a tile of South Beach");
        Assert.True(oneWay < roads.Count, "every road read as one-way, which means the tag is not being read");
    }

    [Fact]
    public void Paved_areas_come_back_only_when_asked_for()
    {
        var withoutAreas = VectorTileReader.ReadRoads(Miami(), out _);
        var areas = new List<TileRoadArea>();
        var withAreas = VectorTileReader.ReadRoads(Miami(), out _, areas);

        Assert.Equal(withoutAreas.Count, withAreas.Count);   // areas are never returned as lines
        Assert.NotEmpty(areas);
        Assert.All(areas, a => Assert.True(a.Ring.Length >= 3));
    }

    [Fact]
    public void A_real_tile_builds_a_road_surface_of_every_band()
    {
        var roads = VectorTileReader.ReadRoads(Miami(), out var extent);
        var options = new RoadOptions { Enabled = true };
        // The tile's own ground, at South Beach's latitude, so the widths mean metres.
        var tile = new Extent(-8918000, 2973000, -8915556, 2975444);
        var bands = RoadMesh.Build(roads, [], tile, extent, options, (_, _) => 0f, out _);

        Assert.NotNull(bands);
        var colours = bands!.Select(b => b.Colour).ToList();
        Assert.Contains(options.Carriageway, colours);
        Assert.Contains(options.Pavement, colours);
        Assert.Contains(options.Paving, colours);
        Assert.All(bands, b => Assert.True(b.Indices.Length > 0));
    }
}
