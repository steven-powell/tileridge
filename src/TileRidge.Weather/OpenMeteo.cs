using System.Globalization;
using System.Text.Json;

namespace TileRidge.Weather;

/// <summary>
/// Fetches the weather as numbers, from Open-Meteo.
///
/// <para>Numbers rather than pictures, which is the whole reason this is the source. A radar
/// image can be laid over a map and nothing else; a grid of readings can be painted as a field,
/// labelled with a figure, pointed at by an arrow, turned into rain falling past the camera and
/// used to put a cloud in the sky - all of them agreeing with each other, because they are the
/// same numbers.</para>
///
/// <para>Free, keyless, and global, with cross-origin headers so the browser head can call it
/// too. The free tier is non-commercial and asks for attribution; its published limits are
/// 10,000 calls a day, 5,000 an hour and 600 a minute, and their own rule for what counts as
/// more than one call is more than ten variables or more than two weeks of data - this asks for
/// six variables and the current hour, so one request. Their pricing calculator does have a
/// locations input, so do not take a hundred places in one request to be free; it is at least
/// the one call. A view costs one request and <see cref="WeatherOverlay.MinGapBetweenFetches"/>
/// holds a drag to one every ten seconds, which is a few hundred in a long session.</para>
/// </summary>
public sealed class OpenMeteoClient : IDisposable
{
    /// <summary>What Open-Meteo asks to be credited with. Show it wherever the map's credits go.</summary>
    public const string Attribution = "Weather data by Open-Meteo.com (CC BY 4.0)";

    private const string Endpoint = "https://api.open-meteo.com/v1/forecast";
    private const string Fields = "temperature_2m,precipitation,snowfall,cloud_cover,wind_speed_10m,wind_direction_10m";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public OpenMeteoClient(HttpClient? httpClient = null, string? userAgent = null)
    {
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            _ownsHttp = true;
            // Generic on purpose: never put the person using the map into an outgoing request.
            _http.DefaultRequestHeaders.UserAgent.ParseAdd(
                userAgent ?? "TileRidge/0.1 (+https://github.com/steven-powell/tileridge)");
        }
    }

    /// <summary>
    /// The most posts one call will ask for. Open-Meteo takes a comma-separated list of places
    /// and answers them together; a hundred came back in fifty kilobytes, measured, and a
    /// hundred is already more icons than a frame can show without them touching.
    /// </summary>
    public int MaxPoints { get; set; } = 100;

    /// <summary>
    /// Reads the weather over a rectangle, on a lattice of at most <see cref="MaxPoints"/> posts.
    ///
    /// <para>The lattice is the one the symbols will stand on, so it is built square in degrees
    /// of longitude and latitude rather than square on the ground. That is wrong at high
    /// latitudes - the posts crowd together east to west - and right for the thing it is for,
    /// which is a tidy row of readings across the frame rather than a projection-correct mesh.</para>
    /// </summary>
    public async Task<WeatherSnapshot?> FetchAsync(double west, double south, double east, double north,
                                                   int columns = 9, int rows = 7,
                                                   CancellationToken cancellationToken = default)
    {
        if (east <= west || north <= south) return null;
        columns = Math.Max(2, columns);
        rows = Math.Max(2, rows);
        while (columns * rows > MaxPoints && (columns > 2 || rows > 2))
        {
            if (columns >= rows) columns--; else rows--;
        }

        var stepLon = (east - west) / (columns - 1);
        var stepLat = (north - south) / (rows - 1);

        var lats = new string[columns * rows];
        var lons = new string[columns * rows];
        var at = 0;
        for (var row = 0; row < rows; row++)
            for (var col = 0; col < columns; col++)
            {
                lats[at] = (south + stepLat * row).ToString("0.####", CultureInfo.InvariantCulture);
                lons[at] = (west + stepLon * col).ToString("0.####", CultureInfo.InvariantCulture);
                at++;
            }

        var url = $"{Endpoint}?latitude={string.Join(',', lats)}&longitude={string.Join(',', lons)}"
                + $"&current={Fields}&timezone=UTC";

        string json;
        try
        {
            using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException) { return null; }

        var readings = Parse(json, lons, lats);
        if (readings is null || readings.Count == 0) return null;
        return new WeatherSnapshot(readings, west, south, stepLon, stepLat, columns, rows, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Turns the answer into readings, keeping the place we asked about rather than the one the
    /// model answered for.
    ///
    /// <para>Open-Meteo snaps every request to its own grid and tells you where it landed, which
    /// is honest and not what a lattice of symbols wants: two posts a few kilometres apart snap
    /// to the same cell, and two icons end up on the same pixel. The reading is the model's; the
    /// position is ours.</para>
    /// </summary>
    private static List<WeatherReading>? Parse(string json, string[] lons, string[] lats)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            // One place comes back as an object, several as an array.
            var places = root.ValueKind == JsonValueKind.Array
                ? root.EnumerateArray().ToList()
                : new List<JsonElement> { root };

            var readings = new List<WeatherReading>(places.Count);
            for (var i = 0; i < places.Count; i++)
            {
                if (!places[i].TryGetProperty("current", out var now)) continue;
                readings.Add(new WeatherReading(
                    Lon: double.Parse(lons[Math.Min(i, lons.Length - 1)], CultureInfo.InvariantCulture),
                    Lat: double.Parse(lats[Math.Min(i, lats.Length - 1)], CultureInfo.InvariantCulture),
                    TemperatureC: Number(now, "temperature_2m"),
                    PrecipitationMm: Number(now, "precipitation"),
                    SnowfallCm: Number(now, "snowfall"),
                    CloudCoverPercent: Number(now, "cloud_cover"),
                    WindSpeedKmh: Number(now, "wind_speed_10m"),
                    WindFromDegrees: Number(now, "wind_direction_10m")));
            }
            return readings;
        }
        catch (JsonException)
        {
            return null;
        }

        static double Number(JsonElement element, string name)
            => element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
                ? v.GetDouble()
                : double.NaN;
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
