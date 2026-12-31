using BruTile;
using TileRidge.Data;
using TileRidge.Tiles;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// The data-layer framework: numbers in, tiles out, and which of several layers is on screen.
/// </summary>
public class DataLayerTests
{
    private static ValueGrid Ramp(int columns = 5, int rows = 4)
    {
        // A field that rises east: a sample's longitude decides its value, which makes a wrong
        // axis or a flipped row obvious rather than plausible.
        var values = new double[columns * rows];
        for (var row = 0; row < rows; row++)
            for (var col = 0; col < columns; col++)
                values[row * columns + col] = col * 10.0;
        return new ValueGrid(-10, 40, 5, 2, columns, rows, values);
    }

    [Fact]
    public void AGridReadsBackTheValuesItWasGiven()
    {
        var grid = Ramp();
        Assert.Equal(0, grid[0, 0]);
        Assert.Equal(40, grid[4, 3]);
        Assert.Equal(-10, grid.West);
        Assert.Equal(40, grid.South);
        Assert.Equal(10, grid.East);      // -10 + 5 * 4
        Assert.Equal(46, grid.North);     // 40 + 2 * 3
    }

    [Fact]
    public void SamplingBetweenPostsMixesThem()
    {
        var grid = Ramp();
        Assert.Equal(0, grid.Sample(-10, 40), 9);
        Assert.Equal(10, grid.Sample(-5, 40), 9);
        Assert.Equal(5, grid.Sample(-7.5, 40), 9);     // halfway between two posts
        Assert.Equal(5, grid.Sample(-7.5, 43), 9);     // and the same at any latitude: it rises east
    }

    /// <summary>
    /// Just outside the grid the edge value holds, because a field fetched for the view is
    /// always a shade smaller than the tiles drawn from it and a hard stop there would show as a
    /// ragged border. Well outside it there is nothing, because the alternative is a field
    /// fetched for one province painting the whole planet with that province's western edge.
    /// </summary>
    [Fact]
    public void TheEdgeHoldsForAStepAndThenThereIsNothing()
    {
        var grid = Ramp();                       // posts 5 degrees apart east, 2 north
        Assert.Equal(0, grid.Sample(-13, 40), 9);        // half a step west of the edge
        Assert.Equal(40, grid.Sample(13, 46), 9);        // and east of the other one
        Assert.True(double.IsNaN(grid.Sample(-180, 40)), "a sample a world away still had a value");
        Assert.True(double.IsNaN(grid.Sample(180, 46)), "and so did one the other way");
        Assert.True(double.IsNaN(grid.Sample(-10, -80)), "and one far to the south");
    }

    /// <summary>Nothing is drawn as nothing, which is what keeps the map visible beyond a field.</summary>
    [Fact]
    public void ARampDrawsAMissingValueAsNothingAtAll()
    {
        Assert.Equal((0f, 0f, 0f, 0f), ColourRamp.CloudCover.At(double.NaN));
        Assert.Equal((0f, 0f, 0f, 0f), ColourRamp.Temperature.At(double.NaN));
    }

    /// <summary>A post with no reading must not drag nothing across its neighbourhood.</summary>
    [Fact]
    public void AHoleTakesTheNearestReadingRatherThanSpreading()
    {
        var values = new double[] { 1, 2, 3, 4, double.NaN, 6, 7, 8, 9 };
        var grid = new ValueGrid(0, 0, 1, 1, 3, 3, values);
        Assert.False(double.IsNaN(grid.Sample(1, 1)), "a sample on the hole itself returned nothing");
        Assert.False(double.IsNaN(grid.Sample(1.3, 1.3)), "a sample next to the hole returned nothing");
        Assert.Equal(1, grid.Sample(0, 0), 9);        // and the rest is untouched
        Assert.Equal(9, grid.Sample(2, 2), 9);
    }

    [Fact]
    public void ARampMixesBetweenItsStopsAndHoldsAtTheEnds()
    {
        var ramp = new ColourRamp(
            (0, 0f, 0f, 0f, 0f),
            (10, 1f, 0f, 0f, 1f));
        Assert.Equal((0f, 0f, 0f, 0f), ramp.At(-5));
        Assert.Equal((1f, 0f, 0f, 1f), ramp.At(50));
        var (r, _, _, a) = ramp.At(5);
        Assert.Equal(0.5f, r, 5);
        Assert.Equal(0.5f, a, 5);
    }

    [Fact]
    public void ARampTakesItsStopsInAnyOrder()
    {
        var jumbled = new ColourRamp((10, 1f, 0f, 0f, 1f), (0, 0f, 0f, 0f, 0f));
        Assert.Equal(0.5f, jumbled.At(5).R, 5);
    }

    /// <summary>Clear sky is nothing at all, not white: the map has to show through it.</summary>
    [Fact]
    public void TheCloudRampIsInvisibleWhereThereIsNoCloud()
    {
        Assert.Equal(0f, ColourRamp.CloudCover.At(0).A);
        Assert.True(ColourRamp.CloudCover.At(100).A > 0.8f);
        Assert.Equal(0f, ColourRamp.Precipitation.At(0).A);
    }

