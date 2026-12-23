using BruTile;
using BruTile.Predefined;
using SkiaSharp;
using TileRidge.Overlays;
using TileRidge.Tiles;
using Xunit;

namespace TileRidge.Tests;

/// <summary>
/// A picture pinned to the ground. It is served as tiles, so it can be checked the way a tile
/// source is checked - ask for a tile and look at the pixels that come back - without a window,
/// a graphics card or a frame.
/// </summary>
public class GroundImageTests
{
    private static readonly GlobalSphericalMercator Schema = new();

    /// <summary>The single tile that is the whole world, which makes the arithmetic plain.</summary>
    private static TileInfo WorldTile()
    {
        var e = Schema.Extent;
        return new TileInfo { Index = new TileIndex(0, 0, 0), Extent = e };
    }

    private static SKImage Solid(SKColor colour, int size = 8)
    {
        var info = new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(colour);
        return surface.Snapshot();
    }

    private static SKBitmap Decode(byte[] png) => SKBitmap.Decode(png);

    [Fact]
    public async Task A_picture_over_the_north_east_quarter_of_the_world_lands_in_the_north_east_quarter_of_the_tile()
    {
        using var source = new GroundImageSource(Schema);
        // Longitude 0 to 180 and latitude 0 to the top of Mercator is exactly a quarter of the
        // world, in the corner a reader would call top right.
        source.Add(GroundImage.FromLonLatBox(Solid(SKColors.Red), 0, 0, 180, 85.0511287798066));

        var png = await source.GetTileAsync(WorldTile(), default);
        Assert.NotNull(png);
        using var tile = Decode(png!);
        Assert.Equal(256, tile.Width);

        // Well inside each quarter, so a pixel of rounding at the seam cannot decide the test.
        Assert.Equal(SKColors.Red, tile.GetPixel(200, 60));     // north east: the picture
        Assert.Equal(0, tile.GetPixel(60, 60).Alpha);           // north west: nothing
        Assert.Equal(0, tile.GetPixel(200, 200).Alpha);         // south east: nothing
        Assert.Equal(0, tile.GetPixel(60, 200).Alpha);          // south west: nothing
    }

    [Fact]
    public async Task A_tile_the_picture_does_not_reach_is_not_drawn_at_all()
    {
        using var source = new GroundImageSource(Schema);
        source.Add(GroundImage.FromLonLatBox(Solid(SKColors.Red), 0, 0, 10, 10));

        // The western hemisphere at level 1 cannot see a picture in the eastern one.
        var west = new TileInfo
        {
            Index = new TileIndex(0, 1, 1),
            Extent = new Extent(Schema.Extent.MinX, 0, 0, Schema.Extent.MaxY),
        };
        // Null, not a transparent tile: an empty tile would cost a texture and a draw every
        // frame for as long as it stayed resident.
        Assert.Null(await source.GetTileAsync(west, default));
        Assert.Equal(1, source.EmptyCount);
    }

    [Fact]
    public async Task Opacity_lets_the_map_through()
    {
        using var source = new GroundImageSource(Schema);
        var image = GroundImage.FromLonLatBox(Solid(SKColors.Red), -180, -85.0511287798066, 180, 85.0511287798066);
        image.Opacity = 0.5f;
        source.Add(image);

        using var tile = Decode((await source.GetTileAsync(WorldTile(), default))!);
        var pixel = tile.GetPixel(128, 128);
        Assert.InRange(pixel.Alpha, 120, 136);
    }

    [Fact]
    public async Task A_picture_that_is_switched_off_draws_nothing()
    {
        using var source = new GroundImageSource(Schema);
        var image = GroundImage.FromLonLatBox(Solid(SKColors.Red), -180, -85.05, 180, 85.05);
        image.Visible = false;
        source.Add(image);
        Assert.Null(await source.GetTileAsync(WorldTile(), default));
    }

    [Fact]
    public async Task The_higher_z_order_is_on_top()
    {
        using var source = new GroundImageSource(Schema);
        source.Add(new GroundImage(Solid(SKColors.Blue),
            GroundImage.FromLonLatBox(Solid(SKColors.Blue), -180, -85.05, 180, 85.05).Corners)
        { Id = "over", ZOrder = 5 });
        source.Add(new GroundImage(Solid(SKColors.Red),
            GroundImage.FromLonLatBox(Solid(SKColors.Red), -180, -85.05, 180, 85.05).Corners)
        { Id = "under", ZOrder = 1 });

        using var tile = Decode((await source.GetTileAsync(WorldTile(), default))!);
        // Added second but ordered first, so blue wins wherever they overlap.
        Assert.Equal(SKColors.Blue, tile.GetPixel(128, 128));
    }

