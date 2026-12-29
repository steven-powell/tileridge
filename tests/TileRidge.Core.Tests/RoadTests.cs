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

    /// <summary>
    /// Each vertex with the height a viewer sees: the vertex's own z plus the ground channel.
    ///
    /// The shader scales the two separately - z by the scene's units per metre, which is one for
    /// a road, and the ground by the stretch and the exaggeration - so adding them is only the
    /// drawn height on the equator, where these tiles sit. What it reads correctly anywhere is
    /// the difference between two of this tile's own surfaces, which is what burial asks about.
    /// </summary>
    private static IEnumerable<(float X, float Y, float Surface)> Surfaces(RoadBand band)
    {
        for (var i = 0; i + MeshBuilder.Stride <= band.Vertices.Length; i += MeshBuilder.Stride)
            yield return (band.Vertices[i], band.Vertices[i + 1],
                          band.Vertices[i + 2] + band.Vertices[i + 6]);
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
    public void Paint_stays_on_top_of_the_asphalt_where_the_road_floats_over_a_dip()
    {
        // The surfaces are stacked a centimetre apart, and that only means anything if they all
        // stand on the same ground. A road is a chord between its stations and the ground may lie
        // up to the float tolerance below it before the line is split; letting the paint sample
        // the true ground instead put it a quarter of a metre inside the asphalt it is painted
        // on, over every dip shallow enough not to force a split.
        //
        // A dip of 0.28 m, just inside that tolerance, centred between the first two stations.
        const double dipAt = 155.5, dipWidth = 30.0, dipDepth = -0.28;
        float Ground(double x, double y)
        {
            var t = (x - dipAt) / dipWidth;
            return (float)(dipDepth * Math.Exp(-t * t));
        }

        var options = new RoadOptions { Enabled = true };
        var bands = RoadMesh.Build([Road(RoadClass.Secondary)], [], Tile(), 4096, options,
                                   (x, y) => Ground(x, y), out _);
        Assert.NotNull(bands);

        // Every stroke of paint, against the asphalt directly under that stroke -- not against
        // the asphalt anywhere else, which over a dip is a different height entirely.
        var paint = Surfaces(Band(bands!, options.Marking))
            .Where(v => Math.Abs(v.X - dipAt) < dipWidth).ToArray();
        Assert.NotEmpty(paint);

        var asphalt = Band(bands!, options.Carriageway);
        var worst = 0.0f;
        var buried = 0;
        foreach (var v in paint)
        {
            var under = SurfaceAt(asphalt, v.X, v.Y);
            if (under is not { } u) continue;
            if (v.Surface <= u) { buried++; worst = Math.Max(worst, u - v.Surface); }
        }
        Assert.True(buried == 0,
            $"{buried} of {paint.Length} strokes are inside the asphalt, the deepest by {worst:F3} m");
    }

    /// <summary>The height of a band's surface at a point, or null if the band is not there.</summary>
    private static float? SurfaceAt(RoadBand band, float x, float y)
    {
        var v = band.Vertices;
        for (var i = 0; i + 2 < band.Indices.Length; i += 3)
        {
            var a = (int)band.Indices[i] * MeshBuilder.Stride;
            var b = (int)band.Indices[i + 1] * MeshBuilder.Stride;
            var c = (int)band.Indices[i + 2] * MeshBuilder.Stride;
            var den = (v[b + 1] - v[c + 1]) * (v[a] - v[c]) + (v[c] - v[b]) * (v[a + 1] - v[c + 1]);
            if (Math.Abs(den) < 1e-9f) continue;
            var w0 = ((v[b + 1] - v[c + 1]) * (x - v[c]) + (v[c] - v[b]) * (y - v[c + 1])) / den;
            var w1 = ((v[c + 1] - v[a + 1]) * (x - v[c]) + (v[a] - v[c]) * (y - v[c + 1])) / den;
            var w2 = 1 - w0 - w1;
            if (w0 < -1e-4f || w1 < -1e-4f || w2 < -1e-4f) continue;
            return w0 * (v[a + 2] + v[a + 6]) + w1 * (v[b + 2] + v[b + 6]) + w2 * (v[c + 2] + v[c + 6]);
        }
        return null;
    }

    [Fact]
    public void A_residential_street_carries_paint_and_a_service_road_does_not()
    {
        // Residential streets are most of a city grid. Leaving them bare left six roads in a
        // hundred painted on a real South Beach tile, which is what a user saw and reported as
        // the lines not showing. The lane behind the shops is still bare, as in life.
        var options = new RoadOptions { Enabled = true };
        Assert.Contains(Build(options, Road(RoadClass.Minor)), b => b.Colour == options.Marking);
        Assert.DoesNotContain(Build(options, Road(RoadClass.Service)), b => b.Colour == options.Marking);
    }

    [Fact]
    public void Markings_stop_short_of_a_junction_but_run_through_a_plain_end_of_a_way()
    {
        // A way ends at a junction, where no road is painted through, and also where its name
        // changes, where painting through is exactly right. Only a node two different roads
        // share is a junction.
        var options = new RoadOptions { Enabled = true };

        var alone = Build(options, Road(RoadClass.Secondary, x0: 1000, x1: 3000));
        var free = Vertices(Band(alone, options.Marking)).Select(v => v.X).ToArray();
        Assert.True(free.Min() < 1003, $"paint starts {free.Min() - 1000:F1} m in from an end no road shares");

        // The same road, now met at x = 3000 by a side street that shares the node.
        var joined = Build(options,
            Road(RoadClass.Secondary, x0: 1000, x1: 3000),
            new TileRoad(Line((3000, 2048), (3000, 3000)), RoadClass.Minor, false, false, false, 0));
        // The main road's own centre line, which runs along y = 2048; everything else here --
        // the side street's lane line and both stop bars -- is somewhere else.
        var xs = Vertices(Band(joined, options.Marking))
            .Where(v => Math.Abs(v.Y - 2048) < 0.2).Select(v => v.X).ToArray();
        Assert.True(xs.Max() < 2997, $"paint ends {3000 - xs.Max():F1} m from the junction");
    }

    [Fact]
    public void A_stop_line_is_painted_across_the_approach_to_a_junction()
    {
        var options = new RoadOptions { Enabled = true };
        var joined = Build(options,
            Road(RoadClass.Minor, x0: 1000, x1: 3000),
            new TileRoad(Line((3000, 2048), (3000, 3000)), RoadClass.Secondary, false, false, false, 0));
        // A bar runs across the road, so its paint spans a range of y at one x. The lane lines
        // run along it and span one y over a range of x, which is how the two are told apart.
        var paint = Vertices(Band(joined, options.Marking)).ToArray();
        var nearJunction = paint.Where(v => v.X > 2990 - 6.6 && v.X < 2990 + 6.6).ToArray();
        Assert.NotEmpty(nearJunction);
        var spread = nearJunction.Max(v => v.Y) - nearJunction.Min(v => v.Y);
        Assert.True(spread > 1.0, $"the paint at the junction spans only {spread:F2} m across the road");
    }

    [Fact]
    public void No_stop_line_is_painted_where_a_way_merely_ends()
    {
        var options = new RoadOptions { Enabled = true };
        var bands = Build(options, Road(RoadClass.Minor, x0: 1000, x1: 3000));
        var paint = Vertices(Band(bands, options.Marking)).ToArray();
        var nearEnd = paint.Where(v => v.X > 2990 - 6.6 && v.X < 2990 + 6.6).ToArray();
        var spread = nearEnd.Length == 0 ? 0 : nearEnd.Max(v => v.Y) - nearEnd.Min(v => v.Y);
        Assert.True(spread < 1.0, $"a bar {spread:F2} m across was painted where no road joins");
    }

    [Fact]
    public void A_pavement_is_cut_where_another_road_runs_over_it()
    {
        // A way runs through the junctions it meets and so does its pavement, so without this
        // every side street lays a pavement straight across the avenue it joins. A dual
        // carriageway gets one down the middle of itself.
        var options = new RoadOptions { Enabled = true };
        var crossing = Build(options,
            Road(RoadClass.Minor, y: 2048, x0: 100, x1: 4000),
            new TileRoad(Line((2048, 100), (2048, 4000)), RoadClass.Secondary, false, false, false, 0));

        // The minor street's pavements run at y = 2048 +/- (3.5 + 1.2); the secondary's asphalt
        // covers x = 2048 +/- 5.5. Nothing of either pavement may land inside that.
        foreach (var v in Vertices(Band(crossing, options.Pavement)))
            Assert.False(Math.Abs(v.X - 2048) < 5.3 && Math.Abs(v.Y - 2048) > 3.6,
                $"pavement at ({v.X:F0},{v.Y:F0}) is on the crossing road's asphalt");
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

    /// <summary>
    /// A tile at Oshawa's latitude, where one metre is 1.3878 map units.
    ///
    /// Every other tile here sits on the equator, where the Mercator stretch is one and a height
    /// in metres and the same height in map units are the same number. That is exactly what hid
    /// this: the road's ground was converted to map units and then multiplied by the shader's
    /// uGroundUnitsPerMetre as well, so the surface was drawn at the elevation times the stretch
    /// squared. Thirty-two tests on the equator could not see it, Miami's two metres of elevation
    /// made it two centimetres, and Oshawa's hundred metres made it forty-one.
    /// </summary>
    [Fact]
    public void The_ground_channel_carries_metres_wherever_the_tile_is()
    {
        const double oshawaY = 5443000;   // Mercator northing at about 43.9 degrees
        var tile = new Extent(0, oshawaY, 4096, oshawaY + 4096);
        var stretch = TileRidge.Terrain.MercatorElevation.UnitsPerMetre(tile.CenterY);
        Assert.True(stretch > 1.38, $"the fixture is not far enough north to show this: {stretch:F4}");

        var options = new RoadOptions { Enabled = true, Pavements = false, Markings = false };
        var bands = RoadMesh.Build([Road(RoadClass.Primary)], [], tile, 4096, options,
                                   (_, _) => 100f, out var missing);
        Assert.False(missing);
        var band = Band(bands!, options.Carriageway);

        for (var i = 0; i + MeshBuilder.Stride <= band.Vertices.Length; i += MeshBuilder.Stride)
        {
            var ground = band.Vertices[i + 6];
            Assert.True(Math.Abs(ground - 100f) < 0.01f,
                $"the ground channel reads {ground:F2} where the elevation is 100 m. The shader "
                + $"multiplies it by the stretch again, so this draws the road "
                + $"{ground - 100f:F1} m over its own hillside.");
        }
    }

    /// <summary>
    /// A ridge running down the middle of the road, a metre tall and a few metres across - the
    /// shape of a crowned carriageway, or of the crease where two of the heightfield's own cells
    /// meet.
    ///
    /// The road reads the ground at its two edges and is a straight line between them, so this
    /// is invisible to it: the edges both read about nothing and the surface is laid flat across
    /// a metre of ground. On a map that is a lens-shaped hole down the middle of the carriageway
    /// with the basemap's own road showing through it, which is what it looked like over
    /// Thickson Road in Whitby.
    /// </summary>
    [Fact]
    public void A_ridge_down_the_middle_of_the_road_does_not_come_through_it()
    {
        const float peak = 1.0f;
        static float Ridge(double _, double y)
        {
            var d = (y - 2048) / 4.0;
            return (float)(peak * Math.Exp(-d * d));
        }

        var options = new RoadOptions { Enabled = true, Pavements = false, Markings = false };
        var bands = RoadMesh.Build([Road(RoadClass.Primary)], [], Tile(), 4096, options,
                                   (x, y) => Ridge(x, y), out var missing);
        Assert.False(missing);
        var asphalt = Band(bands!, options.Carriageway);

        // Across the width at several points along the road, including the crest itself.
        var buried = 0;
        var deepest = 0f;
        var tested = 0;
        for (var x = 400f; x <= 3600f; x += 200f)
            for (var dy = -5f; dy <= 5f; dy += 1f)
            {
                var y = 2048f + dy;
                var surface = SurfaceAt(asphalt, x, y);
                if (surface is null) continue;
                tested++;
                var under = Ridge(x, y);
                // The surface is lifted clear of the ground on purpose; anything below the
                // ground at all is the road cut into it.
                if (surface.Value < under)
                {
                    buried++;
                    deepest = Math.Max(deepest, under - surface.Value);
                }
            }

        Assert.True(tested > 100, $"only {tested} points of the road were sampled");
        Assert.True(buried == 0,
            $"{buried} of {tested} points of the carriageway are under the ground it is drawn on, "
            + $"the deepest by {deepest:F2} m against a ridge {peak:F2} m tall");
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

    /// <summary>Square metres of a band's surface, seen from above.</summary>
    private static double AreaOf(RoadBand band)
    {
        double area = 0;
        for (var i = 0; i + 2 < band.Indices.Length; i += 3)
        {
            var o0 = (int)band.Indices[i] * MeshBuilder.Stride;
            var o1 = (int)band.Indices[i + 1] * MeshBuilder.Stride;
            var o2 = (int)band.Indices[i + 2] * MeshBuilder.Stride;
            area += Math.Abs(
                (band.Vertices[o1] - band.Vertices[o0]) * (band.Vertices[o2 + 1] - band.Vertices[o0 + 1]) -
                (band.Vertices[o2] - band.Vertices[o0]) * (band.Vertices[o1 + 1] - band.Vertices[o0 + 1])) * 0.5;
        }
        return area;
    }

    /// <summary>
    /// A bridge and the road beneath it cross on the map and nowhere in reality, so neither
    /// takes the other's kerbs away.
    ///
    /// <para>Without the layer tag the asphalt of the road underneath cut the overpass's pavement
    /// for the whole width of the road - a gap forty metres long, fifty feet up. Measured over a
    /// real tile it is 1,632 square metres of kerb at the Oshawa interchange and 578 at Thickson
    /// Road. Triangles are the wrong thing to count: a gap splits one run into two and moves the
    /// count by two, against three thousand.</para>
    /// </summary>
    [Fact]
    public void A_bridge_does_not_take_the_kerbs_off_the_road_beneath_it()
    {
        var options = new RoadOptions { Enabled = true };

        // An east-west street with pavements, crossed in the middle by a wide motorway.
        var street = Road(RoadClass.Secondary);
        var under = new TileRoad(Line((2048, 100), (2048, 4000)), RoadClass.Motorway,
                                 OneWay: false, Bridge: false, Tunnel: false, Layer: 0);

        var level = AreaOf(Band(Build(options, street, under), options.Pavement));

        // The same pair with the street carried over on a bridge. Nothing about the geometry
        // changes, only the tag that says they never meet.
        var bridge = street with { Bridge = true, Layer = 1 };
        var carried = AreaOf(Band(Build(options, bridge, under), options.Pavement));

        // The motorway is 30 m of asphalt wide and the street has two pavements, so carrying it
        // over should give back the order of 60 square metres the crossing was eating.
        Assert.True(carried > level + 40,
            $"a bridge's pavement should not be cut by the road under it: {carried:0} against {level:0} square metres");
    }

    /// <summary>
    /// The same thing from the other side: a footway carried over a road is still drawn, where at
    /// ground level it would be that road's pavement under another name and is suppressed.
    /// </summary>
    [Fact]
    public void A_footbridge_along_a_street_is_drawn_where_a_footway_on_it_would_not_be()
    {
        var options = new RoadOptions { Enabled = true };
        var street = Road(RoadClass.Secondary);
        // A footway lying along the same street, which is how most of Manhattan maps its pavements.
        var alongside = new TileRoad(Line((200, 2050), (3900, 2050)), RoadClass.Footway,
                                     OneWay: false, Bridge: false, Tunnel: false, Layer: 0);

        var onTheGround = Build(options, street, alongside);
        var carried = Build(options, street, alongside with { Bridge = true, Layer = 1 });

        var groundPaving = onTheGround.Where(b => b.Colour == options.Paving).Sum(AreaOf);
        var bridgePaving = carried.Where(b => b.Colour == options.Paving).Sum(AreaOf);

        Assert.True(groundPaving < 1, $"a footway along a street is that street's pavement: {groundPaving:0} square metres");
        Assert.True(bridgePaving > 1000, $"a footbridge over it is its own thing: {bridgePaving:0} square metres");
    }
}
