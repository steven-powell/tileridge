using BruTile.Predefined;
using MapGl.Camera;
using MapGl.Tiles;
using Xunit;
using Xunit.Abstractions;

namespace MapGl.Tests;

public class TilePyramidTests(ITestOutputHelper output)
{
    private static readonly BruTile.ITileSchema Schema =
        KnownTileSources.Create(KnownTileSource.OpenStreetMap).Schema;

    private static MapCamera Cam(double pitch, double res = 19.1) => new()
    {
        CenterX = 544000, CenterY = 6868000, Resolution = res,
        Width = 1280, Height = 720, Pitch = pitch
    };

    [Fact]
    public void FlatView_SelectsSingleLevel()
    {
        var tiles = TilePyramid.Select(Cam(0), Schema, new TileSelectionOptions());
        Assert.NotEmpty(tiles);
        var levels = tiles.Select(t => t.Key.Level).Distinct().OrderBy(l => l).ToArray();
        output.WriteLine($"flat: {tiles.Count} tiles, levels {string.Join(",", levels)}");
        // A top-down view has uniform ground resolution, so one level should cover it.
        Assert.True(levels.Length <= 2, $"expected ~1 level for a flat view, got {string.Join(",", levels)}");
    }

    [Fact]
    public void TiltedView_MixesLevels_SoTheHorizonIsCoarse()
    {
        var tiles = TilePyramid.Select(Cam(55), Schema, new TileSelectionOptions());
        Assert.NotEmpty(tiles);
        var levels = tiles.Select(t => t.Key.Level).Distinct().OrderBy(l => l).ToArray();
        output.WriteLine($"tilted 55: {tiles.Count} tiles, levels {string.Join(",", levels)}");
        Assert.True(levels.Length >= 2,
            $"a tilted view must mix detail levels, got only {string.Join(",", levels)}");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(45)]
    [InlineData(60)]
    public void TileCount_StaysWithinBudget_AtEveryPitch(double pitch)
    {
        var opts = new TileSelectionOptions { MaxTiles = 220 };
        var cam = Cam(pitch);
        var tiles = TilePyramid.Select(cam, Schema, opts);
        var budget = opts.EffectiveMaxTiles(cam);
        output.WriteLine($"pitch {pitch}: {tiles.Count} tiles, levels {string.Join(",", tiles.Select(t => t.Key.Level).Distinct().OrderBy(l => l))}");
        Assert.NotEmpty(tiles);
        Assert.True(tiles.Count <= budget, $"pitch {pitch} selected {tiles.Count}, over budget {budget}");
    }

    [Fact]
    public void NearTiles_AreFinerThanFarTiles_WhenTilted()
    {
        var cam = Cam(55);
        var tiles = TilePyramid.Select(cam, Schema, new TileSelectionOptions());
        var nearest = tiles.OrderBy(t => t.ScreenDistance).First();
        var farthest = tiles.OrderByDescending(t => t.ScreenDistance).First();
        output.WriteLine($"nearest level {nearest.Key.Level} (dist {nearest.ScreenDistance:F0}), farthest level {farthest.Key.Level} (dist {farthest.ScreenDistance:F0})");
        Assert.True(nearest.Key.Level >= farthest.Key.Level,
            "tiles near the viewer should be at least as detailed as distant ones");
    }

    [Fact]
    public void TilesAreOrderedNearestFirst_ForLoadPriority()
    {
        var tiles = TilePyramid.Select(Cam(45), Schema, new TileSelectionOptions());
        var distances = tiles.Select(t => t.ScreenDistance).ToArray();
        for (int i = 1; i < distances.Length; i++)
            Assert.True(distances[i] >= distances[i - 1], "selection must be sorted nearest-first");
    }

    [Fact]
    public void SelectedTiles_AreUnique()
    {
        var tiles = TilePyramid.Select(Cam(45), Schema, new TileSelectionOptions());
        Assert.Equal(tiles.Count, tiles.Select(t => t.Key).Distinct().Count());
    }

    [Fact]
    public void QualityBias_TradesTileCountForSharpness()
    {
        var low = TilePyramid.Select(Cam(45), Schema, new TileSelectionOptions { QualityBias = 0.25 });
        var high = TilePyramid.Select(Cam(45), Schema, new TileSelectionOptions { QualityBias = 4.0 });
        output.WriteLine($"bias 0.25 -> {low.Count} tiles (max level {low.Max(t => t.Key.Level)}); bias 4.0 -> {high.Count} tiles (max level {high.Max(t => t.Key.Level)})");
        Assert.True(high.Max(t => t.Key.Level) >= low.Max(t => t.Key.Level));
    }

    [Fact]
    public void ZeroSizedViewport_YieldsNothing_RatherThanThrowing()
    {
        var cam = new MapCamera { Width = 0, Height = 0 };
        Assert.Empty(TilePyramid.Select(cam, Schema, new TileSelectionOptions()));
    }
}
