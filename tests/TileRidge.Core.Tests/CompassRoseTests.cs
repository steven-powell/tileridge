using Mapsui.Nts;
using TileRidge.Camera;
using TileRidge.Overlays;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// The compass rose, as geometry rather than as pixels.
///
/// The thing that goes wrong is its size. Sized from the visible ground it looks right on a plan
/// view and swells to tens of kilometres across as the camera leans over, because a tilted view's
/// extent runs to the horizon. That is invisible in a render check taken at one pitch, and it is
/// exactly what these measure.
/// </summary>
public class CompassRoseTests
{
    private static MapCamera Camera(double pitch) => new()
    {
        Width = 900,
        Height = 600,
        Resolution = 20,
        CenterX = 543_000,          // Amsterdam, where latitude is not the equator
        CenterY = 6_865_000,
        Projection = ProjectionMode.Perspective,
        Pitch = pitch,
        Bearing = 0,
    };

    /// <summary>How far the furthest point of the rose is from the view centre, in map units.</summary>
    private static double Reach(MapCamera camera)
    {
        double far = 0;
        foreach (var f in CompassRose.For(camera))
        {
            var e = f.Extent;
            if (e is null) continue;
            foreach (var (x, y) in new[] { (e.MinX, e.MinY), (e.MaxX, e.MaxY) })
                far = Math.Max(far, Math.Sqrt(Math.Pow(x - camera.CenterX, 2)
                                            + Math.Pow(y - camera.CenterY, 2)));
        }
        return far;
    }

    [Fact]
    public void Leaning_the_camera_over_does_not_change_how_big_the_rose_is()
    {
        var flat = Reach(Camera(0));
        var tilted = Reach(Camera(60));
        Assert.True(flat > 0, "the rose should have some size at all");
        // Sized from the visible ground these differ by a factor of several; sized from the
        // resolution at the view centre they are the same number.
        Assert.Equal(flat, tilted, 6);
    }

    [Fact]
    public void The_rose_is_a_sensible_fraction_of_the_window()
    {
        // 600 pixels of height at 20 units a pixel is 12,000 units of ground. The rose reaches
        // the letters at 1.17 of its radius, so it has to stay well inside half of that or they
        // are drawn off the frame -- which is how the first version of this looked wrong.
        var reach = Reach(Camera(0));
        Assert.InRange(reach, 12_000 * 0.15, 12_000 * 0.45);
    }

    [Fact]
    public void It_scales_with_the_resolution_and_with_the_window()
    {
        var one = Reach(Camera(0));

        var zoomedIn = Camera(0);
        zoomedIn.Resolution = 5;
        Assert.Equal(one / 4, Reach(zoomedIn), 3);

        var narrow = Camera(0);
        narrow.Height = 300;
        Assert.Equal(one / 2, Reach(narrow), 3);
    }

    [Fact]
    public void A_camera_with_no_size_yet_draws_nothing()
    {
        var blank = new MapCamera { Width = 0, Height = 0, Resolution = 20 };
        Assert.Empty(CompassRose.For(blank));
    }

    [Fact]
    public void The_rose_is_built_from_polygons_lines_labels_and_a_symbol()
    {
        // The switch that turns this on is the one demonstrating that Mapsui's style renderers
        // reach the map, so it is worth knowing that more than one of them is exercised.
        var features = CompassRose.For(Camera(0)).ToList();
        Assert.Equal(16, features.Count(f => f is GeometryFeature g && g.Geometry is NetTopologySuite.Geometries.Polygon));
        Assert.Equal(2, features.Count(f => f is GeometryFeature g && g.Geometry is NetTopologySuite.Geometries.LineString));
        // Four letters and the hub.
        Assert.Equal(5, features.Count(f => f is Mapsui.Layers.PointFeature));
    }

    // ---- following the view -------------------------------------------------------------

    /// <summary>
    /// Where the layer's features are centred, as the mean of their extents.
    /// </summary>
    private static (double X, double Y) CentreOf(Mapsui.Layers.MemoryLayer layer)
    {
        double sx = 0, sy = 0; var n = 0;
        foreach (var f in layer.Features)
        {
            var e = f.Extent;
            if (e is null) continue;
            sx += (e.MinX + e.MaxX) / 2; sy += (e.MinY + e.MaxY) / 2; n++;
        }
        return n == 0 ? (0, 0) : (sx / n, sy / n);
    }

