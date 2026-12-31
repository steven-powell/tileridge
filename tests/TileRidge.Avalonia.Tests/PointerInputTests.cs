using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using TileRidge.Camera;
using Xunit;

namespace TileRidge.Avalonia.Tests;

/// <summary>
/// Drives the control through Avalonia's real input stack, headlessly.
///
/// These exist because pointer input broke in a way nothing else caught: <c>OpenGlControlBase</c>
/// paints through GL rather than a <c>DrawingContext</c>, so without <c>ICustomHitTest</c> Avalonia
/// finds no geometry and routes every pointer event past the control. Keyboard kept working, the
/// renderer kept rendering, and every unit test still passed — only a human with a mouse noticed.
/// </summary>
public class PointerInputTests
{
    private static (Window window, global::TileRidge.Avalonia.TileRidgeControl map) Build()
    {
        var map = new global::TileRidge.Avalonia.TileRidgeControl();
        map.Camera.CenterX = 544000;
        map.Camera.CenterY = 6868000;
        map.Camera.Resolution = 19.1;
        map.Camera.Width = 800;
        map.Camera.Height = 600;

        var window = new Window { Width = 800, Height = 600, Content = map };
        window.Show();
        return (window, map);
    }

    [AvaloniaFact]
    public void LeftDrag_PansTheMap()
    {
        var (window, map) = Build();
        var startX = map.Camera.CenterX;

        window.MouseDown(new Point(400, 300), MouseButton.Left);
        window.MouseMove(new Point(500, 300));
        window.MouseUp(new Point(500, 300), MouseButton.Left);

        // Dragging the ground to the right moves the viewpoint west.
        Assert.True(map.Camera.CenterX < startX - 1,
            $"left-drag did not pan: centre went {startX:F1} -> {map.Camera.CenterX:F1}");
    }

    [AvaloniaFact]
    public void Wheel_ZoomsIn()
    {
        var (window, map) = Build();
        var before = map.Camera.Resolution;

        window.MouseMove(new Point(400, 300));
        window.MouseWheel(new Point(400, 300), new Vector(0, 1));

        Assert.True(map.Camera.Resolution < before,
            $"wheel did not zoom: resolution stayed {before:F3} -> {map.Camera.Resolution:F3}");
    }

    [AvaloniaFact]
    public void Wheel_OneNotch_ZoomsByExactlyOneStep()
    {
        var (window, map) = Build();
        var before = map.Camera.Resolution;

        window.MouseWheel(new Point(400, 300), new Vector(0, 1));

        // One notch must be one step: scaling by the raw event count made the wheel fly.
        var expected = before / map.ZoomPerNotch;
        Assert.Equal(expected, map.Camera.Resolution, 3);
    }

    [AvaloniaFact]
    public void Wheel_ThreeNotchesInOneEvent_MatchesThreeSeparateNotches()
    {
        var (a, mapA) = Build();
        var (b, mapB) = Build();

        a.MouseWheel(new Point(400, 300), new Vector(0, 3));
        for (int i = 0; i < 3; i++) b.MouseWheel(new Point(400, 300), new Vector(0, 1));

        // Windows delivers several events per physical notch; the two routes must agree.
        Assert.Equal(mapB.Camera.Resolution, mapA.Camera.Resolution, 3);
        // Guard against passing simply because neither zoomed at all.
        Assert.True(mapA.Camera.Resolution < 19.0, "neither route zoomed; the comparison was vacuous");
    }

