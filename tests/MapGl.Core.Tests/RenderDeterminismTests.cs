using Xunit;
using Mapsui;
using MapGl.Scene;
using MapGl.Tiles;
using MapGl.Render;

namespace MapGl.Core.Tests;

/// <summary>
/// The conditions an offscreen recorder waits on before it keeps a frame.
///
/// A video renderer draws each frame once and keeps it for ever, so anything that reports "not
/// finished yet" when it is in fact finished costs the whole of the renderer's patience on every
/// frame and then has the frame recorded mid-stream anyway. Interactively the same report costs
/// one more redraw and nobody notices, which is why these went unseen.
/// </summary>
public class RenderDeterminismTests
{
    [Fact]
    public void An_empty_shape_layer_has_nothing_left_to_resolve()
    {
        var layer = new ShapeLayer();

        // Nothing has been drawn, so nothing is waiting on elevation. This used to read false
        // for ever: the flag is only set inside the rebuild, and the engine skips the rebuild
        // when there is nothing to draw. Every render of a view with no path file waited out
        // its whole settle budget on every single frame, and then drew the frame anyway.
        Assert.True(layer.GroundFullyResolved, "an empty shape layer reported unresolved ground");
        Assert.True(layer.GroundResolved);
    }

    [Fact]
    public void A_shape_added_to_an_empty_layer_is_unresolved_until_it_is_draped()
    {
        var layer = new ShapeLayer();
        Assert.True(layer.GroundFullyResolved);

        layer.Add(new MapShape
        {
            Kind = ShapeKind.Polyline,
            Points = [new MPoint(0, 6_000_000), new MPoint(1000, 6_001_000)],
            Stroke = new ShapeColour(1f, 0f, 0f),
        });

        // The exemption is for an empty layer only. One line with no elevation under it has to
        // go on reporting unresolved, or the recorder stops waiting for the thing it exists to
        // wait for.
        Assert.False(layer.GroundFullyResolved,
            "a drawn line with no elevation under it reported its ground resolved");

        // Draped against ground that is there: now it is resolved.
        layer.Rebuild(resolution: 10, sampleGroundMetres: (_, _) => 120f, terrainStepUnits: 100);
        Assert.True(layer.GroundFullyResolved, "a fully draped line still reported unresolved");
    }

    [Fact]
    public void A_line_over_missing_elevation_stays_unresolved()
    {
        var layer = new ShapeLayer();
        layer.Add(new MapShape
        {
            Kind = ShapeKind.Polyline,
            Points = [new MPoint(0, 6_000_000), new MPoint(1000, 6_001_000)],
            Stroke = new ShapeColour(1f, 0f, 0f),
        });

        layer.Rebuild(resolution: 10, sampleGroundMetres: (_, _) => null, terrainStepUnits: 100);
        Assert.False(layer.GroundFullyResolved,
            "a line draped on elevation that never arrived reported its ground resolved");
    }
}

/// <summary>
/// One basemap list, shared by every host.
///
/// It used to be written out separately in the Avalonia panel, the WPF window, both web heads
/// and the video renderer, and they had already drifted: five basemaps on the web, seven on the
/// desktop, and five more under different names in the renderer. The shading strength travels
/// with the basemap and the renderer's copy carried none of it.
/// </summary>
public class BasemapCatalogTests
{
    [Fact]
    public void Every_entry_has_a_key_a_label_and_an_attribution()
    {
        Assert.NotEmpty(BasemapCatalog.All);
        foreach (var choice in BasemapCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(choice.Key), "a basemap has no key");
            Assert.False(string.IsNullOrWhiteSpace(choice.Label), $"{choice.Key} has no label");
            Assert.False(string.IsNullOrWhiteSpace(choice.Attribution), $"{choice.Key} has no attribution");
            Assert.InRange(choice.Shade, 0, 1);
        }
    }

    [Fact]
    public void Keys_are_unique_and_findable_whatever_the_case()
    {
        var keys = BasemapCatalog.All.Select(c => c.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var key in keys)
        {
            Assert.NotNull(BasemapCatalog.Find(key));
            Assert.NotNull(BasemapCatalog.Find(key.ToUpperInvariant()));
        }
        Assert.Null(BasemapCatalog.Find("no-such-basemap"));
    }

    [Fact]
    public void The_esri_services_are_the_ones_not_cached_to_disk()
    {
        // Their terms of use reserve caching. This used to be a separate judgement in each of
        // the five copies of the list. All five had it right; one place to get it right is
        // still better than five places to get it wrong later.
        foreach (var choice in BasemapCatalog.All)
            Assert.Equal(!choice.Key.StartsWith("esri", StringComparison.Ordinal), choice.DiskCacheAllowed);
    }

    [Fact]
    public void Photography_is_not_shaded_and_flat_cartography_is()
    {
        // Aerial imagery already carries the sun's own shadows: shading it again double-darkens
        // every slope. The flat-coloured basemaps carry no lighting at all.
        Assert.Equal(0.0, BasemapCatalog.Find("sentinel")!.Value.Shade);
        Assert.Equal(0.0, BasemapCatalog.Find("usgs")!.Value.Shade);
        Assert.Equal(0.0, BasemapCatalog.Find("esri")!.Value.Shade);
        Assert.True(BasemapCatalog.Find("osm")!.Value.Shade > 0.5);
        Assert.True(BasemapCatalog.Find("topo")!.Value.Shade > 0.5);
        Assert.True(BasemapCatalog.Find("canada")!.Value.Shade > 0.0);
    }
}

