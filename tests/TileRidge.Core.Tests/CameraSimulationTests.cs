using TileRidge.Camera;
using TileRidge.Scene;
using TileRidge.Terrain;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// Pointing a map view at what a real camera sees.
///
/// The whole of this is one solve — a map camera is described by where it looks and a real one
/// by where it stands — so what these check is that the eye lands exactly where the camera
/// actually is. Everything else follows from that.
/// </summary>
public class CameraSimulationTests
{
    // Somewhere with a real latitude, because metres and map units differ by a factor of about
    // 1.5 here and a solve that forgets to convert passes at the equator and nowhere else.
    private const double X = -13708000;   // Vancouver
    private const double Y = 6318000;

    private static MapCamera View(int w = 1280, int h = 720) =>
        new() { Width = w, Height = h };

    [Theory]
    [InlineData(0.0)]     // level at the horizon
    [InlineData(15.0)]
    [InlineData(45.0)]
    [InlineData(89.0)]    // very nearly straight down
    public void The_eye_ends_up_where_the_camera_actually_stands(double tilt)
    {
        var pose = new MapCameraPose(X, Y, HeightMetres: 6, BearingDegrees: 135, TiltDegrees: tilt);
        var camera = View();
        CameraSimulation.Apply(camera, pose);

        var (ex, ey, ez) = camera.Eye;
        var unitsPerMetre = MercatorElevation.UnitsPerMetre(Y);
        // Within a centimetre on the ground, and a centimetre up.
        Assert.Equal(X, ex, 0.01 * unitsPerMetre);
        Assert.Equal(Y, ey, 0.01 * unitsPerMetre);
        Assert.Equal(6 * unitsPerMetre, ez, 0.01 * unitsPerMetre);
    }

    [Fact]
    public void A_tilt_of_ninety_looks_straight_down_not_at_the_sky()
    {
        // The two angles are measured from opposite ends. Getting that the wrong way round
        // points the view at the sky, and every pixel of it comes back as background.
        var camera = View();
        CameraSimulation.Apply(camera, new MapCameraPose(X, Y, 10, 0, TiltDegrees: 90));
        Assert.Equal(0, camera.Pitch, 3);

        CameraSimulation.Apply(camera, new MapCameraPose(X, Y, 10, 0, TiltDegrees: 0));
        Assert.Equal(MapCamera.PitchCeiling, camera.Pitch, 3);
    }

    [Theory]
    [InlineData(0.0, 0.0, +1.0)]     // north
    [InlineData(90.0, +1.0, 0.0)]    // east
    [InlineData(180.0, 0.0, -1.0)]   // south
    [InlineData(270.0, -1.0, 0.0)]   // west
    public void It_looks_the_way_it_is_pointed(double bearing, double dx, double dy)
    {
        // Measured from the eye to what it looks at, not from the pose to the look-at point:
        // that is the direction the picture actually faces, and it is the one that catches a
        // sign error. MapCamera.Bearing itself turns the other way — 90 there faces west — so
        // a helper that passed a compass heading straight through would point every camera at
        // its own reflection.
        var camera = View();
        CameraSimulation.Apply(camera, new MapCameraPose(X, Y, 6, bearing, TiltDegrees: 20));

        var (ex, ey, _) = camera.Eye;
        var lookX = camera.CenterX - ex;
        var lookY = camera.CenterY - ey;
        var reach = Math.Sqrt(lookX * lookX + lookY * lookY);
        Assert.True(reach > 0, $"bearing {bearing} looked nowhere");
        Assert.Equal(dx, lookX / reach, 2);
        Assert.Equal(dy, lookY / reach, 2);
    }

    [Fact]
    public void Looking_further_down_looks_closer_in()
    {
        double Reach(double tilt)
        {
            var camera = View();
            CameraSimulation.Apply(camera, new MapCameraPose(X, Y, 8, 0, tilt));
            return Math.Abs(camera.CenterY - Y);
        }
        // Steeper is nearer: a camera on a pole looking down sees the ground at its feet.
        Assert.True(Reach(80) < Reach(45), "80 degrees down reached further than 45");
        Assert.True(Reach(45) < Reach(10), "45 degrees down reached further than 10");
    }

    [Fact]
    public void The_ground_under_the_camera_is_carried_through()
    {
        // Elevation matters twice over: a camera eight metres up a pole on a hill is eight
        // metres above that hill, not above sea level.
        var camera = View();
        CameraSimulation.Apply(camera, new MapCameraPose(X, Y, 8, 0, 30), groundMetres: 250);
        var unitsPerMetre = MercatorElevation.UnitsPerMetre(Y);
        Assert.Equal(250 * unitsPerMetre, camera.GroundHeight, 0.01 * unitsPerMetre);
        var (_, _, ez) = camera.Eye;
        Assert.Equal((250 + 8) * unitsPerMetre, ez, 0.05 * unitsPerMetre);
    }

    private static MapShape Band(IReadOnlyList<MapShape> cone) => cone[0];
    private static MapShape Edge(IReadOnlyList<MapShape> cone) => cone[^1];

