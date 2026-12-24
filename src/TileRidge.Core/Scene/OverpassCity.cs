using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TileRidge.Scene;

/// <summary>
/// Fetches one district of OpenStreetMap buildings and streets from Overpass and converts it into
/// the compact form <see cref="CityScene.Load(Stream, int, int)"/> reads.
///
/// Used twice: by tools/TileRidge.BakeCity, which writes the file the samples ship, and by the
/// samples themselves, which fetch the view on demand. One copy of the query and the conversion,
/// so the two cannot drift.
///
/// Overpass is a shared free service that takes the better part of a minute for even a few blocks
/// and sometimes simply refuses. Everything here is cancellable and reports as it goes, because a
/// caller with a window has to stay answerable while it waits.
/// </summary>
public static class OverpassCity
{
    /// <summary>The main instance. Only it carries the whole planet.</summary>
    public const string DefaultEndpoint = "https://overpass-api.de/api/interpreter";

    /// <summary>
    /// The credit a district carries, whether it was fetched here or baked by the tool.
    ///
    /// Required whenever one is on screen: the data is OpenStreetMap's, under the Open Database
    /// Licence, and that is a condition of using it rather than a courtesy.
    /// </summary>
    public const string Attribution = "Buildings © OpenStreetMap contributors (ODbL)";

    /// <summary>
    /// The largest box this will ask for, in degrees of latitude.
    ///
    /// A tilted view reaches the horizon, so the visible extent of a map is no guide at all to
    /// what is reasonable to ask a free service for. Roughly 2.2 km north to south.
    /// </summary>
    public const double MaxSpanDegrees = 0.02;

    /// <summary>The Overpass QL for one bounding box: buildings and roads, with geometry.</summary>
    public static string QueryFor(double south, double west, double north, double east)
    {
        var s = south.ToString("R", CultureInfo.InvariantCulture);
        var w = west.ToString("R", CultureInfo.InvariantCulture);
        var n = north.ToString("R", CultureInfo.InvariantCulture);
        var e = east.ToString("R", CultureInfo.InvariantCulture);
        return $"[out:json][timeout:90];(way[building]({s},{w},{n},{e});"
             + $"way[highway]({s},{w},{n},{e}););out geom;";
    }

    /// <summary>
    /// Shrinks a box around its own centre until it is no larger than <see cref="MaxSpanDegrees"/>
    /// each way, so a tilted view asking for the horizon asks for a district instead.
    /// </summary>
    public static (double South, double West, double North, double East) Clamp(
        double south, double west, double north, double east)
    {
        var cy = (south + north) * 0.5;
        var cx = (west + east) * 0.5;
        // Longitude spans less ground than latitude away from the equator, so the east-west
        // allowance grows with latitude to keep the box roughly square on the ground.
        var lonScale = Math.Max(0.15, Math.Cos(cy * Math.PI / 180));
        var halfLat = Math.Min(Math.Abs(north - south) * 0.5, MaxSpanDegrees * 0.5);
        var halfLon = Math.Min(Math.Abs(east - west) * 0.5, MaxSpanDegrees * 0.5 / lonScale);
        return (cy - halfLat, cx - halfLon, cy + halfLat, cx + halfLon);
    }

    /// <summary>What a fetch produced.</summary>
    /// <param name="Json">The district, in the form CityScene reads. Empty when the fetch failed.</param>
    /// <param name="Buildings">How many footprints came back.</param>
    /// <param name="Streets">How many drivable ways came back.</param>
    /// <param name="Classified">How many buildings OpenStreetMap's own tags identified.</param>
    /// <param name="Elapsed">How long Overpass took.</param>
    public readonly record struct Result(
        string Json, int Buildings, int Streets, int Classified, TimeSpan Elapsed);

    /// <summary>
    /// Asks Overpass for a box and converts the answer. Retries a transient refusal a few times
    /// with a growing wait; returns a result with an empty <see cref="Result.Json"/> if it never
    /// answers.
    /// </summary>
    /// <param name="http">The client to use. The caller owns it and sets its own user agent.</param>
    /// <param name="name">A name for the district, carried into the file.</param>
    /// <param name="progress">Called with a line a caller can show while it waits.</param>
    public static async Task<Result> FetchAsync(
        HttpClient http, string name,
        double south, double west, double north, double east,
        Action<string>? progress = null,
        string endpoint = DefaultEndpoint,
        int attempts = 6,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);

