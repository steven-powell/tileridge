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
            return Task.FromResult<byte[]?>(TerrariumBytes(HeightOfLevel(level)));
        }

        /// <summary>A 4x4 terrarium PNG, flat at one height.</summary>
        internal static byte[] TerrariumBytes(float metres)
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

    /// <summary>
    /// The same fake, but what it publishes can change while a provider is using it - which is how
    /// a finer tile arriving mid-stream is reproduced against one provider rather than two.
    /// </summary>
    private sealed class GrowingElevation : ITileByteSource
    {
        private readonly HashSet<int> _published = [];
        public void Publish(int level) => _published.Add(level);

        public ITileSchema Schema { get; } = new GlobalSphericalMercator("png", YAxis.OSM, 0, 14, "fake");
        public string Name => "growing elevation";

        public Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken)
            => Task.FromResult(_published.Contains(tileInfo.Index.Level)
                ? LevelledElevation.TerrariumBytes(LevelledElevation.HeightOfLevel(tileInfo.Index.Level))
                : null);
    }

    private static async Task Pump(TerrainProvider provider, Func<bool> until)
    {
        for (int i = 0; i < 400 && !until(); i++) { provider.Drain(); await Task.Delay(10); }
        provider.Drain();
    }

    /// <summary>
    /// The fault a remembered pyramid lookup could reintroduce, and the one that matters most:
    /// a point sampled before a finer elevation tile arrives must not keep answering from the
    /// coarse one afterwards. The existing finer-level test uses two separate providers, so it
    /// cannot see a memory held on one.
    ///
    /// <para>Every sample, drain and wait here happens on <em>one</em> thread, inside a single
    /// <c>Task.Run</c> using <c>Thread.Sleep</c> rather than <c>await</c>. The memory is
    /// per-thread, so a version of this test that awaits hops threads between the two samples,
    /// starts the second with nothing remembered, and passes however broken the invalidation is -
    /// which is exactly what the first version of this test did.</para>
    /// </summary>
    [Fact]
    public async Task A_sampled_point_does_not_keep_answering_from_the_coarse_tile_once_a_finer_one_lands()
    {
        const double x = -8_237_000, y = 4_970_000;
        var source = new GrowingElevation();
        using var provider = new TerrainProvider(new TerrainOptions());
        provider.SetSource(source);

        var (coarse, finer, finerLevel) = await Task.Run(() =>
        {
            source.Publish(7);
            provider.RequestAt(x, y, 7);
            for (int i = 0; i < 400 && provider.FinestLevelAt(x, y) != 7; i++)
            {
                provider.Drain();
                Thread.Sleep(10);
            }

            // Sampled hard enough that the lookup is certainly remembered: as a hit at level 7 and
            // as a miss at every level above it. FinestLevelAt walks from the ceiling down, so it
            // is what puts a memory at those upper levels.
            for (int i = 0; i < 50; i++) { provider.SampleHeightMetres(x, y); provider.FinestLevelAt(x, y); }
            var before = provider.SampleHeightMetres(x, y);

            source.Publish(11);
            provider.RequestAt(x, y, 11);
            for (int i = 0; i < 400 && provider.FinestLevelAt(x, y) != 11; i++)
            {
                provider.Drain();
                Thread.Sleep(10);
            }
            return (before, provider.SampleHeightMetres(x, y), provider.FinestLevelAt(x, y));
        });

        Assert.Equal(LevelledElevation.HeightOfLevel(7), coarse);
        Assert.Equal(11, finerLevel);
        Assert.Equal(LevelledElevation.HeightOfLevel(11), finer);
    }

    /// <summary>
    /// A remembered lookup applies to the tile it was found in and nowhere else. A point outside
    /// it, with no elevation of its own, has to come back as nothing - and on the same thread as
    /// the sample that filled the memory, or there is nothing there to be wrong.
    /// </summary>
    [Fact]
    public async Task A_point_outside_the_last_tile_is_not_answered_from_it()
    {
        const double x = -8_237_000, y = 4_970_000;
        using var provider = await Loaded(x, y, 9);

        var (near, far, nearAgain) = await Task.Run(() => (
            provider.SampleHeightMetres(x, y),
            // Far enough to be outside every level the fake served at that point.
            provider.SampleHeightMetres(x + 5_000_000, y),
            provider.SampleHeightMetres(x, y)));

        Assert.Equal(LevelledElevation.HeightOfLevel(9), near);
        Assert.Null(far);
        Assert.Equal(LevelledElevation.HeightOfLevel(9), nearAgain);   // the miss has not poisoned the hit
    }

    /// <summary>
    /// A run of samples of the kind a road build makes - thousands of them, a few metres apart -
    /// gives the same answers as a provider that has sampled nothing, point for point.
    /// </summary>
    [Fact]
    public async Task A_long_run_of_samples_agrees_with_a_provider_that_has_sampled_nothing()
    {
        const double x = -8_237_000, y = 4_970_000;
        using var warmed = await Loaded(x, y, 7, 11);

        // On one thread, because the memory this is checking is per-thread.
        var run = await Task.Run(() =>
        {
            var seen = new List<(double X, double Y, float? H, int L)>();
            for (int i = 0; i < 3000; i++)
            {
                var px = x + (i % 97) * 37.0;
                var py = y + (i % 53) * 41.0;
                seen.Add((px, py, warmed.SampleHeightMetres(px, py), warmed.FinestLevelAt(px, py)));
            }
            return seen;
        });

        using var fresh = await Loaded(x, y, 7, 11);
        foreach (var (px, py, h, l) in run)
        {
            Assert.Equal(h, fresh.SampleHeightMetres(px, py));
            Assert.Equal(l, fresh.FinestLevelAt(px, py));
        }

        // The run has to contain more than one outcome, or it would agree with anything.
        Assert.True(run.Select(r => r.H).Distinct().Count() > 1,
            "every sample in the run returned the same thing; the run proves nothing");
    }

    [Fact]
    public void The_finest_level_a_source_can_give_is_its_ceiling()
    {
        // What a consumer compares against to decide that a tile's ground can never improve.
        var provider = new TerrainProvider(new TerrainOptions());
        Assert.Equal(new TerrainOptions().MaxLevel, provider.FinestLevel);
    }
}
