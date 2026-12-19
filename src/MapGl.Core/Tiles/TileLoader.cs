using System.Collections.Concurrent;
using BruTile;

namespace MapGl.Tiles;

/// <summary>
/// Fetches and decodes tiles off the render thread, bounded in flight, and publishes finished
/// pixels for the GL thread to pick up. Requests already in flight are never duplicated, and a
/// request the camera has moved past is dropped rather than finished.
///
/// A tile that is wanted does not immediately become a task. It joins a pending set the loader
/// owns and re-orders, and a worker picks the most recently wanted tile when a slot frees. That
/// shape matters more than it sounds:
///
/// <list type="bullet">
/// <item><b>Order.</b> The previous version started a task per wanted tile which parked on a
/// <see cref="SemaphoreSlim"/>, and that queue is first-in-first-out. A tile the camera is looking
/// at now therefore waited behind every tile it had already passed — measured at 578 tasks parked
/// behind six slots. Re-ordering a set is the only way the current view can go first.</item>
/// <item><b>Silence.</b> Dropping a pending tile is a dictionary remove. Dropping a parked task
/// meant cancelling it, and a cancelled fetch throws: 236 to 392 first-chance exceptions a second
/// while panning. Nothing is wrong with that in itself — they were caught and the tile was simply
/// refetched later — but every one of them stops all threads under a debugger, which is where
/// people watch their own application.</item>
/// <item><b>A started fetch is never abandoned.</b> It is at most a handful of tiles, it is
/// already paid for, and letting it land puts it in the cache, which is what makes coming back
/// to a view free.</item>
/// </list>
/// </summary>
/// <typeparam name="T">
/// What a tile decodes to. Imagery decodes to <see cref="DecodedTile"/> pixels; elevation decodes
/// to a <see cref="Terrain.HeightTile"/>. The fetching, de-duplication, ordering and retry policy
/// are identical for both, so they are written once here.
/// </typeparam>
public sealed class TileLoader<T> : IDisposable where T : class
{
    private readonly ITileByteSource _source;
    private readonly Func<TileKey, byte[], T?> _decode;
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
    private long _cancelledCount;

    /// <summary>A failed attempt, with enough state to decide whether to try again.</summary>
    private readonly record struct Failure(int Attempts, DateTime LastAttemptUtc, bool Permanent);

    /// <summary>A tile that is wanted but has not started fetching.</summary>
    private sealed class Pending
    {
        public Extent Extent;
        /// <summary>When this tile was last asked for. Newest goes first.</summary>
        public long WantedAt;
        /// <summary>When it stopped being asked for, or 0 while it is still wanted.</summary>
        public long UnwantedSince;
    }

    // One lock covers the pending set, the in-flight set and the active count, because a decision
    // to start a fetch reads all three and they must agree.
    private readonly object _gate = new();
    private readonly Dictionary<TileKey, Pending> _pending = new();
    private readonly HashSet<TileKey> _inFlight = new();
    private int _active;
    private readonly int _maxConcurrent;
    private readonly CancellationTokenSource _shutdown = new();

    public TileLoader(ITileByteSource source, Func<TileKey, byte[], T?> decode, int maxConcurrentRequests = 6)
    {
        _source = source;
        _decode = decode;
        _maxConcurrent = Math.Max(1, maxConcurrentRequests);
    }

    /// <summary>Raised when a tile becomes available, so the host can schedule a redraw.</summary>
    public event Action? TileReady;

    /// <summary>
    /// Tiles wanted and not yet delivered: fetching plus waiting for a slot. Both count, because a
    /// view is not settled while tiles are still queued, and a settle loop that only watched the
    /// started ones would call a half-loaded view finished.
    /// </summary>
    public int InFlightCount
    {
        get { lock (_gate) return _inFlight.Count + _pending.Count; }
    }

    /// <summary>Tiles actually being fetched right now, at most the concurrency limit.</summary>
    public int ActiveFetchCount { get { lock (_gate) return _active; } }

    /// <summary>Tiles wanted and waiting for a slot.</summary>
    public int PendingCount { get { lock (_gate) return _pending.Count; } }

    public int FailedCount => _failed.Count;

    /// <summary>Tiles decoded and waiting for the GL thread to upload them.</summary>
    public int PendingDecoded => _decoded.Count;

    /// <summary>Fetches actually started since the loader was created. A counter that keeps
    /// climbing on a settled view means something is asking for work that is already done.</summary>
    public long RequestCount => Interlocked.Read(ref _requestCount);

