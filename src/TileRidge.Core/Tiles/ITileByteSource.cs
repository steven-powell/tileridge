using BruTile;

namespace TileRidge.Tiles;

/// <summary>
/// One way to ask for tile bytes. BruTile splits fetching across <see cref="IHttpTileSource"/> and
/// <see cref="ILocalTileSource"/> with no shared method, so this unifies them for the loader.
/// </summary>
public interface ITileByteSource
{
    ITileSchema Schema { get; }
    string Name { get; }
    Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken);
}

/// <summary>Adapts any BruTile <see cref="ITileSource"/>, supplying the HttpClient an HTTP source needs.</summary>
public sealed class BruTileByteSource : ITileByteSource, IDisposable
{
    private readonly ITileSource _source;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public BruTileByteSource(ITileSource source, HttpClient? httpClient = null, string? userAgent = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            _ownsHttp = true;
            // Public tile servers reject or throttle clients with no user agent. Keep it generic:
            // never put the end user's identity in an outgoing request.
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent ?? "TileRidge/0.1 (+https://github.com/steven-powell/tileridge)");
        }
    }

    public ITileSchema Schema => _source.Schema;
    public string Name => _source.Name;

    public async Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken) => _source switch
    {
        IHttpTileSource http => await http.GetTileAsync(_http, tileInfo, cancellationToken).ConfigureAwait(false),
        ILocalTileSource local => await local.GetTileAsync(tileInfo).ConfigureAwait(false),
        _ => throw new NotSupportedException(
            $"Tile source '{_source.GetType().Name}' is neither IHttpTileSource nor ILocalTileSource.")
    };

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