/// <summary>
/// The bearing the video renderer draws each frame at.
///
/// A function of the frame number and nothing else. Anything that reads the previous frame's
/// bearing makes the spin compound, which looks like an accelerating camera in the video and
/// means no two renders of the same command agree.
/// </summary>
public class FlightBearingTests
{
    [Fact]
    public void Spin_is_a_steady_rate_not_an_accelerating_one()
    {
        const double rate = 10, frameSeconds = 1.0 / 30;

        var previous = MapGl.Render.FlightBearing.At(0, 0, rate, frameSeconds);
        var firstStep = MapGl.Render.FlightBearing.At(1, 0, rate, frameSeconds) - previous;

        // Every step the same size. Added to the camera's own bearing instead, frame n lands at
        // the sum of every step before it, so the gaps grow by one step each frame.
        for (var frame = 1; frame < 90; frame++)
        {
            var here = MapGl.Render.FlightBearing.At(frame, 0, rate, frameSeconds);
            Assert.Equal(firstStep, here - previous, 9);
            previous = here;
        }

        // 90 frames at 30 fps is 3 seconds, so 30 degrees at 10 a second.
        Assert.Equal(30.0, MapGl.Render.FlightBearing.At(90, 0, rate, frameSeconds), 9);
    }

    [Fact]
    public void The_same_frame_always_gives_the_same_bearing()
    {
        // What a second pass over the same flight depends on: nothing carried over from the first.
        foreach (var frame in new[] { 0, 1, 17, 200 })
            Assert.Equal(MapGl.Render.FlightBearing.At(frame, 25, 12, 1 / 24.0),
                         MapGl.Render.FlightBearing.At(frame, 25, 12, 1 / 24.0), 12);
    }

    [Fact]
    public void A_frame_with_no_spin_faces_exactly_where_it_was_told_to()
    {
        // --bearing used to be read only inside the path branch, so a view aimed with --at and
        // --bearing faced north regardless.
        Assert.Equal(20.0, MapGl.Render.FlightBearing.At(0, 20, 0, 1 / 30.0), 9);
        Assert.Equal(20.0, MapGl.Render.FlightBearing.At(450, 20, 0, 1 / 30.0), 9);
    }

    [Theory]
    [InlineData(10.0)]
    [InlineData(-10.0)]
    public void A_bearing_always_comes_back_inside_a_turn(double rate)
    {
        for (var frame = 0; frame < 2000; frame += 7)
        {
            var bearing = MapGl.Render.FlightBearing.At(frame, 350, rate, 1 / 30.0);
            Assert.InRange(bearing, 0, 360);
        }
    }
}

/// <summary>
/// A tour of several lines, flown with a cut between each.
///
/// The temptation is to join the lines end to end into one path, which is wrong twice over: the
/// camera then spends most of the video crossing the empty space between the places, and the
/// heading near each join is taken from that crossing rather than from either place.
/// </summary>
public class CameraTourTests
{
    private static MapShape Line(params (double X, double Y)[] points) => new()
    {
        Kind = ShapeKind.Polyline,
        Points = points.Select(p => new MPoint(p.X, p.Y)).ToList(),
    };

