using System.Text.Json;
using TileRidge.Geo;
using TileRidge.Scene;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// RFC 7946 is a short spec with a finite list of things in it, so "supports all of GeoJSON" can
/// be a table rather than a claim. Each test below is one row of that table.
/// </summary>
public class GeoJsonSpecTests
{
    private static GeoJsonDocument RoundTrip(string json)
    {
        var doc = GeoJson.Parse(json);
        return GeoJson.Parse(doc.ToJson());
    }

    [Fact]
    public void Every_geometry_type_is_read()
    {
        const string json = """
        {"type":"GeometryCollection","geometries":[
          {"type":"Point","coordinates":[1,2]},
          {"type":"MultiPoint","coordinates":[[1,2],[3,4]]},
          {"type":"LineString","coordinates":[[1,2],[3,4]]},
          {"type":"MultiLineString","coordinates":[[[1,2],[3,4]],[[5,6],[7,8]]]},
          {"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,0]]]},
          {"type":"MultiPolygon","coordinates":[[[[0,0],[1,0],[1,1],[0,0]]],[[[2,2],[3,2],[3,3],[2,2]]]]}
        ]}
        """;
        var doc = GeoJson.Parse(json);
        Assert.Equal("GeometryCollection", doc.Type);
        Assert.Equal(6, doc.Geometry!.Geometries.Count);
        // One point, two points, one line, two lines, one polygon, two polygons.
        Assert.Equal(1 + 2 + 1 + 2 + 1 + 2, doc.ToShapes().Count);
    }

    [Fact]
    public void A_geometry_collection_nested_inside_another_is_walked_right_down()
    {
        const string json = """
        {"type":"GeometryCollection","geometries":[
          {"type":"GeometryCollection","geometries":[
            {"type":"GeometryCollection","geometries":[{"type":"Point","coordinates":[9,9]}]}]}]}
        """;
        var shapes = GeoJson.ReadShapes(json);
        var shape = Assert.Single(shapes);
        Assert.Equal(ShapeKind.Point, shape.Kind);
        var (lat, lon) = shape.LatLon().Single();
        Assert.Equal(9, lon, 6);
        Assert.Equal(9, lat, 6);
    }

    [Fact]
    public void A_feature_with_a_null_geometry_is_legal_and_survives()
    {
        const string json = """{"type":"Feature","geometry":null,"properties":{"a":1}}""";
        var doc = RoundTrip(json);
        var f = Assert.Single(doc.Features);
        Assert.Null(f.Geometry);
        Assert.Equal(1, f.Properties!["a"].GetInt32());
        Assert.Empty(doc.ToShapes());
    }

    [Fact]
    public void Null_properties_stay_null_rather_than_becoming_an_empty_object()
    {
        const string json = """{"type":"Feature","geometry":null,"properties":null}""";
        var doc = RoundTrip(json);
        Assert.Null(Assert.Single(doc.Features).Properties);
    }

    [Fact]
    public void Polygon_holes_are_kept_and_written_back()
    {
        const string json = """
        {"type":"Polygon","coordinates":[
          [[0,0],[4,0],[4,4],[0,4],[0,0]],
          [[1,1],[2,1],[2,2],[1,2],[1,1]]]}
        """;
        var shape = Assert.Single(GeoJson.ReadShapes(json));
        Assert.Single(shape.Holes);
        Assert.Equal(4, shape.Holes[0].Count);

        var again = Assert.Single(GeoJson.ReadShapes(GeoJson.Write([shape])));
        Assert.Single(again.Holes);
    }

    [Fact]
    public void A_third_number_in_a_position_is_an_altitude_and_comes_back_out()
    {
        const string json = """{"type":"LineString","coordinates":[[1,2,300],[3,4,400]]}""";
        var shape = Assert.Single(GeoJson.ReadShapes(json));
        Assert.Equal([300d, 400d], shape.Elevations!);

        var written = GeoJson.Write([shape]);
        Assert.Equal([300d, 400d], Assert.Single(GeoJson.ReadShapes(written)).Elevations!);
    }

    [Fact]
    public void A_bbox_survives_at_every_level_the_spec_allows_one()
    {
        const string json = """
        {"type":"FeatureCollection","bbox":[0,0,10,10],"features":[
          {"type":"Feature","bbox":[1,1,2,2],"properties":null,
           "geometry":{"type":"Point","bbox":[1,1,1,1],"coordinates":[1,1]}}]}
        """;
        var doc = RoundTrip(json);
        Assert.Equal([0d, 0, 10, 10], doc.BoundingBox!);
        var f = Assert.Single(doc.Features);
        Assert.Equal([1d, 1, 2, 2], f.BoundingBox!);
        Assert.Equal([1d, 1, 1, 1], f.Geometry!.BoundingBox!);
    }

