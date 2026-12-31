using BruTile;
using BruTile.Predefined;
using TileRidge.Tiles;

namespace TileRidge.Planets;

/// <summary>
/// One equirectangular layer from NASA's Solar System Treks.
///
/// <para>Trek publishes a WMTS layer per product per body, keyless and with CORS open, at
/// <c>tiles/{Body}/EQ/{Layer}/1.0.0/default/default028mm/{z}/{y}/{x}.{ext}</c>. Note the order:
/// <b>row before column</b>, which is the WMTS RESTful convention and the opposite way round
/// from the XYZ tiles everything else here speaks.</para>
///
/// <para>This is not meant to be used on its own - its tiles are in the wrong projection for the
/// engine. Wrap it in <see cref="EquirectangularSource"/>, which is what
/// <see cref="PlanetaryBody.CreateSource"/> does.</para>
///
/// <para>Two things about the service are worth knowing. The image format differs per layer -
/// JPEG for most photographic mosaics, PNG for others - and asking for the wrong one gives a
/// 404, so the format is carried with the layer rather than guessed. And a request outside a
/// layer's grid answers <b>200 with a blank tile</b> rather than 404, so a level read from
/// anywhere but the layer's own capabilities shows up as black ground and not as an error.</para>
/// </summary>
public sealed class TrekTileSource : ITileByteSource, IDisposable
{
    private const string Root = "https://trek.nasa.gov/tiles";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _body;
    private readonly string _layer;
    private readonly string _extension;

    public TrekTileSource(string body, string layer, string extension, int maxLevel, HttpClient? httpClient = null)
    {
        _body = body ?? throw new ArgumentNullException(nameof(body));
        _layer = layer ?? throw new ArgumentNullException(nameof(layer));
        _extension = extension ?? throw new ArgumentNullException(nameof(extension));
        Name = $"{body}/{layer}";
        MaxLevel = maxLevel;
        if (httpClient is not null) { _http = httpClient; _ownsHttp = false; }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            _ownsHttp = true;
            // Generic by design: never put the end user's identity in an outgoing request.
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("TileRidge/0.1 (+https://github.com/steven-powell/tileridge)");
        }
        // The schema is here to satisfy the interface and is not what places these tiles - the
        // grid is equirectangular, which BruTile's predefined schemas cannot describe.
        Schema = new GlobalSphericalMercator("rgba", YAxis.OSM, 0, Math.Max(0, maxLevel), Name);
    }

    public ITileSchema Schema { get; }
    public string Name { get; }

    /// <summary>The deepest level this layer publishes, from its own WMTS capabilities.</summary>
    public int MaxLevel { get; }

    public async Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken)
    {
        var z = tileInfo.Index.Level;
        var x = tileInfo.Index.Col;
        var y = tileInfo.Index.Row;
        var url = $"{Root}/{_body}/EQ/{_layer}/1.0.0/default/default028mm/{z}/{y}/{x}.{_extension}";
        using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