    private static MapShape Pin(double x, double y) => new()
    {
        Kind = ShapeKind.Point,
        Points = [new MPoint(x, y)],
    };

    // Two legs a thousand kilometres apart, both running due north. Anything that reads the
    // heading across the gap reads roughly due east instead, because that is where the next leg
    // lies.
    private static readonly MapShape NorthHere = Line((0, 0), (0, 1000));
    private static readonly MapShape NorthFarEast = Line((1_000_000, 0), (1_000_000, 1000));

    [Fact]
    public void A_single_line_is_flown_exactly_as_it_was_before()
    {
        var shapes = new[] { Line((0, 0), (500, 700), (900, 300), (1500, 1500)) };
        var path = CameraPath.FromShapes(shapes);
        var tour = CameraTour.Longest(shapes);

        Assert.NotNull(path);
        Assert.NotNull(tour);
        Assert.Equal(1, tour.LegCount);
        Assert.Equal(path.Length, tour.Length);
        Assert.Equal(path.PointCount, tour.PointCount);

        // Identical frame for frame: the tour of one leg must not be a new flight.
        for (var i = 0; i <= 10; i++)
        {
            var t = i / 10.0;
            var (wasPosition, wasBearing) = path.At(t);
            var (nowPosition, nowBearing) = tour.At(t);
            Assert.Equal(wasPosition.X, nowPosition.X);
            Assert.Equal(wasPosition.Y, nowPosition.Y);
            Assert.Equal(wasBearing, nowBearing);
        }
    }

    [Fact]
    public void No_heading_is_taken_across_a_cut()
    {
        var tour = CameraTour.AllLines([NorthHere, NorthFarEast]);
        Assert.NotNull(tour);
        Assert.Equal(2, tour.LegCount);

        // Either side of the cut the camera still faces the way its own leg runs.
        foreach (var t in new[] { 0.0, 0.25, 0.49, 0.51, 0.75, 1.0 })
        {
            var bearing = tour.At(t).BearingDegrees;
            var offNorth = Math.Min(bearing, 360 - bearing);
            Assert.True(offNorth < 1,
                $"at {t:F2} the camera faced {bearing:F1} degrees, not north along its own leg");
        }

        // And this is what joining the lines into one path would have done instead: near the
        // join the heading swings to the crossing, which is due east.
        var joined = new CameraPath([
            new MPoint(0, 0), new MPoint(0, 1000),
            new MPoint(1_000_000, 0), new MPoint(1_000_000, 1000)]);
        Assert.True(Math.Abs(joined.At(0.5).BearingDegrees - 90) < 1,
            "the naive joined path did not read east across the gap, so this test proves nothing");
    }

    [Fact]
    public void Every_leg_gets_the_same_share_of_the_running_time()
    {
        // A short leg and one a hundred times longer. By distance the short one would be over
        // in a blink; each place is meant to be on screen as long as the next.
        var tour = CameraTour.AllLines([Line((0, 0), (0, 100)), Line((1_000_000, 0), (1_000_000, 10_000))]);
        Assert.NotNull(tour);

        // Halfway through the video is the start of the second leg, wherever that is.
        Assert.Equal(1_000_000, tour.At(0.5).Position.X);
        Assert.Equal(0, tour.At(0.5).Position.Y, 6);

        // A quarter of the way through is halfway along the first.
        Assert.Equal(0, tour.At(0.25).Position.X);
        Assert.Equal(50, tour.At(0.25).Position.Y, 6);

        // The end is the end of the last leg, not an index past the array.
        Assert.Equal(10_000, tour.At(1.0).Position.Y, 6);
    }

    [Fact]
    public void Markers_alongside_the_lines_are_not_flown()
    {
        // A tour file carries a pin per place as well as a line per place. A pin has no length
        // and must not become a leg, or the camera stops dead on it for a whole leg's worth of
        // video.
        var tour = CameraTour.AllLines([Pin(0, 0), NorthHere, Pin(1_000_000, 0), NorthFarEast]);
        Assert.NotNull(tour);
        Assert.Equal(2, tour.LegCount);
    }

    [Fact]
    public void A_file_of_nothing_but_pins_cannot_be_flown()
    {
        Assert.Null(CameraTour.AllLines([Pin(0, 0), Pin(1000, 1000)]));
    }
}