        var query = QueryFor(south, west, north, east);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var body = "";
        var host = new Uri(endpoint).Host;

        for (var attempt = 0; attempt < attempts && body.Length == 0; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var resp = await http.GetAsync(endpoint + "?data=" + Uri.EscapeDataString(query),
                                               cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    progress?.Invoke($"{host}: {(int)resp.StatusCode} {resp.StatusCode}, retrying");
                }
                else
                {
                    var text = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    if (!text.TrimStart().StartsWith('{'))
                    {
                        progress?.Invoke($"{host}: returned an error page, retrying");
                    }
                    else
                    {
                        // A regional mirror answers in under a second with valid JSON and zero
                        // elements, which looks like success and is not -- hence counting the
                        // elements rather than merely asking whether it parsed.
                        using var probe = JsonDocument.Parse(text);
                        if (!probe.RootElement.TryGetProperty("elements", out var els)
                            || els.GetArrayLength() == 0)
                            progress?.Invoke($"{host}: answered with no data, retrying");
                        else
                            body = text;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                progress?.Invoke($"{host}: {ex.GetType().Name}, retrying");
            }

            if (body.Length == 0 && attempt + 1 < attempts)
                await Task.Delay(TimeSpan.FromSeconds(5 * (attempt + 1)), cancellationToken)
                          .ConfigureAwait(false);
        }

        if (body.Length == 0) return new Result("", 0, 0, 0, sw.Elapsed);
        progress?.Invoke($"{body.Length / 1024} KB in {sw.Elapsed.TotalSeconds:F0}s");
        var converted = Convert(body, name, south, west, north, east);
        return converted with { Elapsed = sw.Elapsed };
    }

    /// <summary>
    /// Turns an Overpass answer into the district form, keeping what the tags say rather than only
    /// the geometry: what each building is for, and whether its roof is explicitly flat or pitched.
    /// </summary>
    public static Result Convert(string overpassJson, string name,
                                 double south, double west, double north, double east)
    {
        ArgumentNullException.ThrowIfNull(overpassJson);

        using var doc = JsonDocument.Parse(overpassJson);
        var buildings = new List<object>();
        var streets = new List<object>();
        var classified = 0;

        if (!doc.RootElement.TryGetProperty("elements", out var elements))
            return new Result("", 0, 0, 0, TimeSpan.Zero);

        foreach (var el in elements.EnumerateArray())
        {
            if (!el.TryGetProperty("geometry", out var geom)) continue;
            if (!el.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object)
                continue;

            string? Tag(string key) =>
                tags.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString() : null;

            var ring = new List<double[]>();
            foreach (var p in geom.EnumerateArray())
                ring.Add([p.GetProperty("lon").GetDouble(), p.GetProperty("lat").GetDouble()]);
            if (ring.Count < 2) continue;

            if (tags.TryGetProperty("building", out _))
            {
                if (ring.Count < 4) continue;                // not a closed footprint
                var height = OsmBuildingTags.HeightOf(Tag, out _);
                var style = OsmBuildingTags.StyleOf(Tag);
                if (style != BuildingStyle.Unknown) classified++;
                var roof = OsmBuildingTags.PitchedRoof(Tag);

                // `s` and `rf` are new; a district baked before them simply has neither, and
                // CityScene treats a missing `s` as Unknown and a missing `rf` as "let the
                // shape rule decide", which is exactly what those files used to get.
                buildings.Add(new
                {
                    h = Math.Round(height, 1),
                    r = ring,
                    s = (int)style,
                    rf = roof is null ? -1 : roof.Value ? 1 : 0,
                });
            }
            else if (tags.TryGetProperty("highway", out var hw)
                     && OsmBuildingTags.IsDrivableHighway(hw.GetString()))
            {
                streets.Add(new { r = ring });
            }
        }

        var payload = new { name, bbox = new[] { south, west, north, east }, buildings, streets };
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = false });
        return new Result(json, buildings.Count, streets.Count, classified, TimeSpan.Zero);
    }

    /// <summary>The district as a stream, ready for <see cref="CityScene.Load(Stream, int, int)"/>.</summary>
    public static Stream ToStream(string json) => new MemoryStream(new UTF8Encoding(false).GetBytes(json));
}
