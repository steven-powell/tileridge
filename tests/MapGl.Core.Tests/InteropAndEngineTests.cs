using Mapsui;
using MapGl.Camera;
using MapGl.Interop;
using MapGl.Tiles;
using Xunit;

namespace MapGl.Tests;

public class InteropTests
{
    [Fact]
    public void Camera_RoundTripsThroughMapsuiViewport_AtPitchZero()
    {
        var cam = new MapCamera { CenterX = 12345, CenterY = 67890, Resolution = 7.5, Bearing = 42, Width = 800, Height = 600 };
        var restored = new MapCamera();
        restored.ApplyViewport(cam.ToViewport());

        Assert.Equal(cam.CenterX, restored.CenterX, 9);
        Assert.Equal(cam.CenterY, restored.CenterY, 9);
        Assert.Equal(cam.Resolution, restored.Resolution, 9);
        Assert.Equal(cam.Bearing, restored.Bearing, 9);
        Assert.Equal(cam.Width, restored.Width, 9);
        Assert.Equal(cam.Height, restored.Height, 9);
    }

    [Fact]
    public void ApplyViewport_LeavesPitchAlone_BecauseViewportCannotExpressIt()
    {
        var cam = new MapCamera { Pitch = 45, Projection = ProjectionMode.Perspective };
        cam.ApplyViewport(new Viewport(1, 2, 3, 4, 500, 400));
        Assert.Equal(45, cam.Pitch);
        Assert.Equal(ProjectionMode.Perspective, cam.Projection);
    }

    [Fact]
    public void OpenStreetMapSource_ExposesAUsableSchema()
    {
        var source = MapsuiInterop.OpenStreetMapSource();
        Assert.Equal("EPSG:3857", source.Schema.Srs);
        Assert.NotEmpty(source.Schema.Resolutions);
    }

    [Fact]
    public void UnsupportedLayers_ReportsNonTileLayers_SoTheyAreNotLostSilently()
    {
        var map = new Map();
        map.Layers.Add(new Mapsui.Layers.MemoryLayer { Name = "vector" });
        var unsupported = map.UnsupportedLayers();
        Assert.Contains(unsupported, l => l.Name == "vector");
    }
}

public class TileKeyTests
{
    [Fact]
    public void Parent_WalksUpTheQuadtree()
    {
        var key = new TileKey(5, 11, 7);
        var parent = key.Parent;
        Assert.NotNull(parent);
        Assert.Equal(new TileKey(4, 5, 3), parent!.Value);
    }

    [Fact]
    public void Parent_IsNullAtTheRoot()
    {
        Assert.Null(new TileKey(0, 0, 0).Parent);
    }
}

public class PerspectiveTests
{
    [Theory]
    [InlineData(MapPerspective.TopDown2D, 0)]
    [InlineData(MapPerspective.Tilted30, 30)]
    [InlineData(MapPerspective.Tilted45, 45)]
    [InlineData(MapPerspective.Tilted60, 60)]
    public void Apply_SetsThePresetPitch(MapPerspective perspective, double expected)
    {
        var cam = new MapCamera();
        cam.Apply(perspective);
        Assert.Equal(expected, cam.Pitch);
    }

    [Fact]
    public void Apply_RaisesMaxPitch_WhenThePresetNeedsIt()
    {
        var cam = new MapCamera { MaxPitch = 10 };
        cam.Apply(MapPerspective.Tilted60);
        Assert.Equal(60, cam.Pitch);
    }

    [Fact]
    public void Animator_EasesPitchAcrossFrames_AndThenStops()
    {
        var cam = new MapCamera { MaxPitch = 60 };
        var animator = new CameraAnimator();
        animator.AnimateTo(cam, MapPerspective.Tilted45, durationSeconds: 0.5);

        Assert.True(animator.IsAnimating);
        animator.Update(cam, 0.25);
        Assert.InRange(cam.Pitch, 0.1, 44.9);          // part-way, not snapped

        for (int i = 0; i < 20 && animator.IsAnimating; i++) animator.Update(cam, 0.05);
        Assert.False(animator.IsAnimating);
        Assert.Equal(45, cam.Pitch, 3);
    }

