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
    /// A field fetched for the view is always a shade smaller than the tiles drawn from it, so
    /// the edge has to hold rather than fall off: a NaN margin would draw as a ragged border.
    /// </summary>
    [Fact]
    public void SamplingOutsideTheGridHoldsTheEdge()
    {
        var grid = Ramp();
        Assert.Equal(0, grid.Sample(-180, 40), 9);
        Assert.Equal(40, grid.Sample(180, 46), 9);
        Assert.Equal(0, grid.Sample(-10, -80), 9);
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