    [AvaloniaFact]
    public void Wheel_ZoomsAboutTheCursor_NotTheCentre()
    {
        var (window, map) = Build();
        var anchorBefore = map.Engine.ScreenToGround(650, 150);
        Assert.NotNull(anchorBefore);

        window.MouseWheel(new Point(650, 150), new Vector(0, 1));

        var anchorAfter = map.Engine.ScreenToGround(650, 150);
        Assert.NotNull(anchorAfter);
        // Guard: if the wheel did nothing, the anchor trivially would not have moved.
        Assert.True(map.Camera.Resolution < 19.0, "the wheel did not zoom; the anchor check was vacuous");
        Assert.True(Math.Abs(anchorBefore!.X - anchorAfter!.X) < map.Camera.Resolution * 2,
            $"ground point under the cursor drifted in X: {anchorBefore.X:F1} -> {anchorAfter.X:F1}");
        Assert.True(Math.Abs(anchorBefore.Y - anchorAfter.Y) < map.Camera.Resolution * 2,
            $"ground point under the cursor drifted in Y: {anchorBefore.Y:F1} -> {anchorAfter.Y:F1}");
    }

    [AvaloniaFact]
    public void RightDrag_TiltsAndRotates()
    {
        var (window, map) = Build();

        window.MouseDown(new Point(400, 400), MouseButton.Right);
        window.MouseMove(new Point(460, 300));      // up tilts, sideways rotates
        window.MouseUp(new Point(460, 300), MouseButton.Right);

        Assert.True(map.Camera.Pitch > 0, $"right-drag did not tilt: pitch {map.Camera.Pitch:F2}");
        Assert.True(Math.Abs(map.Camera.Bearing) > 0, $"right-drag did not rotate: bearing {map.Camera.Bearing:F2}");
    }

    /// <summary>
    /// The way a person actually arrives at the globe: a right-drag on the flat map, which
    /// leaves a bearing behind, and then the wheel. From there the turn must still spin the
    /// planet and must not touch the bearing it arrived with - a version that put the rest of
    /// each turn into a roll took the bearing from 37 to 164.6 in a minute of the idle spin.
    /// </summary>
    [AvaloniaFact]
    public void ArrivingAtTheGlobeWithABearing_StillSpinsAndDoesNotRoll()
    {
        var (window, map) = Build();
        map.Engine.Globe.Enabled = true;
        map.Camera.MaxPitch = MapCamera.PitchCeiling;
        map.Camera.Pitch = 55;

        // A right-drag on the flat map, as anyone would: it tilts and it turns.
        window.MouseDown(new Point(300, 400), MouseButton.Right);
        window.MouseMove(new Point(540, 360));
        window.MouseUp(new Point(540, 360), MouseButton.Right);
        var bearing = map.Camera.Bearing;
        var tilt = map.Camera.Pitch;
        Assert.True(Math.Abs(bearing) > 30, $"the drag left no bearing to speak of: {bearing:F1}");

        for (var i = 0; i < 40; i++) window.MouseWheel(new Point(400, 300), new Vector(0, -1));
        Assert.Equal(1.0, map.Camera.GlobeBlend);
        Assert.Equal(0.0, map.Camera.EffectivePitch);          // levelled
        Assert.Equal(tilt, map.Camera.Pitch, 6);               // with the tilt kept

        var x = map.Camera.CenterX;
        window.MouseDown(new Point(300, 400), MouseButton.Right);
        window.MouseMove(new Point(540, 400));
        window.MouseUp(new Point(540, 400), MouseButton.Right);

        Assert.Equal(bearing, map.Camera.Bearing, 9);          // the axis did not move
        Assert.True(Math.Abs(map.Camera.CenterX - x) > 1, "the planet did not turn");
        Assert.Equal(tilt, map.Camera.Pitch, 6);               // and the tilt is still waiting
    }