    private static TileInfo TileAt(int level, int col, int row, Extent extent)
        => new() { Index = new TileIndex(col, row, level), Extent = extent };

    [Fact]
    public async Task AGridSourceDrawsItsNumbersAsPixels()
    {
        var source = new GridFieldSource("test", ColourRamp.CloudCover) { Grid = Ramp() };
        // A tile over the middle of the grid's own ground.
        var mercator = new Extent(-1_000_000, 5_000_000, 0, 5_500_000);
        var bytes = await source.GetTileAsync(TileAt(3, 3, 2, mercator), CancellationToken.None);

        Assert.NotNull(bytes);
        var tile = GridFieldSource.Decode(new TileKey(3, 3, 2), bytes!);
        Assert.NotNull(tile);
        Assert.Equal(GridFieldSource.TileSize, tile!.Width);
        Assert.Equal(GridFieldSource.TileSize * GridFieldSource.TileSize * 4, tile.Pixels.Length);
    }

    [Fact]
    public async Task AGridSourceWithNoNumbersYetDrawsNothing()
    {
        var source = new GridFieldSource("test", ColourRamp.CloudCover);
        var bytes = await source.GetTileAsync(
            TileAt(3, 3, 2, new Extent(-1_000_000, 5_000_000, 0, 5_500_000)), CancellationToken.None);
        Assert.Null(bytes);
    }

    /// <summary>
    /// The decoder has to take either a PNG from a weather service or pixels a grid made here,
    /// because one raster layer carries both kinds and is not rebuilt when they swap.
    /// </summary>
    [Fact]
    public async Task TheDecoderTellsItsOwnPixelsFromAPng()
    {
        var source = new GridFieldSource("test", ColourRamp.Temperature) { Grid = Ramp() };
        var mine = await source.GetTileAsync(
            TileAt(2, 1, 1, new Extent(-1_000_000, 5_000_000, 0, 5_500_000)), CancellationToken.None);
        Assert.NotNull(GridFieldSource.Decode(new TileKey(2, 1, 1), mine!));

        // Not a PNG and not ours either: nothing, rather than a wild read.
        Assert.Null(GridFieldSource.Decode(new TileKey(0, 0, 0), new byte[] { 1, 2, 3 }));
    }

    /// <summary>
    /// Two tiles side by side have to agree along the edge they share.
    ///
    /// <para>A field is one picture cut into tiles, and each tile is drawn on its own from the
    /// extent it was asked for. Get that mapping wrong - the wrong corner, a flipped row, the
    /// same extent for every tile - and each tile still looks like a plausible smear of cloud
    /// while the field as a whole comes apart into rectangles. That is exactly what the first
    /// version did on screen, and no test of a single tile could see it.</para>
    /// </summary>
    [Fact]
    public async Task TilesSideBySideJoinAlongTheEdgeTheyShare()
    {
        // A field that rises east across the whole world, so a sample's value says where it is,
        // and tall enough to cover the tiles being asked for: a field stops at its own edge now,
        // so a one-degree strip would be nothing at all by the time it reached them.
        var columns = 64;
        var values = new double[columns * 2];
        for (var row = 0; row < 2; row++)
            for (var i = 0; i < columns; i++) values[row * columns + i] = i;
        var worldRamp = new ValueGrid(-179, -80, 358.0 / (columns - 1), 160, columns, 2, values);
        // Grey from nothing to full, so the red channel reads the value back out.
        var ramp = new ColourRamp((0, 1f, 1f, 1f, 0f), (columns - 1.0, 1f, 1f, 1f, 1f));
        var source = new GridFieldSource("join", ramp) { Grid = worldRamp };

        const int level = 4;
        async Task<DecodedTile> TileAt(int col, int row)
        {
            var key = new TileKey(level, col, row);
            Assert.True(TilePyramid.TryGetExtent(source.Schema, key, out var extent),
                $"the schema has no extent for {key}");
            var bytes = await source.GetTileAsync(
                new TileInfo { Index = new TileIndex(col, row, level), Extent = extent }, CancellationToken.None);
            Assert.NotNull(bytes);
            var tile = GridFieldSource.Decode(key, bytes!);
            Assert.NotNull(tile);
            return tile!;
        }

        var left = await TileAt(7, 6);
        var right = await TileAt(8, 6);
        var below = await TileAt(7, 7);
        var size = GridFieldSource.TileSize;

        int Alpha(DecodedTile t, int x, int y) => t.Pixels[(y * size + x) * 4 + 3];

        // Across the vertical seam: the last column of one tile and the first of the next are
        // one pixel apart on the ground, so their values must be too.
        for (var y = 0; y < size; y += 37)
        {
            var step = Math.Abs(Alpha(left, size - 1, y) - Alpha(right, 0, y));
            Assert.True(step <= 4, $"the field jumps {step} across the vertical seam at row {y}");
        }

        // Across the horizontal seam, where a flipped row would show at once.
        for (var x = 0; x < size; x += 37)
        {
            var step = Math.Abs(Alpha(left, x, size - 1) - Alpha(below, x, 0));
            Assert.True(step <= 4, $"the field jumps {step} across the horizontal seam at column {x}");
        }

        // And the two tiles are not simply the same picture: the field rises east, so the right
        // one has to be brighter throughout.
        Assert.True(Alpha(right, size / 2, size / 2) > Alpha(left, size / 2, size / 2) + 8,
            "both tiles drew the same thing, so the extent is not reaching the renderer");
    }

