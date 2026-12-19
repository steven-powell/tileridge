using MapGl.Camera;
using MapGl.Scene;
using Mapsui;
using Xunit;

namespace MapGl.Core.Tests;

/// <summary>
/// Markers: pins sized in pixels, drawn through the instanced scene pipeline.
///
/// The size tests measure the pin's projected silhouette by brute force rather than reusing the
/// scale maths, because a test built on the same derivation as the code cannot catch an error in
/// the derivation.
/// </summary>
public class MarkerTests
{
    private const double CentreX = -13576000, CentreY = 5916000;

    private static MapCamera Cam(double bearing = 0, double pitch = 55, double resolution = 4.0) => new()
    {
        CenterX = CentreX,
        CenterY = CentreY,
        Resolution = resolution,
        Width = 1200,
        Height = 800,
        MaxPitch = 85,
        Pitch = pitch,
        Bearing = bearing,
        GroundHeight = 0,
    };

    /// <summary>The widest radius of the pin profile, as a fraction of its height. See Models.Pin.</summary>
    private const double PinRadiusFraction = 0.26;

    /// <summary>
    /// Width in pixels of the pin's widest ring, found by projecting the ring itself. No
    /// assumption about which screen axis lines up with which world axis.
    /// </summary>
    private static double ProjectedWidthPixels(MapCamera cam, double x, double y, double pixelHeight)
    {
        var projector = new GroundProjector(cam);
        var upp = projector.UnitsPerHorizontalPixelAt(x, y, 0);
        Assert.NotNull(upp);

        var scale = pixelHeight * upp!.Value;                 // what the engine puts in SceneInstance.Scale
        var radius = PinRadiusFraction * scale;
        var headZ = MarkerLayer.HeadFraction * scale;

        double minX = double.MaxValue, maxX = double.MinValue;
        for (int i = 0; i < 128; i++)
        {
            var a = i / 128.0 * Math.PI * 2;
            var p = projector.ToScreen(x + Math.Cos(a) * radius, y + Math.Sin(a) * radius, headZ);
            if (!p.Visible) return double.NaN;
            minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
        }
        return maxX - minX;
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(45, 0)]
    [InlineData(45, 2000)]        // far up the view, where perspective has shrunk the ground a lot
    [InlineData(0, 2000)]
    [InlineData(215, 1200)]
    public void A_pin_covers_the_same_pixels_whatever_the_bearing_or_distance(double bearing, double northOffset)
    {
        const double pixelHeight = 30;
        var cam = Cam(bearing);
        var width = ProjectedWidthPixels(cam, CentreX, CentreY + northOffset, pixelHeight);

        var expected = 2 * PinRadiusFraction * pixelHeight;     // 15.6 px for a 30 px pin
        Assert.True(Math.Abs(width - expected) < 1.0,
            $"bearing {bearing}, {northOffset} m north: pin drew {width:F2} px wide, expected {expected:F2}");
    }

    [Fact]
    public void Sizing_from_ground_resolution_would_have_failed_that_test()
    {
        // The alternative that looks reasonable and is not: GroundResolutionAt takes the larger of
        // two ground-axis displacements, so its answer swings with bearing and a pin sized from it
        // would grow and shrink as the camera turned. This records the size of that error.
        var at0 = Cam(0).GroundResolutionAt(CentreX, CentreY);
        var at45 = Cam(45).GroundResolutionAt(CentreX, CentreY);
        var ratio = Math.Max(at0, at45) / Math.Min(at0, at45);

        Assert.True(ratio > 1.2,
            $"ground resolution only varied by {ratio:F3}x between bearings 0 and 45; "
            + "if that is now small, the exact Jacobian is no longer buying anything");
    }

    [Fact]
    public void Zooming_does_not_change_how_big_a_pin_looks()
    {
        const double pixelHeight = 30;
        var expected = 2 * PinRadiusFraction * pixelHeight;

        foreach (var resolution in new[] { 0.25, 1.0, 4.0, 40.0, 400.0 })
        {
            var width = ProjectedWidthPixels(Cam(resolution: resolution), CentreX, CentreY, pixelHeight);
            Assert.True(Math.Abs(width - expected) < 1.0,
                $"at {resolution} m/px the pin drew {width:F2} px wide, expected {expected:F2}");
        }
    }

    [Theory]
    [InlineData(4000, 0)]
    [InlineData(4000, 900_000)]       // a landmark pin far off centre at continental zoom
    [InlineData(20000, 3_000_000)]
    [InlineData(0.25, 400)]
    public void A_pin_keeps_its_size_far_from_the_view_centre_at_any_zoom(double resolution, double northOffset)
    {
        // These are the cases where the landmark pins are actually viewed, and they are the ones
        // a finite-difference scale would be expected to lose: a one-unit probe at 4,000 metres
        // per pixel is nine significant digits below the coordinates it is added to.
        //
        // It is worth recording that this does not in fact happen here, and why: ToScreen
        // subtracts the render origin in double before narrowing to float, so the probe never sees
        // the full Mercator magnitude. The finite-difference version passes these too. The scale
        // is computed analytically anyway because it is a dot product rather than three matrix
        // transforms per pin, and it has no determinant that can go singular near the horizon.
        const double pixelHeight = 30;
        var expected = 2 * PinRadiusFraction * pixelHeight;

        var width = ProjectedWidthPixels(Cam(resolution: resolution), CentreX, CentreY + northOffset, pixelHeight);
        Assert.True(Math.Abs(width - expected) < 1.0,
            $"at {resolution} m/px, {northOffset:N0} units north: pin drew {width:F2} px wide, expected {expected:F2}");
    }

