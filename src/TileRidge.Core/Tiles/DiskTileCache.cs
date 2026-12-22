using System.Security.Cryptography;
using System.Text;
using BruTile;
using BruTile.Cache;

namespace TileRidge.Tiles;

/// <summary>
/// Keeps fetched tile bytes on disk between runs, so a second launch draws from the local disk
/// instead of the tile server.
///
/// This wraps BruTile's <see cref="FileCache"/> for its directory layout and expiry, and fixes
/// three behaviours that matter when a cache is shared by two running samples and the launchers
/// kill them with /F. All three were measured, not assumed:
///
/// <list type="bullet">
/// <item><b>Writes are atomic.</b> <see cref="FileCache"/> writes straight to the final path:
/// watching an 8 MB write, the destination was observable at less than its final length. A process
/// killed mid-write therefore leaves a truncated tile behind. This writes to a temporary file in
/// the same directory and moves it into place, which is atomic on NTFS and on POSIX.</item>
/// <item><b>An empty cached file is a miss, not an answer.</b> <see cref="FileCache"/> hands back a
/// zero-length array for a zero-length file. The loader reads an empty body as a legitimate
/// "nothing here" and stops asking, so one truncated file would blank that tile on every launch
/// until it expired.</item>
/// <item><b>No cache error can fail a fetch.</b> The lock inside <see cref="FileCache"/> is
/// per-instance, so two processes sharing a directory are not serialised against each other. An
/// <see cref="IOException"/> escaping into the loader would be recorded as a transient failure and
/// hold the tile blank for the backoff. Every operation here degrades to a miss instead.</item>
/// </list>
/// </summary>
public sealed class DiskTileCache
{
    private readonly FileCache? _cache;
    private long _hits, _misses, _writes, _errors;

    /// <summary>Where this cache keeps its files.</summary>
    public string Directory { get; }

    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public long Writes => Interlocked.Read(ref _writes);

    /// <summary>Cache reads and writes that failed and were treated as a miss.</summary>
    public long Errors => Interlocked.Read(ref _errors);

    /// <summary>
    /// False when the cache could not be opened at all — an unwritable location, a file where the
    /// folder should be, a full disk. Every operation then degrades to a miss, so the map still
    /// works and simply fetches as it did before. Worth surfacing somewhere: a cache that is
    /// quietly doing nothing looks exactly like one that is working.
    /// </summary>
    public bool IsUsable => _cache is not null;

    /// <summary>
    /// Creates a cache under <paramref name="directory"/>.
    /// </summary>
    /// <param name="directory">The folder to keep tiles in. One source per folder: see
    /// <see cref="For"/>.</param>
    /// <param name="format">File extension, matching the source's own ("png", "jpg").</param>
    /// <param name="expiry">How long a cached tile stays usable. Null keeps tiles indefinitely,
    /// which is only right for a source whose tiles never change.</param>
    public DiskTileCache(string directory, string format = "png", TimeSpan? expiry = null)
    {
        Directory = directory ?? throw new ArgumentNullException(nameof(directory));

        // FileCache creates the directory in its constructor and throws if it cannot. A cache is
        // an optimisation, so failing to open one must not stop the application from starting.
        try
        {
            _cache = expiry is { } t
                ? new FileCache(directory, format, t)
                : new FileCache(directory, format);
        }
        catch
        {
            _cache = null;
            Interlocked.Increment(ref _errors);
        }
    }

    /// <summary>
    /// A cache for one named source, under <see cref="DefaultRoot"/> unless told otherwise.
    ///
    /// The folder is per source and not shared, because the layout below it is
    /// <c>level/col/row.ext</c> with nothing identifying the source: pointing two sources at one
    /// folder makes each serve the other's tiles, with no error to notice. The name is sanitised
    /// for the filesystem and carries a short hash of the original, so two sources whose names
    /// differ only in characters the filesystem rejects still get separate folders.
    /// </summary>
    /// <param name="cacheKey">
    /// Identifies the source. A source's <c>Name</c> is the usual choice, but it is caller-supplied
    /// and nothing stops two sources sharing one, so pass something distinct where that is a risk.
    /// </param>
    public static DiskTileCache For(string cacheKey, string format = "png", TimeSpan? expiry = null,
        string? root = null)
    {
        if (string.IsNullOrWhiteSpace(cacheKey))
            throw new ArgumentException("A cache key is required: it names the folder.", nameof(cacheKey));

        return new DiskTileCache(Path.Combine(root ?? DefaultRoot, FolderName(cacheKey)), format, expiry);
    }

