using Xunit;
using TileRidge;
using TileRidge.Camera;
using TileRidge.Geo;
using TileRidge.Tiles;
using BruTile.Predefined;

namespace TileRidge.Core.Tests;

/// <summary>
/// Holding the map inside one rectangle of the world.
///
/// The interesting cases are the ways out of it rather than the setting of it: the camera's
/// centre, resolution and viewport size are all public and written from a dozen places — the
/// drag, the wheel, the animator, the search, the perspective presets and every sample — so
/// what has to be true is that none of those can leave the rectangle, not that one of them
/// checks.
/// </summary>
public class MapBoundsTests
{
    private static readonly MapBounds Toronto = MapBounds.Around(-79.3832, 43.6532, 30);

    private static TileRidgeEngine Bounded(double resolution = 20)
    {
        var e = new TileRidgeEngine();
        e.Camera.Width = 900; e.Camera.Height = 600;
        var mid = GeoJson.ToMercator(-79.3832, 43.6532);
        e.Camera.CenterX = mid.X; e.Camera.CenterY = mid.Y;
        e.Camera.Resolution = resolution;
        e.Camera.Bounds = Toronto;
        return e;
    }

    private static bool Inside(MapCamera c)
    {
        var (x0, y0, x1, y1) = Toronto.ToProjected();
        var halfX = c.Resolution * c.Width / 2;
        var halfY = c.Resolution * c.Height / 2;
        return c.CenterX - halfX >= x0 - 1 && c.CenterX + halfX <= x1 + 1
            && c.CenterY - halfY >= y0 - 1 && c.CenterY + halfY <= y1 + 1;
    }

    [Fact]
    public void Dragging_at_the_edge_does_not_leave_the_rectangle()
    {
        var e = Bounded();
        // A hundred drags all the same way: far more than the rectangle is wide.
        for (var i = 0; i < 100; i++) e.Drag((450, 300), (450 - 400, 300));
        Assert.True(Inside(e.Camera), $"dragged out to {e.Camera.CenterX}, {e.Camera.CenterY}");

        for (var i = 0; i < 100; i++) e.Drag((450, 300), (450, 300 - 400));
        Assert.True(Inside(e.Camera), "dragged out northward");
    }

    [Fact]
    public void Zooming_out_stops_when_the_rectangle_fills_the_view()
    {
        var e = Bounded();
        for (var i = 0; i < 60; i++) e.ZoomAt(2.0, 450, 300);
        Assert.True(Inside(e.Camera), $"zoomed out to {e.Camera.Resolution} m/px");

        // And zooming in is untouched: the limit is on seeing past the edge, not on detail.
        var wide = e.Camera.Resolution;
        for (var i = 0; i < 10; i++) e.ZoomAt(0.5, 450, 300);
        Assert.True(e.Camera.Resolution < wide);
        Assert.True(Inside(e.Camera));
    }

    [Fact]
    public void Setting_the_centre_outside_it_directly_is_pulled_back()
    {
        // The search box, the go-to list and the camera animator all do exactly this.
        var e = Bounded();
        var sydney = GeoJson.ToMercator(151.2093, -33.8688);
        e.Camera.CenterX = sydney.X;
        e.Camera.CenterY = sydney.Y;
        Assert.True(Inside(e.Camera), "set straight to Sydney and stayed there");
    }

    [Fact]
    public void A_window_growing_under_a_fixed_resolution_is_held_too()
    {
        // The renderer writes Width and Height every frame. A resolution that showed only
        // Toronto in a small window shows the lake and half of Buffalo in a large one.
        var e = Bounded(resolution: 30);
        e.Camera.Width = 6000;
        e.Camera.Height = 4000;
        Assert.True(Inside(e.Camera), $"after resize: {e.Camera.Resolution} m/px");
    }