    [Fact]
    public void Foreign_members_survive_a_round_trip()
    {
        const string json = """
        {"type":"FeatureCollection","name":"my layer","crs":{"type":"name"},"features":[
          {"type":"Feature","title":"kept","properties":null,
           "geometry":{"type":"Point","coordinates":[1,1],"note":"also kept"}}]}
        """;
        var doc = RoundTrip(json);
        Assert.Equal("my layer", doc.Foreign!["name"].GetString());
        Assert.Equal(JsonValueKind.Object, doc.Foreign["crs"].ValueKind);
        var f = Assert.Single(doc.Features);
        Assert.Equal("kept", f.Foreign!["title"].GetString());
        Assert.Equal("also kept", f.Geometry!.Foreign!["note"].GetString());
    }

    [Fact]
    public void An_id_may_be_a_string_or_a_number_and_keeps_its_kind()
    {
        var text = RoundTrip("""{"type":"Feature","id":"abc","geometry":null,"properties":null}""");
        Assert.Equal(JsonValueKind.String, Assert.Single(text.Features).Id!.Value.ValueKind);

        var number = RoundTrip("""{"type":"Feature","id":17,"geometry":null,"properties":null}""");
        Assert.Equal(17, Assert.Single(number.Features).Id!.Value.GetInt32());
    }

    [Fact]
    public void An_empty_coordinates_array_is_an_empty_geometry_not_an_error()
    {
        foreach (var type in new[] { "Point", "LineString", "Polygon", "MultiPolygon" })
        {
            var doc = GeoJson.Parse($$"""{"type":"{{type}}","coordinates":[]}""");
            Assert.Empty(doc.ToShapes());
        }
    }

    [Fact]
    public void A_bare_geometry_a_feature_and_a_collection_are_all_valid_at_the_top_level()
    {
        Assert.Single(GeoJson.ReadShapes("""{"type":"Point","coordinates":[1,1]}"""));
        Assert.Single(GeoJson.ReadShapes("""{"type":"Feature","properties":null,"geometry":{"type":"Point","coordinates":[1,1]}}"""));
        Assert.Single(GeoJson.ReadShapes("""
            {"type":"FeatureCollection","features":[
              {"type":"Feature","properties":null,"geometry":{"type":"Point","coordinates":[1,1]}}]}
            """));
    }

    [Fact]
    public void Coordinates_are_longitude_then_latitude()
    {
        // Longitude 100, latitude 0 is a long way east on the equator. The other way round it
        // would be an impossible latitude, which is exactly the mix-up this pins down.
        var shape = Assert.Single(GeoJson.ReadShapes("""{"type":"Point","coordinates":[100,0]}"""));
        var (lat, lon) = shape.LatLon().Single();
        Assert.Equal(100, lon, 6);
        Assert.Equal(0, lat, 6);
    }

    [Fact]
    public void A_position_with_one_number_is_rejected()
    {
        Assert.Throws<FormatException>(() => GeoJson.Parse("""{"type":"Point","coordinates":[1]}"""));
    }

    [Fact]
    public void Simplestyle_colours_are_read_and_written()
    {
        const string json = """
        {"type":"Feature","properties":{"stroke":"#ff0000","stroke-width":7,"fill":"#0000ff","fill-opacity":0.25},
         "geometry":{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,0]]]}}
        """;
        var shape = Assert.Single(GeoJson.ReadShapes(json));
        Assert.Equal(1f, shape.Stroke!.Value.R, 2);
        Assert.Equal(7, shape.StrokeWidthPixels);
        Assert.Equal(1f, shape.Fill!.Value.B, 2);
        Assert.Equal(0.25f, shape.Fill.Value.A, 2);

        var again = Assert.Single(GeoJson.ReadShapes(GeoJson.Write([shape])));
        Assert.Equal(7, again.StrokeWidthPixels);
        Assert.Equal(0.25f, again.Fill!.Value.A, 2);
    }

    [Fact]
    public void A_line_drawn_here_comes_back_with_the_same_points()
    {
        var line = MapShapes.Line([(51.5, -0.1), (48.85, 2.35), (52.37, 4.89)]);
        var again = Assert.Single(GeoJson.ReadShapes(GeoJson.Write([line])));
        var before = line.LatLon().ToList();
        var after = again.LatLon().ToList();
        Assert.Equal(before.Count, after.Count);
        for (var i = 0; i < before.Count; i++)
        {
            Assert.Equal(before[i].Lat, after[i].Lat, 6);
            Assert.Equal(before[i].Lon, after[i].Lon, 6);
        }
    }
}

