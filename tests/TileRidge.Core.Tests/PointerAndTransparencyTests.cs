using System.Runtime.InteropServices;
using Mapsui;
using TileRidge.Geo;
using TileRidge.Gl;
using TileRidge.Scene;
using Xunit;

namespace TileRidge.Tests;

/// <summary>
/// What an application embedding the map needs: to know what is under the pointer, and to draw
/// something you can see through.
/// </summary>
public class PointerAndTransparencyTests
{
    private static MPoint M(double lon, double lat) => GeoJson.ToMercator(lon, lat);

    // ---- the layout every backend reads as a flat run of bytes --------------

    [Fact]
    public void An_instance_is_nine_floats_and_a_draw_record_is_four_words()
    {
        // tileridge-webgl.js reads both of these by hand, with the strides written in as
        // constants. If either struct changes size and the JS does not, the browser draws the
        // scene from the wrong offsets - silently, because nothing throws.
        Assert.Equal(36, Marshal.SizeOf<SceneInstance>());
        Assert.Equal(16, Marshal.SizeOf<SceneDrawRecord>());
    }

    [Fact]
    public void An_instance_nobody_said_anything_about_is_solid()
    {
        // A zero alpha would have made every building, car and pin in the library invisible.
        Assert.Equal(1f, new SceneInstance().Alpha);
        Assert.Equal(1f, new SceneInstance { Red = 1f }.Alpha);
    }

    [Fact]
    public void A_draw_record_is_opaque_unless_it_says_otherwise()
    {
        Assert.False(new SceneDrawRecord(1, 2, 3).Translucent);
        Assert.True(new SceneDrawRecord(1, 2, 3, Translucent: true).Translucent);
    }

    // ---- hit testing --------------------------------------------------------

    private static MapShape Ring(ShapeColour? fill, ShapeColour? stroke = null) => new()
    {
        Id = "ring",
        Kind = ShapeKind.Polygon,
        Fill = fill,
        Stroke = stroke,
        Points = [M(-79.390, 43.640), M(-79.385, 43.640), M(-79.385, 43.643), M(-79.390, 43.643)],
    };

    [Fact]
    public void A_filled_ring_is_hit_inside_it_and_not_outside()
    {
        var ring = Ring(new ShapeColour(0, 0.4f, 1f, 0.4f));
        Assert.True(ShapeHitTest.Hits(ring, M(-79.3875, 43.6415), 0));
        Assert.False(ShapeHitTest.Hits(ring, M(-79.400, 43.6415), 0));
    }

    [Fact]
    public void An_unfilled_ring_is_hit_on_its_edge_and_not_in_its_middle()
    {
        var ring = Ring(fill: null, stroke: new ShapeColour(1, 0, 0));
        // A tolerance of a few metres' worth of map units, as a pointer would give.
        var tolerance = 8.0;
        Assert.False(ShapeHitTest.Hits(ring, M(-79.3875, 43.6415), tolerance));
        Assert.True(ShapeHitTest.Hits(ring, M(-79.390, 43.6415), tolerance));
    }

    [Fact]
    public void A_hole_is_not_part_of_the_shape()
    {
        var ring = Ring(new ShapeColour(0, 0.4f, 1f));
        var holed = new MapShape
        {
            Kind = ShapeKind.Polygon,
            Fill = ring.Fill,
            Points = ring.Points,
            Holes = [[M(-79.3885, 43.6412), M(-79.3865, 43.6412), M(-79.3865, 43.6422), M(-79.3885, 43.6422)]],
        };
        Assert.True(ShapeHitTest.Hits(ring, M(-79.3875, 43.6417), 0));
        Assert.False(ShapeHitTest.Hits(holed, M(-79.3875, 43.6417), 0));
    }

    [Fact]
    public void A_circle_is_tested_against_its_radius_not_against_the_polygon_drawn_for_it()
    {
        var circle = new MapShape
        {
            Kind = ShapeKind.Circle,
            RadiusMetres = 100,
            Fill = new ShapeColour(1, 1, 0, 0.3f),
            Points = [M(0, 0)],
        };
        // At the equator a map unit is a metre, so these are 90 m and 110 m from the centre.
        Assert.True(ShapeHitTest.Hits(circle, new MPoint(90, 0), 0));
        Assert.False(ShapeHitTest.Hits(circle, new MPoint(110, 0), 0));
    }

    [Fact]
    public void The_shape_on_top_is_the_one_that_is_hit()
    {
        var under = Ring(new ShapeColour(1, 0, 0));
        var over = new MapShape
        {
            Id = "over",
            Kind = ShapeKind.Polygon,
            Fill = new ShapeColour(0, 1, 0, 0.5f),
            Points = under.Points,
        };
        var hit = ShapeHitTest.At([under, over], M(-79.3875, 43.6415), 0);
        Assert.Equal("over", hit?.Id);
        Assert.Equal(2, ShapeHitTest.AllAt([under, over], M(-79.3875, 43.6415), 0).Count);
    }

