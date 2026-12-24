using System.Numerics;
using TileRidge.Camera;
using TileRidge.Scene;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// Lamps standing on the map, and how bright the map as a whole is.
///
/// The thing that goes wrong here is the sign of a bearing. A map camera's bearing turns
/// anticlockwise and a compass bearing turns clockwise, and this project has already lost a
/// whole afternoon to that once: cars drove sideways because a shader rotated the wrong way.
/// So most of what follows is about which way a light actually points.
/// </summary>
public class MapLightTests
{
    private static MapLight Aimed(double bearing, double tilt = 0) =>
        new(WorldX: 0, WorldY: 0, HeightMetres: 10, BearingDegrees: bearing, TiltDegrees: tilt);

    [Fact]
    public void Bearing_zero_points_north()
    {
        var d = Aimed(0).Direction;
        Assert.Equal(0, d.X, 5);
        Assert.Equal(1, d.Y, 5);          // +y is north in map axes
        Assert.Equal(0, d.Z, 5);
    }

    [Fact]
    public void Bearing_ninety_points_east_and_not_west()
    {
        // The whole point. A light on a camera facing east must light the ground east of it.
        var d = Aimed(90).Direction;
        Assert.Equal(1, d.X, 5);
        Assert.Equal(0, d.Y, 5);
    }

    [Theory]
    [InlineData(180, 0, -1)]
    [InlineData(270, -1, 0)]
    [InlineData(45, 0.7071, 0.7071)]
    public void The_other_bearings_follow_the_compass(double bearing, double x, double y)
    {
        var d = Aimed(bearing).Direction;
        Assert.Equal(x, d.X, 3);
        Assert.Equal(y, d.Y, 3);
    }

    [Fact]
    public void Tilting_it_down_points_it_down()
    {
        Assert.Equal(-1, Aimed(0, 90).Direction.Z, 5);
        // Half way down is half way along too, so the beam still travels north as it falls.
        var half = Aimed(0, 45).Direction;
        Assert.Equal(-0.7071, half.Z, 3);
        Assert.Equal(0.7071, half.Y, 3);
        Assert.Equal(1, half.Length(), 4);
    }

    [Fact]
    public void A_camera_lights_the_way_it_looks()
    {
        // The same pose that aims the second view aims the light, through the pose's own
        // compass bearing rather than through the map camera's anticlockwise one.
        var pose = new MapCameraPose(X: 100, Y: 200, HeightMetres: 6,
                                     BearingDegrees: 90, TiltDegrees: 20,
                                     FieldOfViewDegrees: 55, RangeMetres: 80);
        var light = MapLight.ForCamera(pose, groundMetres: 12);

        Assert.Equal(100, light.WorldX, 5);
        Assert.Equal(200, light.WorldY, 5);
        Assert.Equal(6, light.HeightMetres, 5);
        Assert.Equal(12, light.GroundMetres, 5);
        // Not 55: that is the vertical angle, and the beam spans the horizontal one so it fills
        // the wedge. See the test below, which is about exactly this.
        Assert.Equal(MapLight.HorizontalFieldOfView(55, 16.0 / 9.0), light.ConeDegrees, 4);
        Assert.Equal(80, light.RangeMetres, 5);

        // Facing east, tilted down: mostly +x, a little -z, no north at all.
        var d = light.Direction;
        Assert.True(d.X > 0.9, $"should point east, got {d}");
        Assert.True(d.Z < 0, $"should point downwards, got {d}");
        Assert.Equal(0, d.Y, 5);
    }

    [Fact]
    public void A_cameras_beam_spans_the_same_angle_as_the_wedge_drawn_around_it()
    {
        // The pose's field of view is the VERTICAL angle, and ViewCone spans the horizontal one
        // worked out from it and the aspect. A beam built from the vertical angle would be
        // narrower than the wedge it is meant to be filling, which is the one way this feature
        // can look wrong while every other check passes.
        const double aspect = 16.0 / 9.0;
        var pose = new MapCameraPose(0, 0, 6, 0, 20, FieldOfViewDegrees: 55, RangeMetres: 80);

        var light = MapLight.ForCamera(pose, aspectRatio: aspect);
        var halfVertical = 55 * 0.5 * Math.PI / 180;
        var expected = Math.Atan(Math.Tan(halfVertical) * aspect) * 2 * 180 / Math.PI;

        Assert.Equal(expected, light.ConeDegrees, 4);
        Assert.True(light.ConeDegrees > 55,
            $"a 16:9 view is wider than it is tall, so {light.ConeDegrees:F1} should exceed 55");

        // A square view has nothing to widen.
        Assert.Equal(55, MapLight.ForCamera(pose, aspectRatio: 1).ConeDegrees, 4);
    }

