using MapGl.Camera;
using Mapsui;
using Xunit;

namespace MapGl.Core.Tests;

/// <summary>
/// Picking against the heightfield rather than a flat plane.
///
/// Every test here is built the same way: put a known point on a synthetic slope, project it to
/// the screen at the height the slope actually has there, then pick that screen position and
/// check the original point comes back. Each one also asserts that flat-plane picking gets the
/// same screen position badly wrong, because a guard that passes under the bug it is meant to
/// catch is worse than none.
/// </summary>
public class TerrainPickingTests
{
    // Rainier, roughly, where the project's relief tests live.
    private const double CentreX = -13576000, CentreY = 5916000;

    private static MapCamera Tilted(double pitch = 55, double bearing = 0, double resolution = 4.0,
                                    double maxPitch = 60) => new()
    {
        CenterX = CentreX,
        CenterY = CentreY,
        Resolution = resolution,
        Width = 1200,
        Height = 800,
        // Before Pitch: the setter clamps to MaxPitch, so the order in this initializer matters.
        MaxPitch = maxPitch,
        Pitch = pitch,
        Bearing = bearing,
        GroundHeight = 0,
    };

    /// <summary>A plane tilted in y: height rises as you go north. Render units, not metres.</summary>
    private static Func<double, double, double> Ramp(double slope)
        => (x, y) => (y - CentreY) * slope;

    [Fact]
    public void A_point_on_a_slope_is_recovered_from_its_own_screen_position()
    {
        var cam = Tilted();
        var ramp = Ramp(0.25);

        var targetX = CentreX + 300;
        var targetY = CentreY + 2400;
        var targetZ = ramp(targetX, targetY);          // 600 units up

        var projector = new GroundProjector(cam);
        var (sx, sy, visible) = projector.ToScreen(targetX, targetY, targetZ);
        Assert.True(visible);

        var hit = cam.TryScreenToSurface(sx, sy, ramp, stepUnits: 20, maxDistanceUnits: 40000);

        Assert.NotNull(hit);
        Assert.True(hit!.Value.OnTerrain);
        Assert.Equal(targetX, hit.Value.Point.X, 1.0);
        Assert.Equal(targetY, hit.Value.Point.Y, 1.0);
        Assert.Equal(targetZ, hit.Value.HeightUnits, 1.0);

        // The bug this replaces: the same pixel on the flat plane lands somewhere else entirely.
        var onPlane = cam.TryScreenToPlane(sx, sy, cam.GroundHeight);
        Assert.NotNull(onPlane);
        var planeError = Math.Sqrt(Math.Pow(onPlane!.X - targetX, 2) + Math.Pow(onPlane.Y - targetY, 2));
        Assert.True(planeError > 500, $"plane picking was only {planeError:F0} units out; the test would not discriminate");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(135)]
    [InlineData(250)]
    public void It_holds_at_any_bearing(double bearing)
    {
        var cam = Tilted(bearing: bearing);
        var ramp = Ramp(0.2);

        var targetX = CentreX - 900;
        var targetY = CentreY + 1700;
        var targetZ = ramp(targetX, targetY);

        var (sx, sy, visible) = new GroundProjector(cam).ToScreen(targetX, targetY, targetZ);
        Assert.True(visible);

        var hit = cam.TryScreenToSurface(sx, sy, ramp, stepUnits: 20, maxDistanceUnits: 40000);
        Assert.NotNull(hit);
        Assert.Equal(targetX, hit!.Value.Point.X, 1.5);
        Assert.Equal(targetY, hit.Value.Point.Y, 1.5);
    }

    [Fact]
    public void A_ray_above_the_horizon_can_still_hit_rising_ground()
    {
        // The case the plane code cannot express: looking steeply, the ray through a pixel near the
        // top of the view leaves the eye climbing, and ground rising ahead meets it anyway.
        //
        // This needs MaxPitch raised. At the default 60 degree cap with a 45 degree field of view
        // the steepest ray still points down by about 7 degrees, so no pixel on the screen has an
        // upward ray at all — the case only arises for an app that raises the cap.
        var cam = Tilted(pitch: 80, maxPitch: 85);
        var ramp = Ramp(0.9);

        // Walk up the screen until the ray points above horizontal.
        double sx = 600, sy = 400;
        bool foundUpward = false;
        for (; sy > 10; sy -= 5)
        {
            if (cam.ScreenToRay(sx, sy).Direction.Z > 0) { foundUpward = true; break; }
        }
        Assert.True(foundUpward, "no upward ray on this camera; the test is not exercising its case");

        Assert.Null(cam.TryScreenToPlane(sx, sy, cam.GroundHeight));      // plane: no hit, correctly

        var hit = cam.TryScreenToSurface(sx, sy, ramp, stepUnits: 25, maxDistanceUnits: 120000);
        Assert.NotNull(hit);
        Assert.True(hit!.Value.OnTerrain);
        Assert.True(hit.Value.Point.Y > CentreY, "the hit should be north of centre, up the slope");
    }