    /// <summary>
    /// Where caches go by default: the user's own cache location, never the application folder or
    /// the repository. Tiles are disposable, so this belongs with other regenerable data.
    /// </summary>
    public static string DefaultRoot
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local))
                local = Path.Combine(Path.GetTempPath(), "tileridge");
            return Path.Combine(local, "TileRidge", "tiles");
        }
    }

    /// <summary>A filesystem-safe folder name for a cache key, kept readable and kept distinct.</summary>
    public static string FolderName(string cacheKey)
    {
        var safe = new StringBuilder(cacheKey.Length);
        foreach (var c in cacheKey)
            safe.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-');

        var trimmed = safe.ToString().Trim('-');
        while (trimmed.Contains("--", StringComparison.Ordinal))
            trimmed = trimmed.Replace("--", "-", StringComparison.Ordinal);
        if (trimmed.Length > 48) trimmed = trimmed[..48].Trim('-');
        if (trimmed.Length == 0) trimmed = "source";

        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey))).ToLowerInvariant()[..8];
        return $"{trimmed}-{hash}";
    }

    /// <summary>
    /// Cached bytes, or null for a miss. Never throws: an unreadable or empty file is a miss, so a
    /// damaged cache costs a refetch rather than a blank tile.
    /// </summary>
    public byte[]? Find(TileIndex index)
    {
        if (_cache is null) { Interlocked.Increment(ref _misses); return null; }

        try
        {
            var bytes = _cache.Find(index);
            // A zero-length file reads back as an empty array, and the loader treats an empty body
            // as "this tile does not exist" and stops asking. Drop it and refetch instead.
            if (bytes is null || bytes.Length == 0)
            {
                if (bytes is not null) Evict(index);
                Interlocked.Increment(ref _misses);
                return null;
            }

            Interlocked.Increment(ref _hits);
            return bytes;
        }
        catch
        {
            Interlocked.Increment(ref _errors);
            Interlocked.Increment(ref _misses);
            return null;
        }
    }

    /// <summary>
    /// Stores bytes for a tile, atomically. Never throws, and never stores an empty body.
    /// </summary>
    public void Store(TileIndex index, byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0 || _cache is null) return;

        try
        {
            var path = _cache.GetFileName(index);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);

            // A unique temporary name in the same directory, so the move stays on one volume and
            // two processes caching the same tile cannot collide on the temporary file.
            var tmp = $"{path}.{Environment.ProcessId:x}-{Environment.CurrentManagedThreadId:x}.tmp";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, path, overwrite: true);
                Interlocked.Increment(ref _writes);
            }
            catch
            {
                // Never leave the temporary file behind: it would be counted by SizeBytes and
                // would accumulate silently every time a write failed.
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }
        catch
        {
            Interlocked.Increment(ref _errors);
        }
    }

    /// <summary>
    /// Forgets one tile. Called when cached bytes turn out not to decode, so bad bytes cost one
    /// refetch instead of persisting until they expire.
    /// </summary>
    /// <returns>True if something was actually removed.</returns>
    public bool Evict(TileIndex index)
    {
        if (_cache is null) return false;

        try
        {
            var path = _cache.GetFileName(index);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch
        {
            Interlocked.Increment(ref _errors);
            return false;
        }
    }

    /// <summary>Deletes everything this cache has stored. Never throws.</summary>
    public void Clear()
    {
        try
        {
            if (System.IO.Directory.Exists(Directory))
                System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch
        {
            Interlocked.Increment(ref _errors);
        }
    }

    /// <summary>
    /// Bytes currently on disk. Walks the folder, so call it for reporting, not per frame. There is
    /// no automatic size limit: see the README.
    /// </summary>
    public long SizeBytes()
    {
        try
        {
            if (!System.IO.Directory.Exists(Directory)) return 0;
            long total = 0;
            foreach (var f in System.IO.Directory.EnumerateFiles(Directory, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; } catch { }
            }
            return total;
        }
        catch
        {
            Interlocked.Increment(ref _errors);
            return 0;
        }
    }

    public override string ToString() => IsUsable
        ? $"{Directory} (hits {Hits}, misses {Misses}, writes {Writes}, errors {Errors})"
        : $"{Directory} (unusable: not caching)";
}
