using System.Collections.Concurrent;
using BruTile;

namespace MapGl.Tiles;

/// <summary>
/// Fetches and decodes tiles off the render thread, bounded in flight, and publishes finished
/// pixels for the GL thread to pick up. Requests already in flight are never duplicated, and a
/// request the camera has moved past is cancelled rather than finished.
/// </summary>
/// <typeparam name="T">
/// What a tile decodes to. Imagery decodes to <see cref="DecodedTile"/> pixels; elevation decodes
/// to a <see cref="Terrain.HeightTile"/>. The fetching, de-duplication, cancellation and retry
/// policy are identical for both, so they are written once here.
/// </typeparam>
public sealed class TileLoader<T> : IDisposable where T : class
{
    private readonly ITileByteSource _source;
    private readonly Func<TileKey, byte[], T?> _decode;
    private readonly ConcurrentDictionary<TileKey, CancellationTokenSource> _inFlight = new();
    private readonly ConcurrentQueue<(TileKey Key, T Tile)> _decoded = new();
    private readonly ConcurrentDictionary<TileKey, Failure> _failed = new();
    // Absent tiles are kept separately from _failed, which a later success clears: a 404 is a
    // fact about coverage and is worth still being able to count afterwards.
    private readonly ConcurrentDictionary<TileKey, byte> _permanentlyAbsent = new();
    // Tiles that are decoded and queued but not yet uploaded. They are not in any texture cache
    // yet, so without this they look missing and get requested again on the very next frame.
    private readonly ConcurrentDictionary<TileKey, byte> _ready = new();
    private long _requestCount;
    private long _notFoundCount;

    /// <summary>A failed attempt, with enough state to decide whether to try again.</summary>
    private readonly record struct Failure(int Attempts, DateTime LastAttemptUtc, bool Permanent);
    private readonly SemaphoreSlim _concurrency;
    private readonly CancellationTokenSource _shutdown = new();

    public TileLoader(ITileByteSource source, Func<TileKey, byte[], T?> decode, int maxConcurrentRequests = 6)
    {
        _source = source;
        _decode = decode;
        _concurrency = new SemaphoreSlim(maxConcurrentRequests);
    }

    /// <summary>Raised when a tile becomes available, so the host can schedule a redraw.</summary>
    public event Action? TileReady;

    public int InFlightCount => _inFlight.Count;
    public int FailedCount => _failed.Count;

    /// <summary>Tiles decoded and waiting for the GL thread to upload them.</summary>
    public int PendingDecoded => _decoded.Count;

    /// <summary>Tiles requested since the loader was created. A counter that keeps climbing on a
    /// settled view means something is asking for work that is already done.</summary>
    public long RequestCount => _requestCount;

    /// <summary>
    /// Fetches that came back 404. Compare with <see cref="NotFoundDistinct"/>: equal means
    /// each absent tile was asked for once, which is what a coverage gap looks like. A total
    /// climbing past the distinct count means something is re-asking for a tile already known
    /// to be absent.
    /// </summary>
    public long NotFoundCount => _notFoundCount;

    /// <summary>Tiles known to be permanently absent.</summary>
    public int NotFoundDistinct => _permanentlyAbsent.Count;

    /// <summary>How long to wait before retrying a tile, doubling per attempt.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Attempts before a tile is given up on for this session.</summary>
    public int MaxAttempts { get; set; } = 4;

    /// <summary>
    /// True if this tile should not be requested right now: either permanently absent, out of
    /// attempts, or still inside its backoff window. A transient 429 or 503 is retried later
    /// rather than leaving the tile on a blurry ancestor until the cache is cleared.
    /// </summary>
    public bool HasFailed(TileKey key)
    {
        if (!_failed.TryGetValue(key, out var f)) return false;
        if (f.Permanent || f.Attempts >= MaxAttempts) return true;
        var wait = TimeSpan.FromTicks(RetryBaseDelay.Ticks * (1L << Math.Min(f.Attempts - 1, 6)));
        return DateTime.UtcNow - f.LastAttemptUtc < wait;
    }

    /// <summary>
    /// Records a failure and asks for a redraw.
    ///
    /// The redraw matters as much as the record. Both hosts draw on demand, so if a wave of tiles
    /// fails — 404s, or rejected "no data" placeholders over open ocean — and nothing requests a
    /// frame, the engine never gets the chance to fall back to a coarser tile and the view stays
    /// blank until the user happens to move. Failing is a state change like any other.
    /// </summary>
    private void RecordFailure(TileKey key, bool permanent)
    {
        _failed.AddOrUpdate(key,
            _ => new Failure(1, DateTime.UtcNow, permanent),
            (_, old) => new Failure(old.Attempts + 1, DateTime.UtcNow, permanent || old.Permanent));
        TileReady?.Invoke();
    }

    public void Request(TileKey key, Extent extent)
    {
        if (_shutdown.IsCancellationRequested) return;
        // HasFailed, not a plain membership test: a 429 or a dropped connection is recorded with
        // a backoff and is meant to be retried once that window passes. Testing membership kept
        // the key out for the rest of the session, so "retried after backoff" never happened —
        // the old test only asserted that HasFailed went false, never that a fetch followed.
        if (HasFailed(key)) return;
        // Already fetched and waiting for the GL thread. Uploads are capped per frame, so this
        // queue can be hundreds deep; asking for these again each frame re-fetches and re-decodes
        // the same tiles forever. Measured in the browser: 3,600 requests for a settled 150-tile
        // view, climbing at about 25 a second.
        if (_ready.ContainsKey(key)) return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        if (!_inFlight.TryAdd(key, cts)) { cts.Dispose(); return; }   // already loading

        // Counted here, after every form of deduplication, so the number means "fetches actually
        // started". Counting earlier made it climb on calls that did nothing.
        System.Threading.Interlocked.Increment(ref _requestCount);

        _ = Task.Run(() => LoadAsync(key, extent, cts), CancellationToken.None);
    }