    [Fact]
    public void The_cone_opens_the_way_the_camera_faces()
    {
        var pose = new MapCameraPose(X, Y, 6, BearingDegrees: 90, TiltDegrees: 20, RangeMetres: 50);
        var cone = CameraSimulation.ViewCone(pose);

        Assert.All(cone.Take(cone.Count - 1), b => Assert.Equal(ShapeKind.Polygon, b.Kind));
        Assert.Equal(ShapeKind.Polyline, Edge(cone).Kind);
        Assert.NotNull(Band(cone).Fill);
        // See-through, or it blots out the map it is drawn on.
        Assert.InRange(Band(cone).Fill!.Value.A, 0.01f, 0.6f);
        // No outline on a band, or every seam between them draws as a line.
        Assert.All(cone.Take(cone.Count - 1), b => Assert.Null(b.Stroke));

        // Everything but the apex is east of a camera facing east.
        foreach (var p in cone.SelectMany(sh => sh.Points))
            Assert.True(p.X >= X - 1e-6, "a point fell west of a camera facing east");
        Assert.Contains(cone.SelectMany(sh => sh.Points), p => p.X > X + 1);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(90.0)]
    [InlineData(200.0)]
    [InlineData(315.0)]
    public void Every_band_is_wound_the_way_the_triangulator_expects(double bearing)
    {
        // Ear clipping assumes counter-clockwise and keeps whatever it managed when it cannot
        // clip, so a band wound the other way draws as nothing. Compass angles run clockwise in
        // map space, which is what makes this easy to get backwards.
        var cone = CameraSimulation.ViewCone(
            new MapCameraPose(X, Y, 6, bearing, 20, RangeMetres: 60));

        foreach (var band in cone.Take(cone.Count - 1))
        {
            var area = 0.0;
            for (var i = 0; i < band.Points.Count; i++)
            {
                var p = band.Points[i];
                var q = band.Points[(i + 1) % band.Points.Count];
                area += p.X * q.Y - q.X * p.Y;
            }
            Assert.True(area > 0, $"{band.Id} at bearing {bearing} is wound clockwise ({area:F1})");
        }
    }

    [Fact]
    public void A_long_reach_is_cut_into_bands_a_drape_can_follow()
    {
        // A draped shape is flat between the points that were draped. One fan running the whole
        // length sinks under rising ground and most of it vanishes — measured on real terrain,
        // the fill died about a fifth of the way out.
        var unitsPerMetre = MercatorElevation.UnitsPerMetre(Y);
        foreach (var range in new[] { 40.0, 160.0, 400.0 })
        {
            var cone = CameraSimulation.ViewCone(
                new MapCameraPose(X, Y, 6, 0, 20, RangeMetres: range), bandMetres: 20);

            var longest = 0.0;
            foreach (var shape in cone)
                for (var i = 1; i < shape.Points.Count; i++)
                {
                    var dx = (shape.Points[i].X - shape.Points[i - 1].X) / unitsPerMetre;
                    var dy = (shape.Points[i].Y - shape.Points[i - 1].Y) / unitsPerMetre;
                    longest = Math.Max(longest, Math.Sqrt(dx * dx + dy * dy));
                }
            // Nothing in it spans much more than one band, arcs included.
            Assert.True(longest < 30, $"at {range} m the longest step is {longest:F0} m");
        }
    }

    [Fact]
    public void A_short_reach_is_still_one_band()
    {
        // The split is there for long wedges; a camera watching a doorway should not pay for it.
        var cone = CameraSimulation.ViewCone(
            new MapCameraPose(X, Y, 3, 0, 40, RangeMetres: 15), bandMetres: 20);
        Assert.Equal(2, cone.Count);   // one band and its outline
    }

    [Fact]
    public void A_wider_picture_makes_a_wider_cone()
    {
        // The wedge comes from the horizontal angle, which is the vertical one widened by the
        // aspect. Drawn from the vertical alone it is noticeably too narrow.
        double Width(double aspect)
        {
            var cone = CameraSimulation.ViewCone(
                new MapCameraPose(X, Y, 6, 0, 20, FieldOfViewDegrees: 50, RangeMetres: 50), aspect);
            var xs = cone.SelectMany(sh => sh.Points).Select(p => p.X).ToList();
            return xs.Max() - xs.Min();
        }
        Assert.True(Width(16.0 / 9.0) > Width(1.0), "a wide picture gave no wider a cone");
        Assert.True(Width(1.0) > Width(0.5), "a tall picture gave no narrower a cone");
    }

    [Fact]
    public void A_camera_at_the_horizon_still_gives_a_view_a_map_can_draw()
    {
        // Tilt 0 is level, where the distance to the look-at point goes to infinity. It has to
        // come out finite and usable rather than as a NaN that quietly blanks the view.
        var camera = View();
        CameraSimulation.Apply(camera, new MapCameraPose(X, Y, 3, 45, TiltDegrees: 0));
        Assert.True(double.IsFinite(camera.CenterX) && double.IsFinite(camera.CenterY));
        Assert.True(double.IsFinite(camera.Resolution) && camera.Resolution > 0);
        Assert.True(camera.Pitch <= MapCamera.PitchCeiling);
    }
}