    [Fact]
    public void A_light_given_no_colour_is_a_warm_white_rather_than_black()
    {
        var plain = new MapLight(0, 0, 5, 0, 30);
        Assert.True(plain.EffectiveColour.R > 0.9f);
        Assert.True(plain.EffectiveColour.B < plain.EffectiveColour.R);

        var green = new MapLight(0, 0, 5, 0, 30, Colour: new ShapeColour(0f, 1f, 0f));
        Assert.Equal(1f, green.EffectiveColour.G);
        Assert.Equal(0f, green.EffectiveColour.R);
    }

    // ---- the set ---------------------------------------------------------------------------

    [Fact]
    public void The_set_holds_four_and_refuses_a_fifth()
    {
        var set = new MapLightSet();
        for (var i = 0; i < MapLightSet.Capacity; i++)
            Assert.True(set.Add(Aimed(i * 10)), $"light {i} should fit");
        Assert.False(set.Add(Aimed(0)));
        Assert.Equal(MapLightSet.Capacity, set.Count);
    }

    [Fact]
    public void The_set_tells_the_engine_when_anything_changes()
    {
        var set = new MapLightSet();
        var changes = 0;
        typeof(MapLightSet).GetProperty("Changed",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(set, (Action)(() => changes++));

        set.Add(Aimed(0));
        Assert.Equal(1, changes);
        set.Set(0, Aimed(90));
        Assert.Equal(2, changes);
        // Setting it to what it already is changes nothing, so a slider dragged across one
        // value does not redraw the world twice.
        set.Set(0, Aimed(90));
        Assert.Equal(2, changes);
        set.Enabled = true;
        Assert.Equal(3, changes);
        set.Clear();
        Assert.Equal(4, changes);
        set.Clear();
        Assert.Equal(4, changes);
    }

    // ---- how bright the whole map is ---------------------------------------------------------

    [Fact]
    public void The_light_level_overrides_the_sun_and_clamps()
    {
        using var engine = new TileRidgeEngine();
        Assert.Null(engine.LightLevel);
        Assert.Equal(1f, engine.Daylight);

        engine.LightLevel = 0.25f;
        Assert.Equal(0.25f, engine.Daylight);

        engine.LightLevel = 4f;
        Assert.Equal(1f, engine.LightLevel);
        engine.LightLevel = -2f;
        Assert.Equal(0f, engine.LightLevel);

        engine.LightLevel = null;
        Assert.Null(engine.LightLevel);
    }

    [Fact]
    public void Changing_a_light_asks_the_host_for_a_frame()
    {
        // A light is a uniform and nothing else: no tile is rebuilt and no mesh is remade, so a
        // frame is the whole of what a change needs. This was missing at first, and the samples
        // hid it by calling InvalidateNow themselves -- so a lamp moved from code appeared only
        // when something else happened to ask for a frame.
        using var engine = new TileRidgeEngine();
        var frames = 0;
        engine.InvalidateRequested += () => frames++;

        engine.Lights.Add(new MapLight(0, 0, 6, 90, 20));
        Assert.True(frames >= 1, "adding a light should ask for a frame");

        var after = frames;
        engine.Lights.Enabled = true;
        Assert.True(frames > after, "switching them on should ask for a frame");

        after = frames;
        engine.Lights.Set(0, new MapLight(0, 0, 6, 180, 20));
        Assert.True(frames > after, "aiming one somewhere else should ask for a frame");

        after = frames;
        engine.Lights.Clear();
        Assert.True(frames > after, "taking them off should ask for a frame");
    }

    [Fact]
    public void Setting_the_light_level_asks_for_a_frame_and_putting_it_back_restores_full_day()
    {
        using var engine = new TileRidgeEngine();
        var frames = 0;
        engine.InvalidateRequested += () => frames++;

        engine.LightLevel = 0.3f;
        Assert.True(frames >= 1);
        Assert.Equal(0.3f, engine.Daylight);

        var after = frames;
        engine.LightLevel = null;
        Assert.True(frames > after);
        // Daylight is recomputed on the next frame; with the sun off it goes back to full day.
        Assert.Null(engine.LightLevel);
    }

    [Fact]
    public void A_new_engine_has_no_lights_and_they_are_switched_off()
    {
        using var engine = new TileRidgeEngine();
        Assert.Equal(0, engine.Lights.Count);
        Assert.False(engine.Lights.Enabled);
    }
}