    [Fact]
    public void Animator_InterpolatesZoomGeometrically()
    {
        var cam = new MapCamera { Resolution = 100 };
        var animator = new CameraAnimator();
        animator.AnimateTo(cam, resolution: 1.0, durationSeconds: 1.0);
        animator.Update(cam, 0.5);
        // Halfway in eased log space lands on the geometric mean of 100 and 1, which is 10.
        Assert.Equal(10, cam.Resolution, 1);
    }

    [Fact]
    public void Animator_TurnsTheShortWayRound()
    {
        var cam = new MapCamera { Bearing = 350 };
        var animator = new CameraAnimator();
        animator.AnimateTo(cam, bearing: 10, durationSeconds: 1.0);
        animator.Update(cam, 0.5);
        // Going the short way passes through 0/360, not back through 180.
        var b = ((cam.Bearing % 360) + 360) % 360;
        Assert.True(b > 340 || b < 20, $"expected a short turn through north, got {b}");
    }
}

public class EngineTests
{
    [Fact]
    public void Drag_MovesTheCentreOppositeToThePointer()
    {
        using var engine = new MapGlEngine();
        engine.Camera.Width = 800; engine.Camera.Height = 600;
        engine.Camera.CenterX = 0; engine.Camera.CenterY = 0; engine.Camera.Resolution = 10;

        Assert.True(engine.Drag((400, 300), (500, 300)));
        // Dragging the map to the right moves the viewpoint west.
        Assert.True(engine.Camera.CenterX < 0, $"expected centre to move west, got {engine.Camera.CenterX}");
    }

    [Fact]
    public void ZoomAt_KeepsTheGroundPointUnderTheCursor()
    {
        using var engine = new MapGlEngine();
        engine.Camera.Width = 800; engine.Camera.Height = 600;
        engine.Camera.CenterX = 0; engine.Camera.CenterY = 0; engine.Camera.Resolution = 10;
        engine.Camera.Pitch = 45;

        var before = engine.ScreenToGround(600, 200)!;
        engine.ZoomAt(0.5, 600, 200);
        var after = engine.ScreenToGround(600, 200)!;

        Assert.True(Math.Abs(before.X - after.X) < engine.Camera.Resolution * 2, $"X drifted: {before.X:F1} -> {after.X:F1}");
        Assert.True(Math.Abs(before.Y - after.Y) < engine.Camera.Resolution * 2, $"Y drifted: {before.Y:F1} -> {after.Y:F1}");
    }

    [Fact]
    public void RenderFrame_WithoutGl_DoesNotThrow()
    {
        using var engine = new MapGlEngine();
        var stats = engine.RenderFrame(0, 800, 600, 1.0, 0.016);
        Assert.Equal(0, stats.TilesDrawn);
    }

    [Fact]
    public void SetPitch_ClampsToMaxPitch_SoDraggingCannotPutTheEyeUnderground()
    {
        using var engine = new MapGlEngine();          // MaxPitch defaults to 60
        engine.SetPitch(70);
        Assert.Equal(60, engine.Camera.Pitch);

        // A sustained right-drag applies many increments; none of them may escape the clamp.
        for (int i = 0; i < 100; i++) engine.SetPitch(engine.Camera.Pitch + 5);
        Assert.Equal(60, engine.Camera.Pitch);
    }

    [Fact]
    public void RaisingMaxPitch_AllowsMoreTilt_ButNeverPastTheCeiling()
    {
        using var engine = new MapGlEngine();
        engine.Camera.MaxPitch = 75;
        engine.SetPitch(75);
        Assert.Equal(75, engine.Camera.Pitch);

        engine.Camera.MaxPitch = 200;                  // absurd request
        Assert.Equal(MapCamera.PitchCeiling, engine.Camera.MaxPitch);
        engine.SetPitch(200);
        Assert.True(engine.Camera.Pitch < 90, "pitch must stay below the horizon");
    }

    [Fact]
    public void LoweringMaxPitch_PullsCurrentPitchBackWithIt()
    {
        var cam = new MapCamera { MaxPitch = 60, Pitch = 55 };
        cam.MaxPitch = 20;
        Assert.Equal(20, cam.Pitch);
    }
}
