using BruTile;
using BruTile.Predefined;
using TileRidge.Tiles;
using Xunit;

namespace TileRidge.Tests;

/// <summary>
/// The disk cache is only worth having if a second launch does not hit the network, and only safe
/// if a damaged cache costs a refetch rather than a blank tile. Both are checked here against a
/// counting inner source, because the loader's own RequestCount cannot tell a cache hit from a
/// fetch: it counts the request, not where the bytes came from.
/// </summary>
public class DiskTileCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "tileridge-cache-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    /// <summary>An inner source that counts what actually reaches it and can be told what to return.</summary>
    private sealed class CountingSource : ITileByteSource
    {
        private readonly byte[]? _payload;
        public int Calls;

        public CountingSource(byte[]? payload, string name = "counting") { _payload = payload; Name = name; }

        public ITileSchema Schema { get; } = new GlobalSphericalMercator("png", YAxis.OSM, 0, 20, "test");
        public string Name { get; }

        public Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(_payload);
        }
    }

    private static TileInfo Tile(int col = 3, int row = 4, int level = 7) =>
        new() { Index = new TileIndex(col, row, level), Extent = new Extent(0, 0, 1, 1) };

    private static readonly byte[] Payload = [1, 2, 3, 4, 5, 6, 7, 8];

    [Fact]
    public async Task Second_run_is_served_from_disk_without_touching_the_source()
    {
        var first = new CountingSource(Payload);
        var a = first.WithDiskCache("source-a", root: _root);
        Assert.Equal(Payload, await a.GetTileAsync(Tile(), default));
        Assert.Equal(1, first.Calls);

        // A brand new source and a brand new cache object over the same folder: this is what the
        // next launch of the app looks like.
        var second = new CountingSource(Payload);
        var b = second.WithDiskCache("source-a", root: _root);
        Assert.Equal(Payload, await b.GetTileAsync(Tile(), default));
        Assert.Equal(0, second.Calls);
    }

    [Fact]
    public async Task Two_sources_do_not_serve_each_others_tiles()
    {
        // The layout under a cache folder is level/col/row with nothing naming the source, so
        // sharing one folder would be silent corruption rather than an error.
        byte[] other = [9, 9, 9];
        var sa = new CountingSource(Payload, "imagery");
        var sb = new CountingSource(other, "elevation");

        Assert.Equal(Payload, await sa.WithDiskCache("imagery", root: _root).GetTileAsync(Tile(), default));

        var b = sb.WithDiskCache("elevation", root: _root);
        Assert.Equal(other, await b.GetTileAsync(Tile(), default));
        Assert.Equal(1, sb.Calls);   // it fetched its own, rather than serving the first source's
    }

    [Fact]
    public async Task A_truncated_cache_file_is_refetched_rather_than_served()
    {
        var source = new CountingSource(Payload);
        var cached = (CachingTileByteSource)source.WithDiskCache("trunc", root: _root);
        await cached.GetTileAsync(Tile(), default);
        Assert.Equal(1, source.Calls);

        // What a process killed mid-write leaves behind. FileCache hands a zero-length file back
        // as an empty array, which the loader reads as "this tile does not exist".
        var file = Directory.EnumerateFiles(cached.Cache.Directory, "*", SearchOption.AllDirectories).Single();
        File.WriteAllBytes(file, []);

        var again = await cached.GetTileAsync(Tile(), default);
        Assert.Equal(Payload, again);
        Assert.Equal(2, source.Calls);
    }

    [Fact]
    public async Task An_empty_response_is_never_stored()
    {
        // "Nothing here" is a real answer, but storing it would turn a temporary gap into a
        // permanent one on every later launch.
        var source = new CountingSource([]);
        var cached = (CachingTileByteSource)source.WithDiskCache("empty", root: _root);

        Assert.Empty((await cached.GetTileAsync(Tile(), default))!);
        Assert.Equal(0, cached.Cache.Writes);

        await cached.GetTileAsync(Tile(), default);
        Assert.Equal(2, source.Calls);   // asked again, not answered from disk
    }

    [Fact]
    public async Task Evict_drops_a_tile_so_undecodable_bytes_cost_one_refetch()
    {
        var source = new CountingSource(Payload);
        var cached = (CachingTileByteSource)source.WithDiskCache("evict", root: _root);
        await cached.GetTileAsync(Tile(), default);

        cached.Evict(Tile());

        await cached.GetTileAsync(Tile(), default);
        Assert.Equal(2, source.Calls);
    }

    /// <summary>
    /// The loader's own hook, not the cache's. Bytes that will not decode have to be dropped from
    /// the cache by the loader, or a tile truncated to something non-empty would fail to decode on
    /// every launch — the failure is recorded, so nothing would ever ask for it again.
    /// </summary>
    [Fact]
    public async Task The_loader_drops_cached_bytes_that_will_not_decode()
    {
        var realPng = ImageTileDecoderTestPng();
        var source = new CountingSource(realPng);
        var cached = (CachingTileByteSource)source.WithDiskCache("undecodable", root: _root);

        // Prime the cache, then corrupt the file with bytes that are not empty and not an image:
        // what a process killed part-way through a write leaves behind.
        await cached.GetTileAsync(Tile(), default);
        var file = Directory.EnumerateFiles(cached.Cache.Directory, "*", SearchOption.AllDirectories).Single();
        File.WriteAllBytes(file, [0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0]);
        Assert.True(File.Exists(file));

        using var loader = new TileLoader<DecodedTile>(cached, ImageTileDecoder.Decode)
        {
            RetryBaseDelay = TimeSpan.FromMinutes(5)
        };
        var key = new TileKey(7, 3, 4);
        loader.Request(key, new Extent(0, 0, 1, 1));
        await WaitUntil(() => loader.HasFailed(key) || !File.Exists(file));

        Assert.False(File.Exists(file), "the loader must drop cached bytes that do not decode");

        // And because the bad bytes came from the cache rather than the server, the tile is worth
        // asking for again in this session, not held as a permanent absence until the next launch.
        loader.RetryBaseDelay = TimeSpan.Zero;
        Assert.False(loader.HasFailed(key),
            "an undecodable *cached* tile is transient: the server has not been asked yet");
    }

    /// <summary>A 1x1 PNG, so the decoder has something real to succeed on.</summary>
    private static byte[] ImageTileDecoderTestPng() =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0xFC, 0xCF, 0xC0, 0x50,
        0x0F, 0x00, 0x04, 0x85, 0x01, 0x80, 0x84, 0xA9, 0x8C, 0x21, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45,
        0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82,
    ];

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs) await Task.Delay(10);
    }

    [Fact]
    public async Task Expired_tiles_are_refetched()
    {
        var source = new CountingSource(Payload);
        var cached = source.WithDiskCache("expiring", expiry: TimeSpan.FromMilliseconds(200), root: _root);
        await cached.GetTileAsync(Tile(), default);

        await Task.Delay(500);

        await cached.GetTileAsync(Tile(), default);
        Assert.Equal(2, ((CountingSource)source).Calls);
    }

    [Fact]
    public void A_cache_error_is_a_miss_and_never_throws()
    {
        // A file where the cache wants a directory: every operation has to degrade to a miss,
        // because an exception reaching the loader is recorded as a transient failure and leaves
        // the tile blank for the whole backoff.
        var dir = Path.Combine(_root, "blocked");
        Directory.CreateDirectory(_root);
        File.WriteAllText(dir, "not a directory");

        var cache = new DiskTileCache(dir);            // must not throw on construction either
        Assert.False(cache.IsUsable);
        Assert.Null(cache.Find(Tile().Index));
        cache.Store(Tile().Index, Payload);        // must not throw
        cache.Evict(Tile().Index);                 // must not throw
        Assert.Equal(0, cache.Writes);
        Assert.True(cache.Errors > 0);
    }

    [Fact]
    public void Folder_names_stay_distinct_when_sanitising_collapses_them()
    {
        // "Esri World Imagery" and "Esri/World/Imagery" sanitise to the same readable stem, so the
        // hash is what keeps them apart.
        var a = DiskTileCache.FolderName("Esri World Imagery");
        var b = DiskTileCache.FolderName("Esri/World/Imagery");
        Assert.NotEqual(a, b);
        Assert.StartsWith("esri-world-imagery-", a);

        Assert.Equal(a, DiskTileCache.FolderName("Esri World Imagery"));   // stable across runs
        Assert.DoesNotContain(Path.GetInvalidFileNameChars(), a.Contains);
    }

    [Fact]
    public void A_blank_cache_key_is_refused_rather_than_sharing_one_folder()
    {
        Assert.Throws<ArgumentException>(() => DiskTileCache.For("  "));
        Assert.Throws<ArgumentException>(() => new CountingSource(Payload, "").WithDiskCache(root: _root));
    }

    [Fact]
    public async Task Hits_and_writes_are_counted_so_the_cache_can_be_seen_working()
    {
        var source = new CountingSource(Payload);
        var cached = (CachingTileByteSource)source.WithDiskCache("stats", root: _root);

        await cached.GetTileAsync(Tile(1, 1, 1), default);
        await cached.GetTileAsync(Tile(1, 1, 1), default);
        await cached.GetTileAsync(Tile(2, 2, 2), default);

        Assert.Equal(1, cached.Cache.Hits);
        Assert.Equal(2, cached.Cache.Misses);
        Assert.Equal(2, cached.Cache.Writes);
        Assert.True(cached.Cache.SizeBytes() >= Payload.Length * 2);
    }
}