    private static Mapsui.Layers.MemoryLayer LayerOf(TileRidge.Overlays.CompassRoseLayer rose) =>
        (Mapsui.Layers.MemoryLayer)rose.Map.Layers.First();

    [Fact]
    public void The_rose_follows_the_view_rather_than_staying_where_it_was_switched_on()
    {
        // Mapsui walks a Features sequence once, when it is set, and never again -- proved by
        // handing MemoryLayer a counting iterator. So a rose handed over directly stays where
        // the camera was. This is the class that stops that happening.
        using var engine = new TileRidgeEngine();
        engine.Camera.Width = 900; engine.Camera.Height = 600;
        engine.Camera.Resolution = 20;
        engine.Camera.CenterX = 543_000; engine.Camera.CenterY = 6_865_000;

        using var rose = new TileRidge.Overlays.CompassRoseLayer(engine);
        var before = CentreOf(LayerOf(rose));
        Assert.Equal(543_000, before.X, 0);

        // Half a screen east, which is far past a third of the rose's radius.
        engine.Camera.CenterX += 900 * 20 * 0.5;
        engine.RaiseViewChangedForTest();

        var after = CentreOf(LayerOf(rose));
        Assert.Equal(engine.Camera.CenterX, after.X, 0);
        Assert.True(rose.Rebuilds >= 2, $"it should have been rebuilt, but was built {rose.Rebuilds} time(s)");
    }

    [Fact]
    public void A_nudge_does_not_rebuild_it()
    {
        // Each rebuild throws away the rendered vector tiles, and Mapsui's Skia renderer draws
        // them again. A rose that rebuilt on every frame of a drag would be worse than one that
        // did not follow at all.
        using var engine = new TileRidgeEngine();
        engine.Camera.Width = 900; engine.Camera.Height = 600;
        engine.Camera.Resolution = 20;
        engine.Camera.CenterX = 543_000; engine.Camera.CenterY = 6_865_000;

        using var rose = new TileRidge.Overlays.CompassRoseLayer(engine);
        var built = rose.Rebuilds;

        // The radius is 0.16 of 600 pixels at 20 units each, so 1,920 units; a third of that is
        // 640. Ten nudges of fifty units each stay inside it.
        for (var i = 0; i < 10; i++)
        {
            engine.Camera.CenterX += 50;
            engine.RaiseViewChangedForTest();
        }
        Assert.Equal(built, rose.Rebuilds);

        // And one more that crosses it does rebuild.
        engine.Camera.CenterX += 900;
        engine.RaiseViewChangedForTest();
        Assert.Equal(built + 1, rose.Rebuilds);
    }

    [Fact]
    public void Disposing_it_stops_it_following()
    {
        using var engine = new TileRidgeEngine();
        engine.Camera.Width = 900; engine.Camera.Height = 600;
        engine.Camera.Resolution = 20;
        engine.Camera.CenterX = 543_000; engine.Camera.CenterY = 6_865_000;

        var rose = new TileRidge.Overlays.CompassRoseLayer(engine);
        var built = rose.Rebuilds;
        rose.Dispose();

        engine.Camera.CenterX += 100_000;
        engine.RaiseViewChangedForTest();
        Assert.Equal(built, rose.Rebuilds);
    }

    [Fact]
    public void North_is_the_only_red_point_and_it_points_north()
    {
        var camera = Camera(0);
        var features = CompassRose.For(camera).ToList();

        // The two halves of the north point are the only red geometry, and both lie north of
        // the centre. Everything else is white or slate.
        var red = features.OfType<GeometryFeature>()
            .Where(f => f.Styles.OfType<Mapsui.Styles.VectorStyle>()
                         .Any(v => v.Fill is { Color: { } c } && c.R > 140 && c.G < 100 && c.B < 100))
            .ToList();
        Assert.Equal(2, red.Count);
        foreach (var f in red)
            Assert.True(f.Extent!.MaxY > camera.CenterY,
                $"a red half should reach north of the centre, but stops at {f.Extent.MaxY}");
    }
}
