using System.Text.Json;
using BruTile;
using BruTile.Predefined;
using TileRidge.Tiles;

namespace TileRidge.Weather;

/// <summary>
/// Weather radar as tiles, from RainViewer: what is actually falling right now, as against what
/// a model says will.
///
/// <para>Keyless and cross-origin, and the one thing the numbers cannot give you - radar sees
/// the shower two streets away that an eleven-kilometre model cell averages into a drizzle.
/// Free for non-commercial use, with a link back; see <see cref="Attribution"/>.</para>
///
/// <para>The frames move, so the path does. A manifest lists the last two hours of scans by
/// timestamp and the newest one is good for about ten minutes, which is what
/// <see cref="ManifestLife"/> is: the first tile asked for after it lapses refetches the list,
/// and every tile in that frame then shares the answer.</para>
/// </summary>
public sealed class RainViewerRadar : ITileByteSource, IDisposable
{
    /// <summary>What RainViewer asks for in return. Show it with the map's other credits.</summary>
    public const string Attribution = "Radar by RainViewer (rainviewer.com)";

    private const string ManifestUrl = "https://api.rainviewer.com/public/weather-maps.json";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _manifestLock = new(1, 1);
    private string? _frame;                 // host + path of the newest scan
    private DateTimeOffset _fetched;

    public RainViewerRadar(HttpClient? httpClient = null, string? userAgent = null, int maxLevel = 9)
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            _ownsHttp = true;
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(
                userAgent ?? "TileRidge/0.1 (+https://github.com/steven-powell/tileridge)");
        }
        Schema = new GlobalSphericalMercator("png", YAxis.OSM, 0, maxLevel, "rainviewer");
    }

    public ITileSchema Schema { get; }
    public string Name => "RainViewer radar";

    /// <summary>How long a scan is current for before the list is asked again.</summary>
    public TimeSpan ManifestLife { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>RainViewer's colour scheme, 0 to 8. 2 is the blue-to-red one most radar uses.</summary>
    public int ColourScheme { get; set; } = 2;

    /// <summary>Whether to smooth the data between radar cells.</summary>
    public bool Smooth { get; set; } = true;

    /// <summary>Whether snow is drawn in its own colours rather than as rain.</summary>
    public bool ShowSnow { get; set; } = true;

    /// <summary>When the scan on screen was taken, or null before the first one has been read.</summary>
    public DateTimeOffset? FrameTime { get; private set; }

    public async Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken)
    {
        var frame = await CurrentFrameAsync(cancellationToken).ConfigureAwait(false);
        // Not "no tile here": the list of scans has not been read yet, or could not be. Saying
        // nothing would have the loader write this tile off for good, so the first view drawn
        // while the manifest was still in the air would have holes in it for the rest of the
        // session. An exception with no status is what the loader retries.
        if (frame is null) throw new HttpRequestException("the list of radar frames is not available yet");

        var z = tileInfo.Index.Level;
        var url = $"{frame}/256/{z}/{tileInfo.Index.Col}/{tileInfo.Index.Row}/{ColourScheme}/"
                + $"{(Smooth ? 1 : 0)}_{(ShowSnow ? 1 : 0)}.png";
        // Let the status code out rather than answering with nothing. The loader reads nothing
        // as a tile that does not exist and never asks again, which is right for a 404 and
        // quite wrong for a rate limit or a server having a bad minute - and it tells those
        // apart by the exception. EnsureSuccessStatusCode carries the code along.
        using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> CurrentFrameAsync(CancellationToken cancellationToken)
    {
        if (_frame is not null && DateTimeOffset.UtcNow - _fetched < ManifestLife) return _frame;

        await _manifestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another tile in the same frame may have fetched it while this one waited.
            if (_frame is not null && DateTimeOffset.UtcNow - _fetched < ManifestLife) return _frame;

            using var response = await _http.GetAsync(ManifestUrl, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return _frame;
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var host = root.GetProperty("host").GetString();
            var radar = root.GetProperty("radar");

            // The newest observation, and only if there is none, the newest forecast. Radar is
            // worth having because it is what happened rather than what is expected, so a
            // nowcast frame is the fallback and not the preference. The nowcast list is often
            // empty, which is why this cannot simply read one of them.
            JsonElement newest = default;
            var have = false;
            if (Newest("past", out var observed)) { newest = observed; have = true; }
            else if (Newest("nowcast", out var forecast)) { newest = forecast; have = true; }
            if (!have || host is null) return _frame;

            bool Newest(string name, out JsonElement found)
            {
                found = default;
                var any = false;
                if (!radar.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array) return false;
                foreach (var entry in list.EnumerateArray()) { found = entry; any = true; }
                return any;
            }

            _frame = host + newest.GetProperty("path").GetString();
            FrameTime = DateTimeOffset.FromUnixTimeSeconds(newest.GetProperty("time").GetInt64());
            _fetched = DateTimeOffset.UtcNow;
            return _frame;
        }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException) { return _frame; }
        catch (JsonException) { return _frame; }
        finally
        {
            _manifestLock.Release();
        }
    }

    public void Dispose()
    {
        _manifestLock.Dispose();
        if (_ownsHttp) _http.Dispose();
    }
}