    [Fact]
    public void Setting_the_bounds_asks_for_a_frame()
    {
        // Every host draws on demand. Without this the camera moves inside the rectangle and
        // nothing redraws, so the property looks dead until something else happens to move the
        // map — which is exactly how it behaved in the browser the first time it was driven.
        var e = new TileRidgeEngine();
        e.Camera.Width = 900; e.Camera.Height = 600;
        var asked = 0;
        e.InvalidateRequested += () => asked++;
        e.Camera.Bounds = Toronto;
        Assert.True(asked > 0, "setting the bounds should ask for a frame");

        asked = 0;
        e.Camera.Bounds = null;
        Assert.True(asked > 0, "clearing them should too");
    }

    [Fact]
    public void Clearing_the_bounds_gives_the_world_back()
    {
        var e = Bounded();
        e.Camera.Bounds = null;
        var sydney = GeoJson.ToMercator(151.2093, -33.8688);
        e.Camera.CenterX = sydney.X;
        e.Camera.CenterY = sydney.Y;
        Assert.Equal(sydney.X, e.Camera.CenterX, 3);
        Assert.Equal(sydney.Y, e.Camera.CenterY, 3);
    }

    [Fact]
    public void No_tile_outside_the_rectangle_is_ever_selected()
    {
        // The camera clamp alone is not enough. At a tilt the ground runs to the horizon and
        // the selection footprint reaches well past the face-on view, so without this a band of
        // the next city is fetched and drawn along the far edge.
        var e = Bounded(resolution: 40);
        e.Camera.Pitch = 60;
        for (var i = 0; i < 40; i++) e.Drag((450, 300), (450, 300 - 300));   // up against the north edge

        var schema = new GlobalSphericalMercator();
        var selected = TilePyramid.Select(e.Camera, schema, e.TileOptions);
        Assert.NotEmpty(selected);

        var outside = selected.Where(t =>
            !Toronto.Intersects(t.Extent.MinX, t.Extent.MinY, t.Extent.MaxX, t.Extent.MaxY)).ToList();
        Assert.True(outside.Count == 0,
            $"{outside.Count} of {selected.Count} selected tiles lie outside the rectangle");
    }

    [Fact]
    public void The_drawn_edge_overhangs_the_rectangle_by_at_most_one_tile()
    {
        // A tile that straddles the edge is kept whole, because dropping it would leave a gap
        // along the inside of the boundary instead. So the map reaches a little past the line
        // asked for, and this says how far: the number belongs in the documentation, not in a
        // comment, because a caller choosing a rectangle needs to know what they will see.
        var e = Bounded(resolution: 8);
        e.Camera.Pitch = 60;
        for (var i = 0; i < 60; i++) e.Drag((450, 300), (450, 300 - 200));

        var schema = new GlobalSphericalMercator();
        var selected = TilePyramid.Select(e.Camera, schema, e.TileOptions);
        Assert.NotEmpty(selected);

        var (x0, y0, x1, y1) = Toronto.ToProjected();
        double worst = 0;
        foreach (var t in selected)
        {
            worst = Math.Max(worst, Math.Max(x0 - t.Extent.MinX, t.Extent.MaxX - x1));
            worst = Math.Max(worst, Math.Max(y0 - t.Extent.MinY, t.Extent.MaxY - y1));
        }
        var span = x1 - x0;
        // A tenth of the rectangle. Not nothing, and the whole point of measuring it: for a
        // 30 km box that is a couple of kilometres of map past the edge, which is a street or
        // two at a tilt and would be most of a small site.
        Assert.InRange(worst / span, 0, 0.10);
    }

    [Fact]
    public void Around_makes_a_square_on_the_ground_rather_than_in_degrees()
    {
        // Degrees of longitude are shorter at 43 north than at the equator, so a square in
        // degrees is a letterbox on the ground.
        var b = MapBounds.Around(-79.3832, 43.6532, 30);
        var (x0, y0, x1, y1) = b.ToProjected();
        var width = x1 - x0;
        var height = y1 - y0;
        // Mercator stretches north-south by the same factor it stretches east-west at a given
        // latitude, so a ground square is a square in projected metres as well.
        Assert.InRange(width / height, 0.95, 1.05);
        // And about 30 km across once the Mercator scale at this latitude is taken out.
        var ground = width * Math.Cos(43.6532 * Math.PI / 180) / 1000;
        Assert.InRange(ground, 28, 32);
    }
}