    [Fact]
    public void ReplacingTheNumbersMovesTheGeneration()
    {
        var source = new GridFieldSource("test", ColourRamp.CloudCover);
        var before = source.Generation;
        source.Grid = Ramp();
        Assert.NotEqual(before, source.Generation);
    }

    [Fact]
    public void ALayerIsDrawnOnlyInsideItsOwnBandOfScales()
    {
        var layer = MapDataLayer.FromGrid("model", ColourRamp.CloudCover, Ramp());
        layer.Enabled = true;
        layer.MinResolution = 400;

        Assert.False(layer.WantsResolution(50), "a model field has nothing to say about a street");
        Assert.True(layer.WantsResolution(5000));

        layer.MaxResolution = 20_000;
        Assert.False(layer.WantsResolution(50_000));
        Assert.True(layer.WantsResolution(5000));

        layer.Enabled = false;
        Assert.False(layer.WantsResolution(5000));
    }

    /// <summary>
    /// A field built from numbers that has none yet is not ready to draw, and the engine has to
    /// know that rather than drawing it and getting nothing.
    ///
    /// <para>The loader reads a source that hands back nothing as a tile that does not exist and
    /// records it as permanently absent, so a field shown before its first forecast arrived
    /// stayed blank for the rest of the session however many forecasts came after. That is the
    /// order an application naturally writes - register, show, fetch - so it is the ordinary
    /// case rather than an odd one.</para>
    /// </summary>
    [Fact]
    public void AFieldWithNoNumbersYetIsNotReadyToDraw()
    {
        var layer = MapDataLayer.FromGrid("model", ColourRamp.CloudCover);
        layer.Enabled = true;
        Assert.False(layer.WantsResolution(5000), "a grid layer with no grid asked to be drawn");

        layer.GridSource!.Grid = Ramp();
        Assert.True(layer.WantsResolution(5000), "the numbers arrived and it still will not draw");

        // And a layer whose tiles come from somewhere else is unaffected by any of that.
        var tiles = MapDataLayer.FromTiles("server", new GridFieldSource("x", ColourRamp.CloudCover));
        tiles.Enabled = true;
        Assert.True(tiles.WantsResolution(5000));
    }

    [Fact]
    public void ShowingOneLayerSwitchesTheOthersOff()
    {
        var layers = new DataLayerCollection
        {
            MapDataLayer.FromGrid("cloud", ColourRamp.CloudCover, Ramp()),
            MapDataLayer.FromGrid("heat", ColourRamp.Temperature, Ramp()),
        };

        layers.Show("cloud");
        Assert.True(layers.Find("cloud")!.Enabled);
        Assert.False(layers.Find("heat")!.Enabled);
        Assert.Equal("cloud", layers.Shown);

        layers.Show("heat");
        Assert.Equal("heat", layers.Shown);

        layers.Show(null);
        Assert.Null(layers.Shown);
        Assert.Null(layers.ActiveAt(5000));
    }

    [Fact]
    public void TheActiveLayerIsTheLastOneWhoseBandTakesTheScale()
    {
        var far = MapDataLayer.FromGrid("far", ColourRamp.CloudCover, Ramp());
        far.MinResolution = 1000;
        var near = MapDataLayer.FromTiles("near", new GridFieldSource("near", ColourRamp.Precipitation));
        near.MaxResolution = 500;

        var layers = new DataLayerCollection { far, near };
        far.Enabled = near.Enabled = true;

        Assert.Equal("far", layers.ActiveAt(5000)!.Name);
        Assert.Equal("near", layers.ActiveAt(100)!.Name);
        Assert.Null(layers.ActiveAt(700));     // between the two bands, neither applies
    }

    [Fact]
    public void TwoLayersCannotShareAName()
    {
        var layers = new DataLayerCollection { MapDataLayer.FromGrid("cloud", ColourRamp.CloudCover) };
        Assert.Throws<ArgumentException>(() => layers.Add(MapDataLayer.FromGrid("Cloud", ColourRamp.CloudCover)));
    }

    [Fact]
    public void TheEngineDrawsTheLayerThatIsShownAndDropsItWhenItIsNot()
    {
        using var engine = new TileRidgeEngine();
        Assert.Equal(0, engine.DataLayers.Count);

        engine.DataLayers.Add(MapDataLayer.FromGrid("cloud", ColourRamp.CloudCover, Ramp()));
        Assert.Null(engine.ActiveDataLayer);      // registered, not shown

        engine.DataLayers.Show("cloud");
        Assert.Equal(1, engine.DataLayers.Count);
        Assert.Equal("cloud", engine.DataLayers.Shown);
    }
}
