using System.Text.Json;
using Xunit;
using TileRidge.Camera;
using TileRidge.Geo;
using Mapsui;
using TileRidge.Scene;
using TileRidge.Tiles;
using TileRidge.Render;

namespace TileRidge.Core.Tests;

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

        var previous = TileRidge.Render.FlightBearing.At(0, 0, rate, frameSeconds);
        var firstStep = TileRidge.Render.FlightBearing.At(1, 0, rate, frameSeconds) - previous;

        // Every step the same size. Added to the camera's own bearing instead, frame n lands at
        // the sum of every step before it, so the gaps grow by one step each frame.
        for (var frame = 1; frame < 90; frame++)
        {
            var here = TileRidge.Render.FlightBearing.At(frame, 0, rate, frameSeconds);
            Assert.Equal(firstStep, here - previous, 9);
            previous = here;
        }

        // 90 frames at 30 fps is 3 seconds, so 30 degrees at 10 a second.
        Assert.Equal(30.0, TileRidge.Render.FlightBearing.At(90, 0, rate, frameSeconds), 9);
    }

    [Fact]
    public void The_same_frame_always_gives_the_same_bearing()
    {
        // What a second pass over the same flight depends on: nothing carried over from the first.
        foreach (var frame in new[] { 0, 1, 17, 200 })
            Assert.Equal(TileRidge.Render.FlightBearing.At(frame, 25, 12, 1 / 24.0),
                         TileRidge.Render.FlightBearing.At(frame, 25, 12, 1 / 24.0), 12);
    }

    [Fact]
    public void A_frame_with_no_spin_faces_exactly_where_it_was_told_to()
    {
        // --bearing used to be read only inside the path branch, so a view aimed with --at and
        // --bearing faced north regardless.
        Assert.Equal(20.0, TileRidge.Render.FlightBearing.At(0, 20, 0, 1 / 30.0), 9);
        Assert.Equal(20.0, TileRidge.Render.FlightBearing.At(450, 20, 0, 1 / 30.0), 9);
    }

    [Theory]
    [InlineData(10.0)]
    [InlineData(-10.0)]
    public void A_bearing_always_comes_back_inside_a_turn(double rate)
    {
        for (var frame = 0; frame < 2000; frame += 7)
        {
            var bearing = TileRidge.Render.FlightBearing.At(frame, 350, rate, 1 / 30.0);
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

/// <summary>
/// What a tour file's own camera directions do.
///
/// Every shape here is built the way a loaded file builds one — properties as JsonElement boxed
/// into object — so these go through the same parsing a GeoJSON file does rather than past it.
/// </summary>
public class TourDirectionsTests
{
    private static MapShape Line(string? json, params (double X, double Y)[] points) => new()
    {
        Kind = ShapeKind.Polyline,
        Points = points.Select(p => new MPoint(p.X, p.Y)).ToList(),
        Properties = Properties(json),
    };

    private static MapShape Pin(double x, double y, string? json) => new()
    {
        Kind = ShapeKind.Point,
        Points = [new MPoint(x, y)],
        Properties = Properties(json),
    };

    private static IReadOnlyDictionary<string, object?>? Properties(string? json)
    {
        if (json is null) return null;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
    }

    // Two short legs a long way apart, so a heading taken across the gap would read due east.
    private static MapShape West(string? json) => Line(json, (0, 0), (0, 1000));
    private static MapShape East(string? json) => Line(json, (1_000_000, 0), (1_000_000, 1000));

    [Fact]
    public void A_legs_own_length_makes_the_tour_as_long_as_they_add_up_to()
    {
        var tour = CameraTour.AllLines(
            [West("""{"seconds": 3}"""), East("""{"seconds": 9}""")], secondsWanted: 60);

        Assert.NotNull(tour);
        Assert.Equal(12, tour.TotalSeconds, 6);
        Assert.Equal(3, tour.Legs[0].Seconds, 6);
        Assert.Equal(9, tour.Legs[1].Seconds, 6);
    }

    [Fact]
    public void What_is_left_of_the_running_time_is_split_among_the_legs_that_named_none()
    {
        var tour = CameraTour.AllLines(
            [West("""{"seconds": 4}"""), East(null), East(null)], secondsWanted: 10);

        Assert.NotNull(tour);
        Assert.Equal(10, tour.TotalSeconds, 6);
        Assert.Equal(4, tour.Legs[0].Seconds, 6);
        Assert.Equal(3, tour.Legs[1].Seconds, 6);
        Assert.Equal(3, tour.Legs[2].Seconds, 6);
    }

    [Fact]
    public void A_file_that_leaves_no_time_for_its_other_legs_is_refused()
    {
        // Rather than silently giving them nothing, or quietly making the video longer than the
        // command asked for: both of those look like the file working.
        var thrown = Assert.Throws<ArgumentException>(() => CameraTour.AllLines(
            [West("""{"seconds": 30}"""), East(null)], secondsWanted: 10));
        Assert.Contains("30.0s", thrown.Message);
    }

    [Fact]
    public void Pitch_is_eased_from_one_end_of_a_leg_to_the_other()
    {
        var tour = CameraTour.AllLines([West("""{"pitch": 20, "pitchTo": 70}""")]);
        Assert.NotNull(tour);

        Assert.Equal(20, tour.StateAt(0).PitchDegrees!.Value, 6);
        Assert.Equal(45, tour.StateAt(0.5).PitchDegrees!.Value, 6);
        Assert.Equal(70, tour.StateAt(1).PitchDegrees!.Value, 6);
    }

    [Fact]
    public void A_leg_that_asks_for_nothing_leaves_the_camera_alone()
    {
        // Null rather than a number: a leg with no directions must not quietly re-assert the
        // command line's own tilt and scale every frame, because that is how a flag that is
        // meant to be a default turns into one that cannot be overridden.
        var tour = CameraTour.AllLines([West(null)], defaultPitch: 55, defaultResolutionUnits: 6);
        Assert.NotNull(tour);
        Assert.Null(tour.StateAt(0.5).PitchDegrees);
        Assert.Null(tour.StateAt(0.5).ResolutionUnits);
    }

    [Fact]
    public void The_ground_scale_is_held_in_real_metres_however_far_north_the_leg_is()
    {
        // The whole reason the file speaks in metres rather than in the units the camera holds.
        // A Mercator unit is a real metre at the equator and half of one at sixty degrees north,
        // so the same number would frame the two at scales a factor of two apart.
        const double sixtyNorth = 8_399_737.9;
        var equator = CameraTour.AllLines([Line("""{"metresPerPixel": 10}""", (0, 0), (0, 1000))]);
        var northern = CameraTour.AllLines(
            [Line("""{"metresPerPixel": 10}""", (0, sixtyNorth), (0, sixtyNorth + 1000))]);

        Assert.NotNull(equator);
        Assert.NotNull(northern);
        Assert.Equal(10, equator.StateAt(0).ResolutionUnits!.Value, 2);
        Assert.Equal(20, northern.StateAt(0).ResolutionUnits!.Value, 1);
    }

    [Fact]
    public void A_spin_is_counted_from_its_own_legs_start_rather_than_the_videos()
    {
        // Otherwise the second place in a tour opens already turned by however much the first
        // one spun, which is both wrong and impossible to write a file against.
        var tour = CameraTour.AllLines(
            [West("""{"seconds": 4, "spin": 45, "bearing": 0}"""),
             East("""{"seconds": 4, "spin": 45, "bearing": 0}""")]);
        Assert.NotNull(tour);
        Assert.Equal(8, tour.TotalSeconds, 6);

        // Half way through the first leg: two seconds of turning.
        Assert.Equal(90, tour.StateAt(0.25).BearingDegrees, 3);
        // The same point of the second leg reads the same, not 90 degrees further on.
        Assert.Equal(90, tour.StateAt(0.75).BearingDegrees, 3);
    }

    [Fact]
    public void A_pin_that_carries_directions_holds_over_one_spot()
    {
        var tour = CameraTour.AllLines(
            [West(null), Pin(500_000, 250_000, """{"spin": 90, "bearing": 10}""")]);

        Assert.NotNull(tour);
        Assert.Equal(2, tour.LegCount);

        // The holding leg is the second half of the tour, and it does not move.
        var early = tour.StateAt(0.6);
        var late = tour.StateAt(0.9);
        Assert.Equal(500_000, early.Position.X, 6);
        Assert.Equal(250_000, early.Position.Y, 6);
        Assert.Equal(early.Position.X, late.Position.X, 6);
        Assert.Equal(early.Position.Y, late.Position.Y, 6);
        // It turns, which is the whole point of holding.
        Assert.NotEqual(early.BearingDegrees, late.BearingDegrees, 3);
    }

    [Fact]
    public void A_view_recorded_in_a_window_is_the_view_the_renderer_flies()
    {
        // The window writes the leg and the renderer reads it. These are two sets of property
        // names in two assemblies, and nothing but this stops them drifting apart: a renamed key
        // on one side is not a compile error, it is a leg that silently ignores half of what it
        // was told.
        var camera = new MapCamera
        {
            Width = 1280, Height = 720,
            CenterX = 1_234_567, CenterY = 6_300_000,      // Mercator units, about 49 degrees north
            Bearing = 213.4, Pitch = 57.5, Resolution = 2.4,
        };

        var recorded = TourRecorder.Leg("Somewhere", camera, seconds: 9, title: "Somewhere",
                                        spinDegreesPerSecond: 12);
        // Through the file format and back, exactly as the renderer gets it.
        var roundTripped = ShapeFile.Read(ShapeFile.Write([recorded], ShapeFormat.GeoJson));
        var shape = Assert.Single(roundTripped);

        var tour = CameraTour.AllLines([shape], secondsWanted: 9);
        Assert.NotNull(tour);
        Assert.Equal(1, tour.LegCount);
        Assert.Equal(9, tour.TotalSeconds, 3);

        var state = tour.StateAt(0);
        Assert.Equal(camera.CenterX, state.Position.X, 3);
        Assert.Equal(camera.CenterY, state.Position.Y, 3);
        Assert.Equal(213.4, state.BearingDegrees, 1);
        Assert.Equal(57.5, state.PitchDegrees!.Value, 1);
        Assert.Equal("Somewhere", state.Title);

        // The scale is recorded in real metres and converted back at the leg's own latitude, so
        // what the renderer sets on its camera is what the window had on its own.
        Assert.Equal(camera.Resolution, state.ResolutionUnits!.Value, 3);

        // And the spin turns it: twelve degrees a second for three seconds is thirty-six.
        Assert.Equal(213.4 + 36, tour.StateAt(3.0 / 9).BearingDegrees, 1);
    }

    [Fact]
    public void Each_legs_frames_belong_to_that_leg_and_to_no_other()
    {
        var tour = CameraTour.AllLines(
            [West("""{"seconds": 2}"""), East("""{"seconds": 2}"""), West("""{"seconds": 2}""")], secondsWanted: 6);
        Assert.NotNull(tour);
        const int frames = 24;

        var seen = new HashSet<int>();
        for (var leg = 0; leg < tour.LegCount; leg++)
        {
            var (first, last) = tour.FrameRangeOf(leg, frames);
            Assert.True(first <= last, $"leg {leg} has no frames");
            for (var f = first; f <= last; f++)
            {
                // Every frame the range claims really is drawn over that leg, which is what
                // makes rendering one leg of a tour the same pictures as rendering all of it.
                var state = tour.StateAt(f / (double)(frames - 1));
                Assert.Equal(leg, state.LegIndex);
                Assert.True(seen.Add(f), $"frame {f} was claimed by two legs");
            }
        }
        // Three equal legs of a 24-frame flight: 8 frames each, none left over.
        Assert.Equal(frames, seen.Count);
    }

    [Fact]
    public void Walking_a_leg_from_end_to_end_never_steps_into_the_next_one()
    {
        // The end of a leg is the next leg's beginning. Anything that measures a leg by walking
        // it from 0 to 1 would take its last reading from the place after it, a continent away.
        // That one sample put the whole Vancouver leg of the Canada tour at the height of Mount
        // Robson, and its frames came out empty.
        var tour = CameraTour.AllLines(
            [West("""{"seconds": 4}"""), East("""{"seconds": 4}""")], secondsWanted: 8);
        Assert.NotNull(tour);

        foreach (var u in new[] { 0.0, 0.5, 0.999, 1.0 })
        {
            Assert.Equal(0, tour.StateAt(tour.FractionOf(0, u)).LegIndex);
            Assert.Equal(1, tour.StateAt(tour.FractionOf(1, u)).LegIndex);
        }

        // And the far end of the first leg really is its far end, not merely inside it.
        var far = tour.StateAt(tour.FractionOf(0, 1.0)).Position;
        var end = tour.Legs[0].Path!.At(1).Position;
        Assert.Equal(end.X, far.X, 3);
        Assert.Equal(end.Y, far.Y, 3);
    }

    [Fact]
    public void A_pin_that_says_nothing_about_the_camera_is_still_only_a_pin()
    {
        // A title is not a camera direction. Pins drawn in a map editor carry one as a matter of
        // course, so counting it would turn a file of labelled pins beside one line into a tour
        // in which most of the legs stare due north from wherever the camera was last left.
        foreach (var properties in new[]
                 { """{"name": "Here"}""", """{"title": "Here"}""",
                   """{"title": "Here", "titleSeconds": 2, "seconds": 4}""" })
        {
            var tour = CameraTour.AllLines([West(null), Pin(500_000, 250_000, properties)]);
            Assert.NotNull(tour);
            Assert.Equal(1, tour.LegCount);
        }
    }

    [Fact]
    public void A_title_fades_in_and_out_inside_the_time_it_was_given()
    {
        Assert.Equal(0, CameraTour.TitleOpacity(0, 4), 6);
        Assert.Equal(1, CameraTour.TitleOpacity(2, 4), 6);
        Assert.Equal(0, CameraTour.TitleOpacity(4, 4), 6);
        Assert.InRange(CameraTour.TitleOpacity(0.2, 4), 0.05, 0.95);
        Assert.InRange(CameraTour.TitleOpacity(3.8, 4), 0.05, 0.95);
        // And is simply absent once its time is up, rather than reappearing.
        Assert.Equal(0, CameraTour.TitleOpacity(9, 4), 6);
    }

    [Fact]
    public void A_title_never_outlives_the_leg_it_belongs_to()
    {
        // Asked to stay for longer than the leg lasts, it would otherwise be cut off mid-word
        // by the jump to the next place.
        var tour = CameraTour.AllLines(
            [West("""{"seconds": 2, "title": "Here", "titleSeconds": 30}"""), East(null)],
            secondsWanted: 6);

        Assert.NotNull(tour);
        var atTheCut = tour.StateAt(2.0 / tour.TotalSeconds - 1e-9);
        Assert.Equal("Here", atTheCut.Title);
        Assert.Equal(0, atTheCut.TitleOpacity, 2);
    }

    [Fact]
    public void Easing_changes_the_pace_without_changing_where_the_leg_starts_or_ends()
    {
        var steady = CameraTour.AllLines([West("""{"ease": "linear"}""")]);
        var eased = CameraTour.AllLines([West("""{"ease": "in-out"}""")]);
        Assert.NotNull(steady);
        Assert.NotNull(eased);

        foreach (var end in new[] { 0.0, 1.0 })
            Assert.Equal(steady.StateAt(end).Position.Y, eased.StateAt(end).Position.Y, 6);

        // Away from the ends it is behind, then ahead: it starts from rest and comes to rest.
        Assert.True(eased.StateAt(0.25).Position.Y < steady.StateAt(0.25).Position.Y);
        Assert.True(eased.StateAt(0.75).Position.Y > steady.StateAt(0.75).Position.Y);
        // And the middle is where it always was.
        Assert.Equal(steady.StateAt(0.5).Position.Y, eased.StateAt(0.5).Position.Y, 6);
    }

    [Fact]
    public void A_key_is_matched_whatever_its_punctuation_or_spelling_of_metre()
    {
        var tour = CameraTour.AllLines(
            [West("""{"Title-Seconds": 2, "title": "Here", "meters_per_pixel": 25, "PitchTo": 30}""")]);

        Assert.NotNull(tour);
        var state = tour.StateAt(0.5);
        Assert.Equal("Here", state.Title);
        Assert.Equal(25, state.ResolutionUnits!.Value, 1);
        Assert.NotNull(state.PitchDegrees);
    }

    [Fact]
    public void A_direction_that_makes_no_sense_is_refused_rather_than_ignored()
    {
        Assert.Throws<ArgumentException>(() => CameraTour.AllLines([West("""{"ease": "sideways"}""")]));
        Assert.Throws<ArgumentException>(() => CameraTour.AllLines([West("""{"seconds": -4}""")]));
        Assert.Throws<ArgumentException>(() => CameraTour.AllLines([West("""{"metresPerPixel": 0}""")]));
    }
}

/// <summary>What the lettering does to a finished frame.</summary>
public class TitleOverlayTests
{
    private static byte[] Frame(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++)
        {
            rgba[i * 4] = 40; rgba[i * 4 + 1] = 90; rgba[i * 4 + 2] = 60; rgba[i * 4 + 3] = 255;
        }
        return rgba;
    }

    private static int Changed(byte[] before, byte[] after)
    {
        var count = 0;
        for (var i = 0; i < before.Length; i += 4)
            if (before[i] != after[i] || before[i + 1] != after[i + 1] || before[i + 2] != after[i + 2])
                count++;
        return count;
    }

    [Fact]
    public void Lettering_marks_the_frame_and_leaves_every_pixel_opaque()
    {
        var frame = Frame(480, 270);
        var before = frame.ToArray();
        TitleOverlay.Draw(frame, 480, 270, "Toronto", 1.0);

        Assert.True(Changed(before, frame) > 500, "nothing was lettered");
        // A raw RGBA stream is handed to an encoder as opaque video. Lettering that left holes
        // in the alpha channel would show up only once it had been encoded.
        for (var i = 3; i < frame.Length; i += 4) Assert.Equal(255, frame[i]);
    }

    [Fact]
    public void Nothing_is_drawn_when_there_is_nothing_to_say_or_no_way_to_see_it()
    {
        foreach (var (text, opacity) in new (string?, double)[]
                 { (null, 1.0), ("", 1.0), ("   ", 1.0), ("Toronto", 0), ("Toronto", -1) })
        {
            var frame = Frame(320, 180);
            var before = frame.ToArray();
            TitleOverlay.Draw(frame, 320, 180, text, opacity);
            Assert.Equal(0, Changed(before, frame));
        }
    }

    [Fact]
    public void A_dissolve_mixes_the_two_pictures_and_keeps_the_frame_opaque()
    {
        var frame = Frame(64, 36);                       // (40, 90, 60)
        var over = Frame(64, 36);
        for (var i = 0; i < over.Length; i += 4) { over[i] = 240; over[i + 1] = 10; over[i + 2] = 200; }

        TitleOverlay.Dissolve(frame, over, 0.5);

        Assert.InRange(frame[0], 138, 142);              // half way between 40 and 240
        Assert.InRange(frame[1], 48, 52);
        Assert.InRange(frame[2], 128, 132);
        for (var i = 3; i < frame.Length; i += 4) Assert.Equal(255, frame[i]);
    }

    [Fact]
    public void A_dissolve_of_nothing_changes_nothing_and_of_everything_replaces_it()
    {
        var over = Frame(32, 18);
        for (var i = 0; i < over.Length; i += 4) { over[i] = 1; over[i + 1] = 2; over[i + 2] = 3; }

        var untouched = Frame(32, 18);
        var before = untouched.ToArray();
        TitleOverlay.Dissolve(untouched, over, 0);
        Assert.Equal(before, untouched);

        var replaced = Frame(32, 18);
        TitleOverlay.Dissolve(replaced, over, 1);
        Assert.Equal(over, replaced);

        // A frame of the wrong size is left alone rather than read past its end.
        var odd = Frame(32, 18);
        var oddBefore = odd.ToArray();
        TitleOverlay.Dissolve(odd, Frame(16, 9), 0.5);
        Assert.Equal(oddBefore, odd);
    }

    [Fact]
    public void Credits_are_written_small_and_fit_inside_a_narrow_frame()
    {
        const string line = "Source: Esri, Vantor, Earthstar Geographics, and the GIS User "
                          + "Community  |  Elevation: AWS Terrain Tiles  |  Buildings (c) "
                          + "OpenStreetMap contributors, OpenMapTiles, OpenFreeMap";
        var narrow = Frame(320, 180);
        var before = narrow.ToArray();
        TitleOverlay.DrawCredits(narrow, 320, 180, line);

        Assert.True(Changed(before, narrow) > 100, "nothing was written");
        // Nothing in the left or right margin, which is what running off the edge would look like.
        for (var y = 0; y < 180; y++)
        {
            Assert.Equal(before[(y * 320) * 4], narrow[(y * 320) * 4]);
            Assert.Equal(before[(y * 320 + 319) * 4], narrow[(y * 320 + 319) * 4]);
        }
        // And nothing in the top half: credits belong along the bottom.
        for (var i = 0; i < 320 * 90 * 4; i++) Assert.Equal(before[i], narrow[i]);
    }

    [Fact]
    public void A_fading_title_marks_fewer_pixels_than_a_solid_one()
    {
        var solid = Frame(480, 270);
        var faint = Frame(480, 270);
        var blank = solid.ToArray();
        TitleOverlay.Draw(solid, 480, 270, "Toronto", 1.0);
        TitleOverlay.Draw(faint, 480, 270, "Toronto", 0.15);

        // The same lettering either way, so the same pixels are touched; what differs is how far
        // each one moved from the picture underneath it.
        var solidDistance = 0L;
        var faintDistance = 0L;
        for (var i = 0; i < blank.Length; i += 4)
        {
            solidDistance += Math.Abs(solid[i] - blank[i]);
            faintDistance += Math.Abs(faint[i] - blank[i]);
        }
        Assert.True(faintDistance > 0, "a title at 0.15 was not drawn at all");
        Assert.True(faintDistance < solidDistance / 3,
            $"a title at 0.15 moved the picture {faintDistance} against {solidDistance} at full strength");
    }
}

/// <summary>
/// The line the camera flies along: above the ground, and smooth enough to look flown rather
/// than driven.
/// </summary>
public class AltitudeProfileTests
{
    private static MapShape Line(string? json, params (double X, double Y)[] points) => new()
    {
        Kind = ShapeKind.Polyline,
        Points = points.Select(p => new MPoint(p.X, p.Y)).ToList(),
        Properties = json is null ? null : JsonDocument.Parse(json).RootElement
            .EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone()),
    };

    [Fact]
    public void A_cone_dragged_along_the_ground_never_dips_below_it()
    {
        double[] ground = [0, 0, 100, 0, 0, 0, 0, 0];
        var cone = AltitudeProfile.Dilate(ground, 10);

        for (var i = 0; i < ground.Length; i++)
            Assert.True(cone[i] >= ground[i], $"the cone dipped below the ground at {i}");
        // It rises towards the peak and falls away from it at the stated gradient.
        Assert.Equal(80, cone[0], 6);
        Assert.Equal(90, cone[1], 6);
        Assert.Equal(100, cone[2], 6);
        Assert.Equal(90, cone[3], 6);
    }

    [Fact]
    public void Small_dips_are_flown_straight_over_rather_than_followed()
    {
        // The complaint this exists to answer: a camera on the ground goes up, down a little,
        // up again. A gradient of 1 in 10 cannot descend into a hollow 2 wide and 50 deep.
        double[] ground = [100, 100, 50, 100, 100, 100];
        var cone = AltitudeProfile.Dilate(ground, 10);

        Assert.All(cone, h => Assert.True(h >= 90, $"the line dropped to {h} into the hollow"));
        for (var i = 1; i < cone.Length; i++)
            Assert.True(Math.Abs(cone[i] - cone[i - 1]) <= 10 + 1e-9, "the line changed too fast");
    }

    [Fact]
    public void Smoothing_cannot_pull_the_line_back_down_through_the_ground()
    {
        // The guarantee the headroom buys. A sawtooth is the worst case for a running average.
        var ground = new double[200];
        for (var i = 0; i < ground.Length; i++) ground[i] = (i % 20 < 10) ? 0 : 400;

        var line = AltitudeProfile.Envelope(ground, risePerSample: 8, window: 21);

        for (var i = 0; i < ground.Length; i++)
            Assert.True(line[i] >= ground[i] - 1e-9,
                $"the smoothed line is {line[i]:F1} where the ground is {ground[i]:F1}");
    }

    [Fact]
    public void A_leg_that_holds_in_one_place_flies_at_one_height()
    {
        // Nothing moves, so nothing may change: the height has to clear everything the camera
        // turns to face, which is the highest demand anywhere on the leg.
        double[] ground = [10, 90, 30];
        var held = AltitudeProfile.Envelope(ground, risePerSample: 0, window: 0);

        Assert.Equal(3, held.Length);
        Assert.All(held, h => Assert.Equal(90, h, 6));
    }

    [Fact]
    public void One_legs_mountains_do_not_decide_the_height_over_the_next_ones()
    {
        // A tour cuts between places thousands of kilometres apart. Without a line of its own per
        // leg, a flight that opens at sea level over a city would open at the height of the peak
        // it visits next.
        var sea = Line("""{"seconds": 4}""", (0, 0), (0, 2000));
        var alps = Line("""{"seconds": 4}""", (1_000_000, 0), (1_000_000, 2000));
        var tour = CameraTour.AllLines([sea, alps], secondsWanted: 8);
        Assert.NotNull(tour);

        var profile = AltitudeProfile.Build(
            tour, [2000.0, 2000.0],
            (leg, _) => new AltitudeProfile.Demand(leg == 0 ? 0 : 3000, leg == 0 ? 0 : 3000, 500),
            samplesPerLeg: 32, climbGradient: 0.2, smoothingMetres: 200, clearanceMetres: 50);

        Assert.InRange(profile.At(0.0), -500, 300);
        Assert.InRange(profile.At(0.45), -500, 300);
        Assert.InRange(profile.At(0.55), 2400, 3600);
        Assert.InRange(profile.At(1.0), 2400, 3600);
    }

    [Fact]
    public void The_eye_is_kept_above_the_ground_it_is_actually_over()
    {
        // On a tilted view the eye sits a long way behind the point it looks at, so the hill it
        // flies into is not the one under the crosshair. Four legs of two tours ended inside a
        // cliff before this was measured under the eye as well.
        var onCrosshair = new AltitudeProfile.Demand(
            LookAtMetres: 0, EyeMetres: 0, EyeAboveLookAtMetres: 200);
        var cliffBehind = new AltitudeProfile.Demand(
            LookAtMetres: 0, EyeMetres: 1000, EyeAboveLookAtMetres: 200);

        Assert.Equal(0, AltitudeProfile.Lowest(onCrosshair, clearanceMetres: 60), 6);
        // 1000 m of cliff under an eye that sits 200 m above its target: the target must rise to
        // 860 for the eye to clear the cliff by 60.
        Assert.Equal(860, AltitudeProfile.Lowest(cliffBehind, clearanceMetres: 60), 6);
    }
}