    [Fact]
    public void A_far_target_on_a_tall_view_is_still_found_on_the_terrain()
    {
        // The reach regression. A step sized to the elevation raster, repeated a fixed number of
        // times, cannot cross a shallow view: measured, the ground stays visible to 118,000 units
        // at 65 degrees on a 1400 DIP window while 600 steps of 76 reach only 45,862. Past that the
        // march found nothing and fell back to the flat plane — which still returns a point, so the
        // far half of a tilted view was quietly wrong with nothing to show for it.
        //
        // 65 degrees is not a corner case: it is the tilt the samples' own perspective preset uses,
        // and they raise MaxPitch to reach it. At the default 60 degree cap the same view just
        // squeaks inside a fixed march, which is why this never showed up at lower tilts.
        var cam = new MapCamera
        {
            CenterX = CentreX,
            CenterY = CentreY,
            Resolution = 8,
            Width = 2400,
            Height = 1400,                 // a maximised window on a large display
            MaxPitch = 85,
            Pitch = 65,
            GroundHeight = 0,
        };
        // A gentle slope: steep relief this far out projects above the top of the view, and the
        // point of this test is reach, not steepness.
        var ramp = Ramp(0.012);
        const double step = 76.4;          // elevation spacing at this resolution, as the engine picks it

        var maxDistance = cam.DefaultMaxGroundDistance();
        Assert.True(maxDistance > step * TerrainPicker.MaxSteps,
            $"max ground distance {maxDistance:F0} no longer out-reaches a fixed march of {step * TerrainPicker.MaxSteps:F0}; "
            + "the test is not measuring its case");

        // Far enough to be past a fixed march, still inside the distance the renderer draws.
        var targetX = CentreX + 200;
        var targetY = CentreY + 58000;
        var targetZ = ramp(targetX, targetY);

        var (sx, sy, visible) = new GroundProjector(cam).ToScreen(targetX, targetY, targetZ);
        Assert.True(visible && sy > 0 && sy < cam.Height, $"target projected to ({sx:F0},{sy:F0}), off screen");

        var hit = cam.TryScreenToSurface(sx, sy, ramp, stepUnits: step, maxDistanceUnits: maxDistance);
        Assert.NotNull(hit);
        Assert.True(hit!.Value.OnTerrain, "the far band fell back to the plane instead of hitting terrain");
        Assert.Equal(targetY, hit.Value.Point.Y, 600.0);
    }

    [Fact]
    public void A_flat_heightfield_agrees_with_plane_picking()
    {
        // Terrain switched on over flat ground must not move anything. This is the regression that
        // would otherwise show up as pan and zoom drifting the moment terrain is enabled.
        var cam = Tilted();
        Func<double, double, double> flat = (_, _) => cam.GroundHeight;

        foreach (var (sx, sy) in new[] { (100.0, 700.0), (600.0, 500.0), (1100.0, 760.0), (600.0, 420.0) })
        {
            var plane = cam.TryScreenToPlane(sx, sy, cam.GroundHeight);
            var hit = cam.TryScreenToSurface(sx, sy, flat, stepUnits: 20, maxDistanceUnits: 40000);

            Assert.NotNull(plane);
            Assert.NotNull(hit);
            Assert.Equal(plane!.X, hit!.Value.Point.X, 0.5);
            Assert.Equal(plane.Y, hit.Value.Point.Y, 0.5);
        }
    }

    [Fact]
    public void A_ray_that_strikes_nothing_falls_back_to_the_plane_rather_than_marching_forever()
    {
        var cam = Tilted(pitch: 70);
        // Ground far below anything the ray reaches: no crossing exists.
        Func<double, double, double> deep = (_, _) => -1e6;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var hit = cam.TryScreenToSurface(600, 100, deep, stepUnits: 1, maxDistanceUnits: double.MaxValue);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 500, $"the march took {sw.ElapsedMilliseconds} ms; it is not bounded");
        // Above the horizon on this camera there is no plane hit either, so null is the honest answer.
        if (hit is not null) Assert.False(hit.Value.OnTerrain);
    }

    [Fact]
    public void An_eye_inside_the_ground_reports_a_hit_at_the_eye_rather_than_nothing()
    {
        var cam = Tilted();
        Func<double, double, double> high = (_, _) => 1e6;        // surface far above the camera

        var hit = cam.TryScreenToSurface(600, 600, high, stepUnits: 20, maxDistanceUnits: 40000);
        Assert.NotNull(hit);
        Assert.True(hit!.Value.OnTerrain);
    }

    [Fact]
    public void A_ridge_is_not_tunnelled_when_the_step_matches_the_samples()
    {
        // A narrow ridge across the view. Stepping coarser than the ridge jumps over it and lands
        // on the ground beyond, which is the failure mode that makes a step-size choice matter.
        const double ridgeAt = CentreY + 1200, ridgeHalfWidth = 60, ridgeHeight = 900;
        Func<double, double, double> ridge = (_, y) =>
            Math.Abs(y - ridgeAt) < ridgeHalfWidth ? ridgeHeight : 0;

        var cam = Tilted(pitch: 60);
        var (sx, sy, _) = new GroundProjector(cam).ToScreen(CentreX, ridgeAt, ridgeHeight);

        var fine = cam.TryScreenToSurface(sx, sy, ridge, stepUnits: 20, maxDistanceUnits: 40000);
        Assert.NotNull(fine);
        Assert.Equal(ridgeAt, fine!.Value.Point.Y, 80.0);

        var coarse = cam.TryScreenToSurface(sx, sy, ridge, stepUnits: 400, maxDistanceUnits: 40000);
        Assert.NotNull(coarse);
        Assert.True(Math.Abs(coarse!.Value.Point.Y - ridgeAt) > 200,
            "a 400-unit step did not tunnel the ridge, so this test is not measuring what it claims");
    }
}