    /// <summary>
    /// Fetches that came back 404. Compare with <see cref="NotFoundDistinct"/>: equal means
    /// each absent tile was asked for once, which is what a coverage gap looks like. A total
    /// climbing past the distinct count means something is re-asking for a tile already known
    /// to be absent.
    /// </summary>
    public long NotFoundCount => Interlocked.Read(ref _notFoundCount);

    /// <summary>Tiles known to be permanently absent.</summary>
    public int NotFoundDistinct => _permanentlyAbsent.Count;

    /// <summary>
    /// Tiles dropped from the pending set because the camera moved past them before a slot came
    /// free. No work was wasted: nothing had been fetched, and the tile stays eligible for a later
    /// request. A fetch already started is never counted here, because it is never abandoned.
    /// </summary>
    public long CancelledCount => Interlocked.Read(ref _cancelledCount);

    /// <summary>How long to wait before retrying a tile, doubling per attempt.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Attempts before a tile is given up on for this session.</summary>
    public int MaxAttempts { get; set; } = 4;

    /// <summary>
    /// How long a tile must stay out of view before it is dropped from the pending set.
    ///
    /// Dropping the instant a tile leaves the view sounds thrifty and is the opposite. A tile that
    /// drops out of view for a moment is usually about to come back, and a turn on the spot sweeps
    /// a disc several screenfuls wide: holding the whole sweep pending is what lets a second turn
    /// cost nothing. The cost of holding one is a dictionary entry.
    /// </summary>
    public TimeSpan CancelGrace { get; set; } = TimeSpan.FromSeconds(2);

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

    /// <summary>
    /// Says this tile is wanted. It starts fetching when a slot is free and it is the most wanted
    /// thing waiting; until then it costs a dictionary entry.
    /// </summary>
    public void Request(TileKey key, Extent extent)
    {
        if (_shutdown.IsCancellationRequested) return;
        // HasFailed, not a plain membership test: a 429 or a dropped connection is recorded with
        // a backoff and is meant to be retried once that window passes. Testing membership kept
        // the key out for the rest of the session, so "retried after backoff" never happened.
        if (HasFailed(key)) return;
        // Already fetched and waiting for the GL thread. Uploads are capped per frame, so this
        // queue can be hundreds deep; asking for these again each frame re-fetches and re-decodes
        // the same tiles forever. Measured in the browser: 3,600 requests for a settled 150-tile
        // view, climbing at about 25 a second.
        if (_ready.ContainsKey(key)) return;

        var now = Environment.TickCount64;
        lock (_gate)
        {
            if (_inFlight.Contains(key)) return;
            if (_pending.TryGetValue(key, out var existing))
            {
                // Still wanted, so it moves to the front of the queue and its clock resets.
                existing.WantedAt = now;
                existing.UnwantedSince = 0;
                return;
            }
            _pending[key] = new Pending { Extent = extent, WantedAt = now, UnwantedSince = 0 };
        }

        Pump();
    }

    /// <summary>
    /// Starts fetches while slots are free, most recently wanted first.
    ///
    /// Called when a tile is wanted and again whenever one finishes, so there are no worker
    /// threads of its own to go wrong — which also makes it work unchanged in a browser, where
    /// there is only ever one thread.
    /// </summary>
    private void Pump()
    {
        // Collected under the lock and started outside it: starting a fetch runs user code as far
        // as its first await, and that must not happen while holding the gate.
        List<(TileKey Key, Extent Extent)>? starting = null;

        lock (_gate)
        {
            while (_active < _maxConcurrent && _pending.Count > 0)
            {
                TileKey bestKey = default;
                Pending? best = null;
                foreach (var kv in _pending)
                {
                    // Newest first; on a tie — everything asked for in the same frame ties — the
                    // coarser tile, because it covers more ground and is what a tile without its
                    // own imagery falls back to.
                    //
                    // The tie-break is not worth much, and it is worth saying so. Measured against
                    // breaking ties by the order the selector asked in, over the same travelling
                    // pans: tiles drawn 30/29/54/35% against 30/28/41/24%, and the view centre
                    // holding its own texture 1/0/16/5% against 7/0/3/8%. Coarsest-first wins on
                    // the first and loses on the second, inside the run-to-run spread of both.
                    //
                    // What those numbers really say is that ordering is not the constraint while
                    // travelling. Six concurrent fetches is about 45 tiles a second against a
                    // frame that wants 130 new ones, so most of the view is drawn from a coarse
                    // ancestor whatever order the queue is in. Raising maxConcurrentRequests is
                    // the lever, and it is pointed at someone else's free tile server.
                    if (best is null
                        || kv.Value.WantedAt > best.WantedAt
                        || (kv.Value.WantedAt == best.WantedAt && kv.Key.Level < bestKey.Level))
                    {
                        best = kv.Value;
                        bestKey = kv.Key;
                    }
                }
                if (best is null) break;

                _pending.Remove(bestKey);
                _inFlight.Add(bestKey);
                _active++;
                Interlocked.Increment(ref _requestCount);
                (starting ??= new()).Add((bestKey, best.Extent));
            }
        }

        if (starting is null) return;
        foreach (var (key, extent) in starting)
        {
            // Task.Run, and it has to be. A source that answers from a disk cache returns a
            // completed task, so LoadAsync would run start to finish on whichever thread called
            // Pump — reading the file, decoding the tile and, for building tiles, parsing and
            // triangulating a vector tile. That thread is the render thread, because Request is
            // called from inside the frame. Measured with a warm cache: the request phase went
            // from 0.3 ms to 16.3 ms and the building pass to 116 ms.
            //
            // It also breaks a recursion. A finished fetch calls Pump, which would run the next
            // cache hit inline, which calls Pump again: one stack frame per consecutive hit, and
            // a StackOverflowException cannot be caught.
            //
            // In a browser there is one thread and this only defers the work to the next turn of
            // the loop, which is enough for both.
            _ = Task.Run(() => LoadAsync(key, extent), CancellationToken.None);
        }
    }