    private async Task LoadAsync(TileKey key, Extent extent, CancellationTokenSource cts)
    {
        try
        {
            await _concurrency.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                var info = new TileInfo { Index = new TileIndex(key.Col, key.Row, key.Level), Extent = extent };
                var bytes = await _source.GetTileAsync(info, cts.Token).ConfigureAwait(false);
                if (bytes is null || bytes.Length == 0)
                {
                    // An empty body is a legitimate "nothing here", so do not keep asking.
                    RecordFailure(key, permanent: true);
                    return;
                }

                var decoded = _decode(key, bytes);
                if (decoded is null)
                {
                    // Undecodable bytes will not improve on a retry from the same place — but if
                    // they came off a disk cache they can be refetched, so drop them. Without this
                    // a tile truncated by a kill mid-write would fail to decode on every launch
                    // until it expired, since the failure is recorded as permanent.
                    // Bytes off a disk cache can be truncated; bytes off the wire that do not
                    // decode will not decode next time either. So the answer depends on where
                    // they came from: if evicting removed something, the cache was the suspect
                    // and this tile is worth asking the server for, now rather than next launch.
                    var wasCached = (_source as IEvictableTileSource)?.Evict(info) ?? false;
                    RecordFailure(key, permanent: !wasCached);
                    return;
                }

                _failed.TryRemove(key, out _);   // a later success clears the earlier failure

                _ready[key] = 0;
                _decoded.Enqueue((key, decoded));
                TileReady?.Invoke();
            }
            finally
            {
                _concurrency.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // The camera moved on; not an error, and the tile stays eligible for a later request.
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // The tile genuinely does not exist at this level; asking again will not help.
            System.Threading.Interlocked.Increment(ref _notFoundCount);
            _permanentlyAbsent[key] = 0;
            RecordFailure(key, permanent: true);
        }
        catch
        {
            // Rate limiting, a server error or a dropped connection: worth another try later.
            RecordFailure(key, permanent: false);
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
            _unwantedSince.TryRemove(key, out _);
            cts.Dispose();
        }
    }

    /// <summary>
    /// Called on the GL thread: hands over tiles decoded since the last frame, at most
    /// <paramref name="max"/> of them, so a burst of arrivals cannot stall a frame on uploads.
    /// </summary>
    public IEnumerable<T> TakeDecoded(int max)
    {
        // The key travels with the tile so this works for any payload — imagery or elevation —
        // without the loader knowing what it is carrying.
        for (int i = 0; i < max && _decoded.TryDequeue(out var item); i++)
        {
            _ready.TryRemove(item.Key, out _);
            yield return item.Tile;
        }
    }

    /// <summary>Drops requests for tiles no longer wanted, freeing slots for what is now on screen.</summary>
    /// <summary>Fetches abandoned because the tile left the view before they finished.</summary>
    public long CancelledCount => _cancelledCount;
    private long _cancelledCount;
    private readonly ConcurrentDictionary<TileKey, long> _unwantedSince = new();

    /// <summary>
    /// How long a tile must stay out of view before its fetch is abandoned.
    ///
    /// Cancelling the instant a tile leaves the view sounds thrifty and is the opposite. A fetch
    /// takes a few hundred milliseconds — tens of frames — so turning on the spot cancelled
    /// almost everything it had started: measured at 331 of 356 fetches on one revolution, then
    /// again on the next, and the next, because nothing ever landed to be reused.
    ///
    /// A tile that drops out of view for a moment is usually about to come back. Waiting a couple
    /// of seconds lets it arrive and go in the cache, which is what makes the second turn free.
    /// The waste is bounded by the concurrency limit: a handful of tiles at most.
    /// </summary>
    public TimeSpan CancelGrace { get; set; } = TimeSpan.FromSeconds(2);

    public void CancelExcept(IReadOnlySet<TileKey> keep)
    {
        var now = Environment.TickCount64;
        var graceMs = (long)CancelGrace.TotalMilliseconds;

        foreach (var kv in _inFlight)
        {
            if (keep.Contains(kv.Key))
            {
                _unwantedSince.TryRemove(kv.Key, out _);     // wanted again; the clock resets
                continue;
            }

            var since = _unwantedSince.GetOrAdd(kv.Key, now);
            if (now - since < graceMs) continue;

            System.Threading.Interlocked.Increment(ref _cancelledCount);
            kv.Value.Cancel();
            _unwantedSince.TryRemove(kv.Key, out _);
        }
    }

    public void ClearFailures() => _failed.Clear();

    /// <summary>True when this tile is fetched and waiting to be uploaded.</summary>
    public bool IsDecodedAndWaiting(TileKey key) => _ready.ContainsKey(key);

    public void Dispose()
    {
        _shutdown.Cancel();
        foreach (var kv in _inFlight) kv.Value.Cancel();
        _shutdown.Dispose();
        _concurrency.Dispose();
        (_source as IDisposable)?.Dispose();
    }
}
