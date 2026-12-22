using BruTile.Predefined;
using TileRidge.Camera;
using TileRidge.Tiles;
using Xunit;
using Xunit.Abstractions;

namespace TileRidge.Tests;

/// <summary>
/// The tile budget bounds work, but it must not do so by starving the foreground: when the budget
/// trips, the nearest tiles are what the viewer is actually looking at.
/// </summary>
public class TileBudgetTests(ITestOutputHelper output)
{
    private static readonly BruTile.ITileSchema Schema =
        KnownTileSources.Create(KnownTileSource.OpenStreetMap).Schema;

    [Theory]
    [InlineData(1280, 720, 0)]
    [InlineData(1280, 720, 60)]
    [InlineData(1920, 1080, 0)]
    [InlineData(1920, 1080, 60)]
    [InlineData(2560, 1440, 0)]
    [InlineData(2560, 1440, 60)]
    [InlineData(3840, 2160, 0)]
    [InlineData(3840, 2160, 60)]
    public void NearestTile_MeetsItsRequiredResolution_AtEveryViewportSize(int w, int h, double pitch)
    {
        var cam = new MapCamera
        {
            CenterX = 544000, CenterY = 6868000, Resolution = 19.1,
            Width = w, Height = h, MaxPitch = 60, Pitch = pitch,
            Projection = pitch > 0 ? ProjectionMode.Perspective : ProjectionMode.Orthographic
        };
        var opts = new TileSelectionOptions();
        var tiles = TilePyramid.Select(cam, Schema, opts);
        Assert.NotEmpty(tiles);

        var nearest = tiles[0];   // selection is sorted nearest-first
        var centre = cam.TryScreenToGround(cam.Width / 2, cam.Height - 1);
        var requiredAtNear = centre is null ? cam.Resolution : cam.GroundResolutionAt(centre.X, centre.Y);

        var levels = tiles.Select(t => t.Key.Level).Distinct().OrderBy(l => l).ToArray();
        output.WriteLine($"{w}x{h} pitch {pitch}: {tiles.Count} tiles, levels {string.Join(",", levels)}, " +
                         $"nearest level {nearest.Key.Level} res {nearest.GroundResolution:F2}, required {requiredAtNear:F2}");

        Assert.True(tiles.Count <= opts.EffectiveMaxTiles(cam),
            $"over budget: {tiles.Count} > {opts.EffectiveMaxTiles(cam)}");
        // The foreground must not be served by a tile far blurrier than the screen needs.
        Assert.True(nearest.GroundResolution <= requiredAtNear * 2.5,
            $"foreground is too coarse at {w}x{h} pitch {pitch}: tile {nearest.GroundResolution:F2} m/px vs required {requiredAtNear:F2} m/px");
    }
}

/// <summary>Failure handling: transient errors must not permanently blank a tile.</summary>
public class TileLoaderRetryTests
{
    private sealed class FailingSource(int failTimes) : ITileByteSource
    {
        public int Calls;
        public BruTile.ITileSchema Schema { get; } =
            BruTile.Predefined.KnownTileSources.Create(BruTile.Predefined.KnownTileSource.OpenStreetMap).Schema;
        public string Name => "failing";
        public Task<byte[]?> GetTileAsync(BruTile.TileInfo t, CancellationToken ct)
        {
            Calls++;
            if (Calls <= failTimes) throw new HttpRequestException("503 from a flaky server");
            return Task.FromResult<byte[]?>(null);     // then "no tile here"
        }
    }

    [Fact]
    public async Task TransientFailure_IsRetriedAfterBackoff()
    {
        var source = new FailingSource(failTimes: 1);
        // A long backoff, so that "inside the window" cannot be raced by a loaded machine. The
        // window is then closed by shortening the delay rather than by sleeping through it: an
        // earlier version waited out a 50 ms window and failed intermittently when the file-IO
        // tests ran alongside it, which is a flaky test rather than a real defect.
        using var loader = new TileLoader<DecodedTile>(source, ImageTileDecoder.Decode) { RetryBaseDelay = TimeSpan.FromMinutes(5) };
        var key = new TileKey(5, 10, 10);
        var extent = new BruTile.Extent(0, 0, 100, 100);

        loader.Request(key, extent);
        // Wait for the failure to be recorded, not merely for the call: the increment happens
        // before the catch block runs, so keying off Calls races the state under test.
        await WaitFor(() => loader.HasFailed(key));

        Assert.True(loader.HasFailed(key), "inside the backoff window the tile is held off");

        loader.RetryBaseDelay = TimeSpan.Zero;
        Assert.False(loader.HasFailed(key), "after the backoff window the tile should be retryable");
    }

    [Fact]
    public async Task EmptyResponse_IsPermanent_AndNotRetried()
    {
        var source = new FailingSource(failTimes: 0);   // immediately returns null
        using var loader = new TileLoader<DecodedTile>(source, ImageTileDecoder.Decode) { RetryBaseDelay = TimeSpan.FromMilliseconds(10) };
        var key = new TileKey(5, 10, 10);

        loader.Request(key, new BruTile.Extent(0, 0, 100, 100));
        await WaitFor(() => loader.HasFailed(key));
        await Task.Delay(80);   // well past the backoff window

        Assert.True(loader.HasFailed(key), "an empty tile is a permanent answer, not a transient error");
    }

    private static async Task WaitFor(Func<bool> condition, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs) await Task.Delay(10);
    }
}