    private async Task LoadAsync(TileKey key, Extent extent)
    {
        var info = new TileInfo { Index = new TileIndex(key.Col, key.Row, key.Level), Extent = extent };
        try
        {
            // Only shutdown cancels a started fetch. Abandoning one mid-flight threw a cascade of
            // first-chance exceptions and threw away bytes that were nearly paid for.
            var bytes = await _source.GetTileAsync(info, _shutdown.Token).ConfigureAwait(false);
            if (bytes is null || bytes.Length == 0)
            {
                // An empty body is a legitimate "nothing here", so do not keep asking.
                RecordFailure(key, permanent: true);
                return;
            }

            var decoded = _decode(key, bytes);
            if (decoded is null)
            {
                // Bytes off a disk cache can be truncated; bytes off the wire that do not decode
                // will not decode next time either. So the answer depends on where they came from:
                // if evicting removed something, the cache was the suspect and this tile is worth
                // asking the server for, now rather than next launch.
                var wasCached = (_source as IEvictableTileSource)?.Evict(info) ?? false;
                RecordFailure(key, permanent: !wasCached);
                return;
            }

            _failed.TryRemove(key, out _);   // a later success clears the earlier failure

            _ready[key] = 0;
            _decoded.Enqueue((key, decoded));
            TileReady?.Invoke();
        }
        catch (OperationCanceledException)
        {
            // Shutdown. Not an error, and nothing is left to redraw.
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // The tile genuinely does not exist at this level; asking again will not help.
            Interlocked.Increment(ref _notFoundCount);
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
            lock (_gate)
            {
                _inFlight.Remove(key);
                _active--;
            }
            if (!_shutdown.IsCancellationRequested) Pump();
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

    /// <summary>
    /// Says which tiles are still wanted. Anything pending and not in the set is dropped once it
    /// has been unwanted for <see cref="CancelGrace"/>; anything already fetching is left to
    /// finish.
    /// </summary>
    public void CancelExcept(IReadOnlySet<TileKey> keep)
    {
        var now = Environment.TickCount64;
        var graceMs = (long)CancelGrace.TotalMilliseconds;
        int dropped = 0;

        lock (_gate)
        {
            List<TileKey>? remove = null;
            foreach (var kv in _pending)
            {
                if (keep.Contains(kv.Key)) { kv.Value.UnwantedSince = 0; continue; }
                if (kv.Value.UnwantedSince == 0) { kv.Value.UnwantedSince = now; continue; }
                if (now - kv.Value.UnwantedSince >= graceMs) (remove ??= new()).Add(kv.Key);
            }

            if (remove is not null)
                foreach (var key in remove)
                    if (_pending.Remove(key)) dropped++;
        }

        if (dropped > 0) Interlocked.Add(ref _cancelledCount, dropped);
        // Dropping may have changed nothing about the slots, but a tile asked for this frame may
        // still be waiting behind one that just finished.
        Pump();
    }

    public void ClearFailures() => _failed.Clear();

    /// <summary>True when this tile is fetched and waiting to be uploaded.</summary>
    public bool IsDecodedAndWaiting(TileKey key) => _ready.ContainsKey(key);

    public void Dispose()
    {
        _shutdown.Cancel();
        lock (_gate) _pending.Clear();
        _shutdown.Dispose();
        (_source as IDisposable)?.Dispose();
    }
}