    [Fact]
    public void Nothing_is_hit_where_there_is_nothing()
    {
        Assert.Null(ShapeHitTest.At([Ring(new ShapeColour(1, 0, 0))], M(10, 10), 0));
        Assert.Empty(ShapeHitTest.AllAt([], M(0, 0), 5));
    }

    [Fact]
    public void A_line_is_hit_near_it_and_missed_away_from_it()
    {
        var line = new MapShape
        {
            Kind = ShapeKind.Polyline,
            Stroke = new ShapeColour(1, 1, 1),
            StrokeWidthMetres = 10,
            Points = [new MPoint(0, 0), new MPoint(1000, 0)],
        };
        Assert.True(ShapeHitTest.Hits(line, new MPoint(500, 3), 0));
        Assert.False(ShapeHitTest.Hits(line, new MPoint(500, 60), 0));
        // Past the end is past the end, not "near the infinite line".
        Assert.False(ShapeHitTest.Hits(line, new MPoint(1200, 0), 0));
    }

    // ---- the pointer event --------------------------------------------------

    [Fact]
    public void A_pointer_event_works_its_hit_tests_out_only_when_they_are_read()
    {
        var shapeAsked = 0;
        var markerAsked = 0;
        var args = new MapPointerEventArgs(
            10, 20, M(0, 0), MapPointerButton.Right, 1, MapModifierKeys.Shift,
            shape: () => { shapeAsked++; return null; },
            marker: () => { markerAsked++; return null; });

        Assert.Equal(0, shapeAsked);
        Assert.Equal(0, markerAsked);
        _ = args.Shape; _ = args.Shape;
        _ = args.Marker; _ = args.Marker;
        Assert.Equal(1, shapeAsked);      // asked once, then remembered
        Assert.Equal(1, markerAsked);
    }

    [Fact]
    public void A_pointer_event_reports_where_it_is_in_degrees()
    {
        var args = new MapPointerEventArgs(0, 0, M(-79.3832, 43.6426),
                                           MapPointerButton.Left, 2, MapModifierKeys.None);
        var (lon, lat) = args.GroundLonLat!.Value;
        Assert.Equal(-79.3832, lon, 6);
        Assert.Equal(43.6426, lat, 6);
        Assert.Equal(2, args.ClickCount);

        var offMap = new MapPointerEventArgs(0, 0, null, MapPointerButton.None, 0, MapModifierKeys.None);
        Assert.Null(offMap.GroundLonLat);
    }

    [Fact]
    public void An_engine_with_no_shapes_finds_nothing_under_the_pointer()
    {
        using var engine = new TileRidgeEngine();
        engine.Camera.Width = 800;
        engine.Camera.Height = 600;
        Assert.Null(engine.ShapeAt(400, 300));
        Assert.Empty(engine.ShapesAt(400, 300));
    }

    [Fact]
    public void A_click_reaches_the_application_and_can_be_taken_from_the_map()
    {
        using var engine = new TileRidgeEngine();
        engine.Camera.Width = 800;
        engine.Camera.Height = 600;
        engine.Camera.Resolution = 10;

        MapPointerEventArgs? seen = null;
        engine.Clicked += a => { seen = a; a.Handled = true; };
        MapPointerEventArgs? doubled = null;
        engine.DoubleClicked += a => doubled = a;

        var single = engine.RaiseClick(100, 200, MapPointerButton.Right, 1, MapModifierKeys.Control);
        Assert.Same(seen, single);
        Assert.True(single.Handled);
        Assert.Equal(MapPointerButton.Right, single.Button);
        Assert.Equal(MapModifierKeys.Control, single.Modifiers);
        Assert.Null(doubled);

        var twice = engine.RaiseClick(100, 200, MapPointerButton.Left, 2);
        Assert.Same(doubled, twice);
        Assert.False(twice.Handled);          // a different event, and nobody took this one
    }

    [Fact]
    public void A_move_costs_nothing_when_nobody_is_listening()
    {
        using var engine = new TileRidgeEngine();
        engine.Camera.Width = 800;
        engine.Camera.Height = 600;
        Assert.Null(engine.RaisePointerMoved(10, 10));
        Assert.Null(engine.RaisePointerPressed(10, 10, MapPointerButton.Left));
        Assert.Null(engine.RaisePointerReleased(10, 10, MapPointerButton.Left));

        var moves = 0;
        engine.PointerMoved += _ => moves++;
        Assert.NotNull(engine.RaisePointerMoved(10, 10));
        Assert.Equal(1, moves);
    }
}
