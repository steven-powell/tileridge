using Mapsui;
using TileRidge.Camera;
using TileRidge.Geo;
using Xunit;

namespace TileRidge.Tests;

/// <summary>
/// Framing an area, and telling an application when the view moved. Both exist for a host that
/// draws its own things over the map and has to keep them in step with it.
/// </summary>
public class ViewAndFitTests
{
    private static TileRidgeEngine Sized(double w = 1280, double h = 720, double pitch = 0)
    {
        var engine = new TileRidgeEngine();
        engine.Camera.Width = w;
        engine.Camera.Height = h;
        engine.Camera.MaxPitch = 85;
        engine.Camera.Pitch = pitch;
        engine.Camera.CenterX = 0;
        engine.Camera.CenterY = 0;
        engine.Camera.Resolution = 10000;
        return engine;
    }

    private static MRect LonLatRect(double lon1, double lat1, double lon2, double lat2)
    {
        var a = GeoJson.ToMercator(Math.Min(lon1, lon2), Math.Min(lat1, lat2));
        var b = GeoJson.ToMercator(Math.Max(lon1, lon2), Math.Max(lat1, lat2));
        return new MRect(a.X, a.Y, b.X, b.Y);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(30.0)]
    [InlineData(55.0)]
    [InlineData(70.0)]
    public void FitTo_puts_every_corner_of_the_area_on_screen(double pitch)
    {
        using var engine = Sized(pitch: pitch);
        // A property-sized block in Toronto: about 400 m across.
        var rect = LonLatRect(-79.3880, 43.6410, -79.3830, 43.6445);

        Assert.True(engine.FitTo(rect));

        var projector = new GroundProjector(engine.Camera);
        foreach (var (x, y) in new[]
                 {
                     (rect.MinX, rect.MinY), (rect.MaxX, rect.MinY),
                     (rect.MaxX, rect.MaxY), (rect.MinX, rect.MaxY),
                 })
        {
            var (sx, sy, visible) = projector.ToScreen(x, y);
            Assert.True(visible, $"corner ({x:F0},{y:F0}) is not on screen at pitch {pitch}");
            Assert.InRange(sx, 0, engine.Camera.Width);
            Assert.InRange(sy, 0, engine.Camera.Height);
        }
    }

    [Fact]
    public void FitTo_fills_the_window_rather_than_merely_containing_the_area()
    {
        using var engine = Sized();
        var rect = LonLatRect(-79.3880, 43.6410, -79.3830, 43.6445);
        engine.FitTo(rect, paddingFraction: 0.05);

        // Zooming one more step in has to push a corner out, or the fit was not tight.
        var tight = engine.Camera.Resolution;
        engine.Camera.Resolution = tight * 0.75;
        var projector = new GroundProjector(engine.Camera);
        var outside = 0;
        foreach (var (x, y) in new[]
                 {
                     (rect.MinX, rect.MinY), (rect.MaxX, rect.MinY),
                     (rect.MaxX, rect.MaxY), (rect.MinX, rect.MaxY),
                 })
        {
            var (sx, sy, visible) = projector.ToScreen(x, y);
            if (!visible || sx < 0 || sx > engine.Camera.Width || sy < 0 || sy > engine.Camera.Height) outside++;
        }
        Assert.True(outside > 0, "the area still fitted a quarter closer in, so FitTo left the view too far out");
    }

    [Fact]
    public void FitTo_centres_on_the_area_whatever_the_bearing()
    {
        using var engine = Sized();
        engine.Camera.Bearing = 143;
        var rect = LonLatRect(10.0, 50.0, 10.2, 50.1);
        Assert.True(engine.FitTo(rect));
        Assert.Equal(rect.Centroid.X, engine.Camera.CenterX, 1);
        Assert.Equal(rect.Centroid.Y, engine.Camera.CenterY, 1);
    }

    [Fact]
    public void FitToLonLat_takes_its_corners_in_any_order()
    {
        using var a = Sized();
        using var b = Sized();
        Assert.True(a.FitToLonLat(-79.388, 43.641, -79.383, 43.6445));
        Assert.True(b.FitToLonLat(-79.383, 43.6445, -79.388, 43.641));
        Assert.Equal(a.Camera.CenterX, b.Camera.CenterX, 3);
        Assert.Equal(a.Camera.Resolution, b.Camera.Resolution, 6);
    }

    [Fact]
    public void FitTo_refuses_an_empty_area_and_a_window_with_no_size()
    {
        using var engine = Sized();
        Assert.False(engine.FitTo(new MRect(5, 5, 5, 5)));

        // A control that has not been laid out yet. The camera starts at 1x1, not 0x0, so this
        // is the state a host is actually in before its first measure pass.
        using var unsized = new TileRidgeEngine();
        unsized.Camera.Width = 0;
        unsized.Camera.Height = 0;
        Assert.False(unsized.FitTo(LonLatRect(-79.388, 43.641, -79.383, 43.6445)));
    }

    [Fact]
    public void A_view_differs_from_another_only_when_the_difference_would_show()
    {
        var a = new CameraView(1000, 2000, 10, 30, 45, 800, 600);
        Assert.False(a.DiffersFrom(a));
        // Half a pixel of pan is nothing; two pixels is something.
        Assert.False(a.DiffersFrom(a with { CenterX = 1000.5 }));
        Assert.True(a.DiffersFrom(a with { CenterX = 1020 }));
        Assert.True(a.DiffersFrom(a with { Resolution = 10.1 }));
        Assert.True(a.DiffersFrom(a with { BearingDegrees = 30.5 }));
        Assert.True(a.DiffersFrom(a with { PitchDegrees = 46 }));
        Assert.True(a.DiffersFrom(a with { HeightPixels = 601 }));
    }

    [Fact]
    public void A_view_reports_where_it_is_in_longitude_and_latitude()
    {
        var mercator = GeoJson.ToMercator(-79.3832, 43.6426);
        var view = new CameraView(mercator.X, mercator.Y, 1.2, 0, 0, 800, 600);
        var (lon, lat) = view.CentreLonLat;
        Assert.Equal(-79.3832, lon, 6);
        Assert.Equal(43.6426, lat, 6);
        // One map unit is less than a metre this far north, so a pixel covers less ground than
        // the resolution says.
        Assert.True(view.MetresPerPixel < view.Resolution);
    }
}