    [Fact]
    public void Changing_the_pictures_says_so()
    {
        using var source = new GroundImageSource(Schema);
        var changes = 0;
        source.Changed += () => changes++;

        var image = GroundImage.FromLonLatBox(Solid(SKColors.Red), 0, 0, 1, 1);
        source.Add(image);
        Assert.Equal(1, changes);
        Assert.True(source.Remove(image));
        Assert.Equal(2, changes);
        Assert.False(source.Remove(image));
        Assert.Equal(2, changes);     // removing what is not there changes nothing
    }

    [Fact]
    public void Adding_a_picture_makes_the_engine_draw_its_tiles_again()
    {
        using var engine = new TileRidgeEngine();
        using var source = new GroundImageSource(Schema);
        engine.SetVectorSource(source);

        var frames = 0;
        engine.InvalidateRequested += () => frames++;
        source.Add(GroundImage.FromLonLatBox(Solid(SKColors.Red), 0, 0, 1, 1));
        Assert.True(frames > 0, "the engine never heard that the pictures changed");
    }

    [Fact]
    public async Task Four_corners_place_the_picture_corner_for_corner()
    {
        // A picture turned forty-five degrees: its top-left corner is at the top of the box, its
        // top-right at the right, and so on. The middle of the tile is inside it; the corners of
        // the tile are not.
        using var source = new GroundImageSource(Schema);
        const double h = 60.0;
        source.Add(GroundImage.FromLonLatCorners(Solid(SKColors.Lime),
            topLeft: (0, h), topRight: (120, 0), bottomRight: (0, -h), bottomLeft: (-120, 0)));

        using var tile = Decode((await source.GetTileAsync(WorldTile(), default))!);
        Assert.Equal(SKColors.Lime, tile.GetPixel(128, 128));
        Assert.Equal(0, tile.GetPixel(4, 4).Alpha);
        Assert.Equal(0, tile.GetPixel(252, 252).Alpha);
    }

    [Fact]
    public void A_picture_needs_exactly_four_corners()
    {
        using var image = Solid(SKColors.Red);
        Assert.Throws<ArgumentException>(() => new GroundImage(image, [new Mapsui.MPoint(0, 0)], ownsImage: false));
    }

    [Fact]
    public void Bytes_that_are_not_a_picture_are_refused_rather_than_drawn_as_nothing()
    {
        Assert.Throws<ArgumentException>(() =>
            GroundImage.FromBytes(new byte[] { 1, 2, 3, 4 }, 0, 0, 1, 1));
    }

    // ---- composing ----------------------------------------------------------

    [Fact]
    public async Task Two_sources_in_one_slot_draw_one_over_the_other()
    {
        var under = new GroundImageSource(Schema);
        under.Add(GroundImage.FromLonLatBox(Solid(SKColors.Red), -180, -85.05, 180, 85.05));
        var over = new GroundImageSource(Schema);
        // Only the eastern half, so the western half still shows what is under it.
        over.Add(GroundImage.FromLonLatBox(Solid(SKColors.Blue), 0, -85.05, 180, 85.05));

        using var composite = new CompositeTileSource(under, over);
        using var tile = Decode((await composite.GetTileAsync(WorldTile(), default))!);
        Assert.Equal(SKColors.Red, tile.GetPixel(60, 128));
        Assert.Equal(SKColors.Blue, tile.GetPixel(200, 128));
    }

    [Fact]
    public void A_composite_passes_on_that_one_of_its_sources_changed()
    {
        var images = new GroundImageSource(Schema);
        using var composite = new CompositeTileSource(images);
        var changes = 0;
        composite.Changed += () => changes++;
        images.Add(GroundImage.FromLonLatBox(Solid(SKColors.Red), 0, 0, 1, 1));
        Assert.Equal(1, changes);
    }

    [Fact]
    public void A_composite_needs_something_to_compose()
    {
        Assert.Throws<ArgumentException>(() => new CompositeTileSource());
    }
}