public class GpxTests
{
    private const string Sample = """
    <?xml version="1.0" encoding="UTF-8"?>
    <gpx version="1.1" creator="test" xmlns="http://www.topografix.com/GPX/1/1">
      <wpt lat="46.8523" lon="-121.7603"><ele>4392</ele><name>Rainier</name></wpt>
      <rte><name>a route</name>
        <rtept lat="47.0" lon="-121.0"/><rtept lat="47.1" lon="-121.1"/></rte>
      <trk><name>a track</name>
        <trkseg>
          <trkpt lat="46.0" lon="-121.0"><ele>100</ele><time>2026-01-02T03:04:05Z</time></trkpt>
          <trkpt lat="46.1" lon="-121.1"><ele>200</ele><time>2026-01-02T03:05:05Z</time></trkpt>
        </trkseg>
        <trkseg>
          <trkpt lat="45.0" lon="-120.0"/><trkpt lat="45.1" lon="-120.1"/>
        </trkseg>
      </trk>
    </gpx>
    """;

    [Fact]
    public void Waypoints_routes_and_both_track_segments_are_all_read()
    {
        var shapes = Gpx.ReadShapes(Sample);
        Assert.Equal(4, shapes.Count);                       // one waypoint, one route, two segments
        Assert.Equal(ShapeKind.Point, shapes[0].Kind);
        Assert.Equal("Rainier", shapes[0].Id);
        Assert.Equal(3, shapes.Count(s => s.Kind == ShapeKind.Polyline));
    }

    [Fact]
    public void Two_track_segments_stay_two_lines_rather_than_being_joined()
    {
        // The gap between segments is where the recorder stopped. Joined, a path would show a
        // straight line across whatever lies between.
        var tracks = Gpx.ReadShapes(Sample).Where(s => s.Id == "a track").ToList();
        Assert.Equal(2, tracks.Count);
        Assert.All(tracks, t => Assert.Equal(2, t.Points.Count));
    }

    [Fact]
    public void Elevation_and_time_are_read_and_written_back()
    {
        var track = Gpx.ReadShapes(Sample).First(s => s.Times is not null);
        Assert.Equal([100d, 200d], track.Elevations!);
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), track.Times![0]);

        var again = Gpx.ReadShapes(Gpx.Write([track])).First();
        Assert.Equal([100d, 200d], again.Elevations!);
        Assert.Equal(track.Times[1], again.Times![1]);
    }

    [Fact]
    public void A_file_that_declares_no_namespace_is_still_read()
    {
        const string bare = """
        <gpx version="1.1"><trk><trkseg>
          <trkpt lat="1" lon="2"/><trkpt lat="3" lon="4"/>
        </trkseg></trk></gpx>
        """;
        Assert.Single(Gpx.ReadShapes(bare));
    }

    [Fact]
    public void The_format_is_sniffed_from_the_content_not_the_extension()
    {
        Assert.Equal(ShapeFormat.Gpx, ShapeFile.Detect(Sample));
        Assert.Equal(ShapeFormat.GeoJson, ShapeFile.Detect("""  {"type":"Point","coordinates":[1,1]}"""));
        Assert.Single(ShapeFile.Read(Sample), s => s.Kind == ShapeKind.Point);
    }
}

public class ShapeFillTests
{
    [Fact]
    public void A_polygon_with_no_fill_property_is_outlined_rather_than_filled()
    {
        // The renderer has no alpha on a scene instance, so a default translucent fill would
        // come out as an opaque slab over the map. Better to draw no fill than the wrong one.
        const string json = """{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,0]]]}""";
        var shape = Assert.Single(GeoJson.ReadShapes(json));
        Assert.Null(shape.Fill);
        Assert.NotNull(shape.Stroke);
    }

    [Fact]
    public void A_fill_the_file_asks_for_is_kept_opacity_and_all()
    {
        const string json = """
        {"type":"Feature","properties":{"fill":"#00ff00","fill-opacity":0.25},
         "geometry":{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,0]]]}}
        """;
        var shape = Assert.Single(GeoJson.ReadShapes(json));
        Assert.Equal(0.25f, shape.Fill!.Value.A, 2);
        // Round-tripped, because the file said so — even though nothing draws it.
        Assert.Equal(0.25f, Assert.Single(GeoJson.ReadShapes(GeoJson.Write([shape]))).Fill!.Value.A, 2);
    }
}
