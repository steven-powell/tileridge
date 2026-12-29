using BruTile;
using BruTile.Predefined;
using SkiaSharp;
using TileRidge.Terrain;
using TileRidge.Tiles;
using Xunit;

namespace TileRidge.Tests;

/// <summary>
/// That the provider can say <em>which</em> level an elevation answer came from, not only that
/// one arrived.
///
/// This exists because a consumer that bakes the ground into a mesh - a road, a building, a tree -
/// has no other way to tell "elevation has arrived" from "the elevation that has arrived is as
/// good as it gets". Treating those as the same leaves a tile standing on a coarse tile's idea of
/// the ground under a terrain mesh which does upgrade, and the two drift apart by metres.
/// </summary>
public class GroundLevelTests
{
    /// <summary>
    /// An elevation source where every level is flat at a height of its own, so the height that
    /// comes back names the level it was read from. One tile per level, served instantly.
    /// </summary>
    private sealed class LevelledElevation : ITileByteSource
    {
        private readonly HashSet<int> _published;
        public LevelledElevation(params int[] levels) => _published = [.. levels];

        public ITileSchema Schema { get; } = new GlobalSphericalMercator("png", YAxis.OSM, 0, 14, "fake");
        public string Name => "fake elevation";

        /// <summary>The height a given level's tiles are flat at: 100 m at level 5, 110 at 6, and so on.</summary>
        public static float HeightOfLevel(int level) => 100f + level * 10f;

        public Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken)
        {
            var level = tileInfo.Index.Level;
            if (!_published.Contains(level)) return Task.FromResult<byte[]?>(null);
            return Task.FromResult<byte[]?>(Terrarium(HeightOfLevel(level)));
        }

        /// <summary>A 4x4 terrarium PNG, flat at one height.</summary>
        private static byte[] Terrarium(float metres)
        {
            // Terrarium: height = r * 256 + g + b / 256 - 32768.
            var raw = (int)Math.Round(((double)metres + 32768.0) * 256.0);
            byte r = (byte)(raw >> 16), g = (byte)(raw >> 8), b = (byte)raw;

            using var bitmap = new SKBitmap(new SKImageInfo(4, 4, SKColorType.Rgba8888, SKAlphaType.Unpremul));
            using (var canvas = new SKCanvas(bitmap)) canvas.Clear(new SKColor(r, g, b, 255));
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }
    }

    private static async Task<TerrainProvider> Loaded(double x, double y, params int[] levels)
    {
        var provider = new TerrainProvider(new TerrainOptions());
        provider.SetSource(new LevelledElevation(levels));
        foreach (var level in levels) provider.RequestAt(x, y, level);

        // The loader is asynchronous and Drain is what moves a finished tile into the cache -
        // normally called once a frame from the render thread. Pump it here rather than wait a
        // fixed time, so this is not a race on a loaded machine.
        for (int i = 0; i < 400 && provider.FinestLevelAt(x, y) < levels.Max(); i++)
        {
            provider.Drain();
            await Task.Delay(10);
        }
        return provider;
    }

    [Fact]
    public async Task The_level_an_elevation_answer_came_from_is_reported()
    {
        // Somewhere with no particular significance; the fake serves every tile alike.
        const double x = -8_237_000, y = 4_970_000;
        using var provider = await Loaded(x, y, 7);

        Assert.Equal(7, provider.FinestLevelAt(x, y));
        Assert.Equal(LevelledElevation.HeightOfLevel(7), provider.SampleHeightMetres(x, y));
    }

    [Fact]
    public async Task A_finer_level_arriving_changes_both_the_height_and_the_level()
    {
        const double x = -8_237_000, y = 4_970_000;

        // Coarse alone, then coarse and fine together: the second must report the finer level.
        // Two providers rather than one mutated, so this cannot pass on a cached answer.
        using var coarse = await Loaded(x, y, 7);
        using var finer = await Loaded(x, y, 7, 11);

        Assert.Equal(7, coarse.FinestLevelAt(x, y));
        Assert.Equal(11, finer.FinestLevelAt(x, y));

        // And the height moves with it, which is the whole point: a tile baked against the coarse
        // answer is standing 40 m away from where the terrain mesh now draws the ground.
        var fromCoarse = coarse.SampleHeightMetres(x, y)!.Value;
        var fromFiner = finer.SampleHeightMetres(x, y)!.Value;
        Assert.NotEqual(fromCoarse, fromFiner);
        Assert.Equal(LevelledElevation.HeightOfLevel(11), fromFiner);
    }

    [Fact]
    public async Task Where_no_elevation_covers_a_point_the_level_is_minus_one()
    {
        const double x = -8_237_000, y = 4_970_000;
        using var provider = await Loaded(x, y, 9);

        // The fake publishes level 9 only at the tile that was asked for. A point a long way
        // off has none, and the level has to say so rather than report a level it guessed.
        Assert.Equal(-1, provider.FinestLevelAt(x + 5_000_000, y));
        Assert.Null(provider.SampleHeightMetres(x + 5_000_000, y));
    }

    [Fact]
    public void The_finest_level_a_source_can_give_is_its_ceiling()
    {
        // What a consumer compares against to decide that a tile's ground can never improve.
        var provider = new TerrainProvider(new TerrainOptions());
        Assert.Equal(new TerrainOptions().MaxLevel, provider.FinestLevel);
    }
}