    [Fact]
    public void A_click_is_tested_against_the_pin_head_not_the_point_it_marks()
    {
        // A pin stands up, so on a tilted view its head is well above the ground it marks. Testing
        // the anchor would mean clicking the ground below a pin rather than the pin itself.
        var cam = Cam(pitch: 60);
        var layer = new MarkerLayer { PixelHeight = 40 };
        var marker = new MapMarker(CentreX, CentreY, "target");
        layer.Add(marker);

        var projector = new GroundProjector(cam);
        Assert.True(layer.TryHeadPosition(marker, projector, exaggeration: 0, out var hx, out var hy));

        var anchor = projector.ToScreen(CentreX, CentreY);
        var separation = Math.Sqrt(Math.Pow(hx - anchor.X, 2) + Math.Pow(hy - anchor.Y, 2));
        Assert.True(separation > 10,
            $"head and anchor were only {separation:F1} px apart; this view does not exercise the difference");

        // Clicking the head hits; clicking the anchor, a pin's length below it, does not.
        Assert.Same(marker, layer.HitTest(cam, hx, hy, 0));
        Assert.Null(layer.HitTest(cam, anchor.X, anchor.Y, 0));
    }

    [Fact]
    public void A_pins_height_carries_the_mercator_stretch()
    {
        // The bug this pins down: drawing multiplied a pin's elevation by the Mercator stretch at
        // its latitude and hit-testing did not, so at Rainier the head the hit test aimed at was
        // about 200 pixels below the pin on screen. Nothing that asked the hit test where to click
        // could catch it, because it agreed with itself.
        var marker = new MapMarker(CentreX, CentreY, "summit") { GroundMetres = 4384 };
        var stretch = MapGl.Terrain.MercatorElevation.UnitsPerMetre(CentreY);

        Assert.True(stretch > 1.4, $"stretch at this latitude is {stretch:F3}; the test needs somewhere steeper");
        Assert.Equal(4384 * stretch, MarkerLayer.GroundUnits(marker), 1.0);

        // And plain metres — what the hit test used to assume — is wrong by that factor.
        Assert.True(Math.Abs(MarkerLayer.GroundUnits(marker) - 4384) > 1500,
            "the stretch is no longer material here");
    }

    [Fact]
    public void The_nearest_pin_wins_when_two_overlap()
    {
        var cam = Cam();
        var layer = new MarkerLayer();
        var near = new MapMarker(CentreX, CentreY, "near");
        var far = new MapMarker(CentreX + 30, CentreY, "far");
        layer.AddRange([far, near]);

        var projector = new GroundProjector(cam);
        Assert.True(layer.TryHeadPosition(near, projector, 0, out var hx, out var hy));

        Assert.Same(near, layer.HitTest(cam, hx, hy, 0));
    }

    [Fact]
    public void A_click_in_empty_space_hits_nothing()
    {
        var cam = Cam();
        var layer = new MarkerLayer();
        layer.Add(new MapMarker(CentreX, CentreY, "a"));
        Assert.Null(layer.HitTest(cam, 20, 20, 0));
    }

    [Fact]
    public void Changing_the_markers_raises_exactly_one_change_per_operation()
    {
        var layer = new MarkerLayer();
        int changes = 0;
        layer.Changed += () => changes++;

        layer.Add(new MapMarker(0, 0, "a"));
        Assert.Equal(1, changes);

        layer.AddRange([new MapMarker(1, 1, "b"), new MapMarker(2, 2, "c")]);
        Assert.Equal(2, changes);

        Assert.Equal(1, layer.RemoveById("b"));
        Assert.Equal(3, changes);

        Assert.Equal(0, layer.RemoveById("nothing-here"));
        Assert.Equal(3, changes);                 // a no-op must not ask for a frame

        layer.Clear();
        Assert.Equal(4, changes);

        layer.Clear();
        Assert.Equal(4, changes);                 // clearing an empty layer is also a no-op
    }

    [Fact]
    public void The_pin_mesh_is_a_closed_solid_with_outward_faces()
    {
        var pin = Models.Pin();
        Assert.True(pin.TriangleCount > 50, $"only {pin.TriangleCount} triangles");

        // Every face must point away from the axis or along it, never inward: an inward-facing
        // triangle renders as a hole once back faces are culled.
        var v = pin.Vertices;
        int inward = 0;
        for (int i = 0; i < v.Length; i += MeshBuilder.Stride)
        {
            var px = v[i]; var py = v[i + 1];
            var nx = v[i + 3]; var ny = v[i + 4];
            var radial = Math.Sqrt(px * px + py * py);
            if (radial < 1e-6) continue;                       // on the axis: normal is vertical
            if ((px * nx + py * ny) / radial < -1e-3) inward++;
        }
        Assert.Equal(0, inward);
    }
}
