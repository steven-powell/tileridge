using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using BruTile;
using MapGl.Tiles;
using Xunit;

namespace MapGl.Core.Tests;

/// <summary>
/// The loader's shape, tested against a source that is slow on purpose rather than against the
/// network: the ordering only shows up when fetches take long enough to queue behind each other,
/// and a real tile server makes that neither reproducible nor polite.
///
/// What is being guarded is the thing that made panning stutter. A tile the camera is looking at
/// now must not wait behind tiles it passed several seconds ago, and dropping a tile the camera
/// moved past must cost nothing — not a thrown exception, which is cheap in production and stops
/// every thread under a debugger, where people watch their own application.
/// </summary>
[CollectionDefinition("first-chance exceptions", DisableParallelization = true)]
public class FirstChanceExceptionCollection { }

/// <inheritdoc cref="TileLoaderOrderTests"/>
[Collection("first-chance exceptions")]
public class TileLoaderOrderTests
{
    /// <summary>A source that takes a fixed time and records the order it was asked in.</summary>
    private sealed class SlowSource(int delayMs) : ITileByteSource
    {
        public readonly ConcurrentQueue<TileKey> Started = new();
        public readonly ConcurrentQueue<TileKey> Finished = new();
        private int _concurrent, _peakConcurrent;
        public int PeakConcurrent => Volatile.Read(ref _peakConcurrent);

        public ITileSchema Schema { get; } =
            BruTile.Predefined.KnownTileSources.Create(BruTile.Predefined.KnownTileSource.OpenStreetMap).Schema;
        public string Name => "slow";

