using System.Net;
using TileRidge.Tiles;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// A regional basemap answers 404 outside its coverage, and a view there can produce a 404 for
/// every tile on screen. That is coverage, and harmless. What would not be harmless is asking
/// again: these guard that an absent tile is fetched exactly once.
/// </summary>
public class AbsentTileTests
{
    private sealed class AbsentSource : ITileByteSource
    {
        public int Calls;
        public BruTile.ITileSchema Schema { get; } =
            BruTile.Predefined.KnownTileSources.Create(BruTile.Predefined.KnownTileSource.OpenStreetMap).Schema;
        public string Name => "absent";
        public Task<byte[]?> GetTileAsync(BruTile.TileInfo t, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            throw new HttpRequestException("not found", null, HttpStatusCode.NotFound);
        }
    }

    private static async Task WaitFor(Func<bool> condition, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs) await Task.Delay(10);
    }

    [Fact]
    public async Task An_absent_tile_is_fetched_once_however_often_it_is_asked_for()
    {
        var source = new AbsentSource();
        using var loader = new TileLoader<DecodedTile>(source, ImageTileDecoder.Decode);
        var key = new TileKey(5, 10, 10);
        var extent = new BruTile.Extent(0, 0, 100, 100);

        loader.Request(key, extent);
        await WaitFor(() => loader.NotFoundCount == 1);

        // Every frame of a settled view re-offers the same keys, so this is the real pattern.
        for (int i = 0; i < 50; i++) loader.Request(key, extent);
        await Task.Delay(50);

        Assert.Equal(1, source.Calls);
        Assert.Equal(1, loader.NotFoundCount);
        Assert.Equal(1, loader.NotFoundDistinct);
        Assert.True(loader.HasFailed(key), "a 404 is permanent: the tile is not absent only for now");
    }

    [Fact]
    public async Task A_404_is_counted_against_distinct_so_repeats_would_show()
    {
        var source = new AbsentSource();
        using var loader = new TileLoader<DecodedTile>(source, ImageTileDecoder.Decode);
        var extent = new BruTile.Extent(0, 0, 100, 100);

        for (int i = 0; i < 12; i++) loader.Request(new TileKey(5, i, 10), extent);
        await WaitFor(() => loader.NotFoundCount == 12);

        // The two counts are the diagnostic: equal means coverage, a total above the distinct
        // count means something is re-asking for a tile already known to be absent.
        Assert.Equal(12, loader.NotFoundCount);
        Assert.Equal(12, loader.NotFoundDistinct);
    }

    [Fact]
    public void Level_selection_never_asks_for_a_level_the_source_does_not_publish()
    {
        // Canada stops at 15. Over-zooming must clamp rather than request a level that 404s.
        var source = Basemaps.CanadaBaseMap(maxZoomLevel: 15);
        var camera = new TileRidge.Camera.MapCamera
        {
            Width = 1600, Height = 900, Resolution = 0.3,   // far past level 15
            Projection = TileRidge.Camera.ProjectionMode.Perspective,
        };
        camera.CenterX = -12969000; camera.CenterY = 6711000;   // Moraine Lake

        var tiles = TilePyramid.Select(camera, source.Schema, new TileSelectionOptions());

        Assert.NotEmpty(tiles);
        Assert.All(tiles, t => Assert.True(t.Key.Level <= 15,
            $"level {t.Key.Level} is past the 15 this source publishes, and would 404"));
    }
}

/// <summary>
/// A 429 or a dropped connection is not a fact about the tile, and the loader records it as
/// transient with a backoff. These check that the retry actually happens.
/// </summary>
public class TransientRetryTests
{
    private sealed class FlakySource(int failTimes) : ITileByteSource
    {
        public int Calls;
        public BruTile.ITileSchema Schema { get; } =
            BruTile.Predefined.KnownTileSources.Create(BruTile.Predefined.KnownTileSource.OpenStreetMap).Schema;
        public string Name => "flaky";
        public Task<byte[]?> GetTileAsync(BruTile.TileInfo t, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref Calls);
            if (n <= failTimes) throw new HttpRequestException("503 from a flaky server");
            return Task.FromResult<byte[]?>(TinyPng());
        }
    }

    // A 1x1 PNG, so a retry that succeeds decodes to something.
    private static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static async Task WaitFor(Func<bool> condition, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs) await Task.Delay(10);
    }

    [Fact]
    public async Task A_tile_that_failed_transiently_is_actually_fetched_again()
    {
        var source = new FlakySource(failTimes: 1);
        using var loader = new TileLoader<DecodedTile>(source, ImageTileDecoder.Decode)
        {
            RetryBaseDelay = TimeSpan.Zero,     // no window to wait out
        };
        var key = new TileKey(5, 10, 10);
        var extent = new BruTile.Extent(0, 0, 100, 100);

        loader.Request(key, extent);
        await WaitFor(() => loader.HasFailed(key) || source.Calls > 0);
        await WaitFor(() => !loader.HasFailed(key));
        Assert.False(loader.HasFailed(key), "with no backoff left the tile should be retryable");

        // The next frame offers the key again. HasFailed says it is retryable, so a fetch must
        // follow; otherwise "retried after backoff" is a claim the loader never honours.
        loader.Request(key, extent);
        await WaitFor(() => source.Calls >= 2);

        Assert.Equal(2, source.Calls);
        Assert.Equal(0, loader.NotFoundCount);
    }
}
