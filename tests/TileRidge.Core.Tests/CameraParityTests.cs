using Mapsui;
using Mapsui.Extensions;
using TileRidge.Camera;
using Xunit;

namespace TileRidge.Tests;

/// <summary>
/// The design rests on "2D is just pitch 0 on the same code path". These tests hold that claim to
/// Mapsui's own viewport maths, so a regression in the camera shows up here rather than on screen.
/// </summary>
public class CameraParityTests
{
    private static (MapCamera cam, Viewport vp) Pair(double cx, double cy, double res, double rot, double w, double h)
    {
        var cam = new MapCamera { CenterX = cx, CenterY = cy, Resolution = res, Bearing = rot, Width = w, Height = h, Pitch = 0 };
        var vp = new Viewport(cx, cy, res, rot, w, h);
        return (cam, vp);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(30.0)]
    [InlineData(90.0)]
    [InlineData(200.0)]
    public void ScreenToGround_AtPitchZero_MatchesMapsuiScreenToWorld(double rotation)
    {
        var (cam, vp) = Pair(544000, 6868000, 19.1, rotation, 1280, 720);

        foreach (var (sx, sy) in new[] { (0.0, 0.0), (1280.0, 720.0), (640.0, 360.0), (100.0, 600.0), (1180.0, 60.0) })
        {
            var mine = cam.TryScreenToGround(sx, sy);
            var theirs = vp.ScreenToWorld(sx, sy);

            Assert.NotNull(mine);
            // Tolerance is sub-pixel in ground metres; float32 matrices set the floor.
            Assert.True(Math.Abs(mine!.X - theirs.X) < cam.Resolution * 0.05,
                $"rot={rotation} at ({sx},{sy}) X: mine={mine.X:F3} mapsui={theirs.X:F3}");
            Assert.True(Math.Abs(mine.Y - theirs.Y) < cam.Resolution * 0.05,
                $"rot={rotation} at ({sx},{sy}) Y: mine={mine.Y:F3} mapsui={theirs.Y:F3}");
        }
    }

    [Fact]
    public void GroundToScreen_AtPitchZero_MatchesMapsuiWorldToScreen()
    {
        var (cam, vp) = Pair(544000, 6868000, 19.1, 0, 1280, 720);
        foreach (var (dx, dy) in new[] { (0.0, 0.0), (2000.0, 1500.0), (-3000.0, 900.0) })
        {
            var mine = cam.GroundToScreen(cam.CenterX + dx, cam.CenterY + dy);
            var theirs = vp.WorldToScreen(cam.CenterX + dx, cam.CenterY + dy);
            Assert.True(mine.Visible);
            Assert.True(Math.Abs(mine.X - theirs.X) < 0.05, $"X mine={mine.X:F3} mapsui={theirs.X:F3}");
            Assert.True(Math.Abs(mine.Y - theirs.Y) < 0.05, $"Y mine={mine.Y:F3} mapsui={theirs.Y:F3}");
        }
    }

    [Fact]
    public void ScreenToGround_RoundTrips_WhenTilted()
    {
        var cam = new MapCamera { CenterX = 544000, CenterY = 6868000, Resolution = 19.1, Width = 1280, Height = 720, Pitch = 45 };
        foreach (var (sx, sy) in new[] { (640.0, 700.0), (200.0, 500.0), (1000.0, 400.0) })
        {
            var g = cam.TryScreenToGround(sx, sy);
            Assert.NotNull(g);
            var back = cam.GroundToScreen(g!.X, g.Y);
            Assert.True(back.Visible);
            Assert.True(Math.Abs(back.X - sx) < 0.5, $"X {back.X:F2} != {sx}");
            Assert.True(Math.Abs(back.Y - sy) < 0.5, $"Y {back.Y:F2} != {sy}");
        }
    }

    [Fact]
    public void GroundResolution_GrowsTowardsHorizon_WhenTilted()
    {
        var cam = new MapCamera { CenterX = 0, CenterY = 0, Resolution = 19.1, Width = 1280, Height = 720, Pitch = 55 };
        var near = cam.TryScreenToGround(640, 719)!;
        var far = cam.TryScreenToGround(640, 60)!;
        var resNear = cam.GroundResolutionAt(near.X, near.Y);
        var resFar = cam.GroundResolutionAt(far.X, far.Y);
        Assert.True(resFar > resNear * 2,
            $"expected coarser detail towards the horizon: near={resNear:F2} far={resFar:F2}");
    }

    [Fact]
    public void TiltedFootprint_IsLargerThanFlatFootprint()
    {
        var flat = new MapCamera { CenterX = 0, CenterY = 0, Resolution = 19.1, Width = 1280, Height = 720, Pitch = 0 };
        var tilted = new MapCamera { CenterX = 0, CenterY = 0, Resolution = 19.1, Width = 1280, Height = 720, Pitch = 55 };
        var flatArea = flat.GetVisibleExtent().Width * flat.GetVisibleExtent().Height;
        var tiltArea = tilted.GetVisibleExtent().Width * tilted.GetVisibleExtent().Height;
        Assert.True(tiltArea > flatArea, $"tilted {tiltArea:E2} should exceed flat {flatArea:E2}");
    }

    [Fact]
    public void Pitch_IsClampedToMaxPitch()
    {
        var cam = new MapCamera { MaxPitch = 60 };
        cam.Pitch = 85;
        Assert.Equal(60, cam.Pitch);
        cam.Pitch = -10;
        Assert.Equal(0, cam.Pitch);
    }

    [Fact]
    public void AboveHorizon_ReturnsNull_RatherThanGarbage()
    {
        var cam = new MapCamera { CenterX = 0, CenterY = 0, Resolution = 19.1, Width = 1280, Height = 720, Pitch = 60, FieldOfView = 90 };
        // With a wide field of view at high pitch, the top of the screen looks at the sky.
        Assert.Null(cam.TryScreenToGround(640, 0));
    }
}