        public async Task<byte[]?> GetTileAsync(TileInfo t, CancellationToken ct)
        {
            var key = new TileKey(t.Index.Level, t.Index.Col, t.Index.Row);
            Started.Enqueue(key);

            var now = Interlocked.Increment(ref _concurrent);
            int peak;
            while ((peak = Volatile.Read(ref _peakConcurrent)) < now
                   && Interlocked.CompareExchange(ref _peakConcurrent, now, peak) != peak) { }
            try
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                Finished.Enqueue(key);
                // Decoding is irrelevant here; one byte is enough to be a successful fetch.
                return [1];
            }
            finally { Interlocked.Decrement(ref _concurrent); }
        }
    }

    /// <summary>A decoder that accepts anything, so these tests measure fetching alone.</summary>
    private static readonly Func<TileKey, byte[], string?> Accept = (k, _) => k.ToString();

    private static Extent Somewhere => new(0, 0, 100, 100);

    private static async Task WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs) await Task.Delay(5);
    }

    [Fact]
    public async Task A_tile_wanted_now_is_fetched_before_one_wanted_earlier()
    {
        var source = new SlowSource(delayMs: 120);
        using var loader = new TileLoader<string>(source, Accept, maxConcurrentRequests: 2);

        // Twenty tiles the camera has already passed, asked for first.
        for (int i = 0; i < 20; i++) loader.Request(new TileKey(12, 1000 + i, 500), Somewhere);

        // Let the two slots fill with stale tiles, then ask for what is on screen now. The tick
        // this is ordered by has millisecond resolution, so the wait also separates the two.
        await Task.Delay(30);
        var onScreen = new TileKey(12, 7777, 500);
        loader.Request(onScreen, Somewhere);

        // It must be next out of the gate, not twentieth: with two slots and 120 ms a fetch,
        // first-in-first-out would put it about a second behind.
        await WaitFor(() => source.Started.Contains(onScreen));
        var startedBefore = source.Started.TakeWhile(k => k != onScreen).Count();

        Assert.Contains(onScreen, source.Started);
        Assert.True(startedBefore <= 4,
            $"the tile wanted now started {startedBefore} fetches late; two slots were already busy, so at most those two plus a little slack is right");
    }

    [Fact]
    public async Task Tiles_asked_for_together_are_fetched_coarsest_first()
    {
        var source = new SlowSource(delayMs: 60);
        using var loader = new TileLoader<string>(source, Accept, maxConcurrentRequests: 1);

        // The one slot has to be busy first, or whichever tile is asked for first simply starts —
        // correctly, since there is nothing to choose between. The ordering is about which of the
        // tiles left waiting goes next.
        var blocker = new TileKey(9, 0, 0);
        loader.Request(blocker, Somewhere);
        await WaitFor(() => source.Started.Count >= 1);

        // One frame's worth, deepest first, so the order asked for is the opposite of the order
        // wanted. A coarse tile covers more ground and is what a tile without its own imagery
        // falls back to, so it clears more of the view per fetch.
        loader.Request(new TileKey(15, 3, 3), Somewhere);
        loader.Request(new TileKey(14, 2, 2), Somewhere);
        loader.Request(new TileKey(13, 1, 1), Somewhere);

        await WaitFor(() => source.Finished.Count >= 4, 8000);
        var order = source.Started.Where(k => k != blocker).ToList();
        Assert.Equal(3, order.Count);
        Assert.True(order[0].Level <= order[1].Level && order[1].Level <= order[2].Level,
            $"expected coarsest first, got levels {string.Join(",", order.Select(k => k.Level))}");
    }

    [Fact]
    public Task Dropping_tiles_the_camera_passed_throws_nothing()
    {
        var thrown = new ConcurrentBag<string>();
        void Record(object? _, FirstChanceExceptionEventArgs e) => thrown.Add(e.Exception.GetType().Name);
        AppDomain.CurrentDomain.FirstChanceException += Record;
        try
        {
            var source = new SlowSource(delayMs: 60);
            using var loader = new TileLoader<string>(source, Accept, maxConcurrentRequests: 2)
            {
                CancelGrace = TimeSpan.Zero,
            };

            for (int i = 0; i < 50; i++) loader.Request(new TileKey(12, 2000 + i, 600), Somewhere);

            // Nothing is wanted any more. Two calls: the first marks them unwanted, the second
            // drops them, which is how the grace window works.
            var nothing = new HashSet<TileKey>();
            loader.CancelExcept(nothing);
            loader.CancelExcept(nothing);

            Assert.True(loader.CancelledCount >= 40,
                $"expected the pending tiles to be dropped, {loader.CancelledCount} were");
            Assert.Empty(thrown);
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= Record; }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_fetch_already_started_is_allowed_to_finish()
    {
        var source = new SlowSource(delayMs: 150);
        using var loader = new TileLoader<string>(source, Accept, maxConcurrentRequests: 2)
        {
            CancelGrace = TimeSpan.Zero,
        };

        for (int i = 0; i < 10; i++) loader.Request(new TileKey(12, 3000 + i, 700), Somewhere);
        await WaitFor(() => source.Started.Count >= 2);
        var started = source.Started.ToList();

        // The camera moves away from everything while those two are in flight.
        var nothing = new HashSet<TileKey>();
        loader.CancelExcept(nothing);
        loader.CancelExcept(nothing);

        // They are already paid for, and letting them land puts them in the cache, which is what
        // makes coming back to a view free.
        await WaitFor(() => source.Finished.Count >= started.Count);
        foreach (var key in started) Assert.Contains(key, source.Finished);
    }

    [Fact]
    public async Task Waiting_tiles_count_as_in_flight()
    {
        var source = new SlowSource(delayMs: 100);
        using var loader = new TileLoader<string>(source, Accept, maxConcurrentRequests: 2);

        for (int i = 0; i < 12; i++) loader.Request(new TileKey(12, 4000 + i, 800), Somewhere);

        // A settle loop watches this to decide a view is finished. Counting only the started ones
        // would call a view with ten tiles still queued complete.
        Assert.Equal(12, loader.InFlightCount);
        Assert.True(loader.ActiveFetchCount <= 2, $"{loader.ActiveFetchCount} fetching at once, limit 2");
        Assert.Equal(10, loader.PendingCount);

        await WaitFor(() => loader.InFlightCount == 0, 8000);
        Assert.Equal(0, loader.InFlightCount);
    }

    [Fact]
    public async Task Asking_for_the_same_tile_every_frame_fetches_it_once()
    {
        var source = new SlowSource(delayMs: 50);
        using var loader = new TileLoader<string>(source, Accept, maxConcurrentRequests: 4);
        var key = new TileKey(12, 5000, 900);

        for (int frame = 0; frame < 30; frame++)
        {
            loader.Request(key, Somewhere);
            await Task.Delay(5);
        }

        await WaitFor(() => source.Finished.Count >= 1);
        Assert.Single(source.Started);
        Assert.Equal(1, loader.RequestCount);
    }

    /// <summary>A source that answers instantly, the way a disk cache hit does.</summary>
    private sealed class InstantSource : ITileByteSource
    {
        public int Calls;
        public ITileSchema Schema { get; } =
            BruTile.Predefined.KnownTileSources.Create(BruTile.Predefined.KnownTileSource.OpenStreetMap).Schema;
        public string Name => "instant";
        public Task<byte[]?> GetTileAsync(TileInfo t, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<byte[]?>([1]);
        }
    }

    [Fact]
    public void A_cache_hit_does_not_decode_on_the_thread_that_asked_for_it()
    {
        // A source backed by a disk cache answers without awaiting, so a loader that starts the
        // load inline runs the file read, the decode and — for a vector tile — the triangulation
        // on whichever thread called Request. That thread is the render thread, because tiles are
        // asked for from inside the frame. Measured warm before this was fixed: the request phase
        // went from 0.3 ms to 16.3 ms and the building pass to 116 ms.
        using var decoding = new ManualResetEventSlim(false);
        var decodeThread = -1;
        var source = new InstantSource();
        using var loader = new TileLoader<string>(source, (k, _) =>
        {
            decodeThread = Environment.CurrentManagedThreadId;
            decoding.Wait(5000);
            return k.ToString();
        });

        var caller = Environment.CurrentManagedThreadId;
        var clock = Stopwatch.StartNew();
        loader.Request(new TileKey(12, 1, 1), Somewhere);
        var returned = clock.Elapsed.TotalMilliseconds;

        // Request must come back while the decoder is still held.
        Assert.True(returned < 1000,
            $"Request blocked for {returned:F0} ms: the decode ran on the calling thread");
        decoding.Set();
        Assert.NotEqual(caller, decodeThread);
    }

    [Fact]
    public async Task A_flood_of_instant_hits_does_not_run_away_with_the_stack()
    {
        // Every finished fetch pumps the queue. If a hit were served inline, that would be one
        // stack frame per consecutive hit — and a StackOverflowException cannot be caught.
        var source = new InstantSource();
        using var loader = new TileLoader<string>(source, Accept, maxConcurrentRequests: 2);

        for (int i = 0; i < 2000; i++) loader.Request(new TileKey(12, 10_000 + i, 42), Somewhere);

        await WaitFor(() => loader.InFlightCount == 0, 30000);
        Assert.Equal(0, loader.InFlightCount);
        Assert.Equal(2000, source.Calls);
    }

    [Fact]
    public async Task The_concurrency_limit_is_respected_under_a_flood()
    {
        var source = new SlowSource(delayMs: 25);
        using var loader = new TileLoader<string>(source, Accept, maxConcurrentRequests: 3);

        for (int i = 0; i < 80; i++) loader.Request(new TileKey(12, 6000 + i, 100), Somewhere);
        await WaitFor(() => source.Finished.Count >= 80, 15000);

        Assert.Equal(80, source.Finished.Count);
        Assert.True(source.PeakConcurrent <= 3, $"{source.PeakConcurrent} fetches ran at once, limit 3");
    }
}