    /// <summary>
    /// The wheel is the control the levelling is actually felt through, so it is driven here
    /// through Avalonia's own input stack rather than by setting a resolution: the host's wheel
    /// calls <c>ZoomAt</c>, which changes the resolution and then re-casts the cursor inside the
    /// same call, and a levelling pushed onto the camera once a frame would be stale there.
    /// </summary>
    [AvaloniaFact]
    public void WheelingOutToTheGlobe_UnwindsTheTiltEvenlyAndGivesItBack()
    {
        var (window, map) = Build();
        map.Engine.Globe.Enabled = true;
        map.Camera.MaxPitch = MapCamera.PitchCeiling;
        map.Camera.Pitch = 60;

        var seen = new List<double> { map.Camera.EffectivePitch };
        for (var i = 0; i < 40; i++)
        {
            window.MouseWheel(new Point(400, 300), new Vector(0, -1));   // one notch out
            seen.Add(map.Camera.EffectivePitch);
        }

        Assert.Equal(60.0, seen[0], 6);                 // a city, tilted
        Assert.Equal(0.0, seen[^1], 6);                 // a planet, level
        Assert.Equal(60.0, map.Camera.Pitch, 6);        // and the tilt was never written over

        var worst = 0.0;
        for (var i = 1; i < seen.Count; i++)
        {
            Assert.True(seen[i] <= seen[i - 1] + 1e-9, $"the tilt went back up at notch {i}");
            worst = Math.Max(worst, seen[i - 1] - seen[i]);
        }
        Assert.True(worst < 12.5, $"one notch of the wheel took {worst:F1} degrees of 60");

        for (var i = 0; i < 40; i++) window.MouseWheel(new Point(400, 300), new Vector(0, 1));
        Assert.Equal(60.0, map.Camera.EffectivePitch, 6);   // all the way back
    }

    /// <summary>
    /// On the globe the same drag turns the planet on its own axis instead of rolling it about
    /// the line of sight, and leaves the tilt the view will return to alone - otherwise every
    /// spin of the planet would quietly rewrite it.
    /// </summary>
    [AvaloniaFact]
    public void RightDrag_OnTheGlobe_SpinsThePlanetAndKeepsTheTilt()
    {
        var (window, map) = Build();
        map.Engine.Globe.Enabled = true;
        map.Camera.MaxPitch = MapCamera.PitchCeiling;
        map.Camera.Pitch = 55;
        // Far enough out that the ground is a full sphere.
        map.Camera.Resolution = 40_000 * global::TileRidge.Terrain.MercatorElevation.UnitsPerMetre(map.Camera.CenterY);
        Assert.Equal(1.0, map.Camera.GlobeBlend);
        var (x, bearing) = (map.Camera.CenterX, map.Camera.Bearing);

        window.MouseDown(new Point(400, 400), MouseButton.Right);
        window.MouseMove(new Point(460, 300));      // sideways and up, as a person would
        window.MouseUp(new Point(460, 300), MouseButton.Right);

        Assert.Equal(bearing, map.Camera.Bearing);                     // did not roll over
        Assert.True(map.Camera.CenterX < x - 1, $"the planet did not turn: {x:F0} -> {map.Camera.CenterX:F0}");
        Assert.Equal(55.0, map.Camera.Pitch, 6);                       // the tilt is untouched
        Assert.Equal(0.0, map.Camera.EffectivePitch);                  // and the frame is level
    }

    [AvaloniaFact]
    public void RightDrag_CannotPushPitchPastTheClamp()
    {
        var (window, map) = Build();
        map.Camera.MaxPitch = 60;

        window.MouseDown(new Point(400, 580), MouseButton.Right);
        for (int i = 0; i < 40; i++)
            window.MouseMove(new Point(400, 580 - i * 14));   // a long, hard drag upward
        window.MouseUp(new Point(400, 20), MouseButton.Right);

        Assert.True(map.Camera.Pitch <= 60.0001, $"pitch escaped its clamp: {map.Camera.Pitch:F2}");
        // Guard: the clamp means nothing if the drag never tilted at all.
        Assert.True(map.Camera.Pitch > 0, "the right-drag did not tilt; the clamp check was vacuous");
    }

    [AvaloniaFact]
    public void PointerPress_ReachesTheControl()
    {
        var (window, map) = Build();
        Assert.False(map.IsFocused);

        window.MouseDown(new Point(400, 300), MouseButton.Left);
        window.MouseUp(new Point(400, 300), MouseButton.Left);

        // The control focuses itself on press, so focus proves the event was routed to it
        // rather than falling through to whatever is behind.
        Assert.True(map.IsFocused, "pointer press never reached the map control");
    }
}
