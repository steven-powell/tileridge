using System.Text.Json;
using BruTile;
using BruTile.Predefined;
using BruTile.Web;

namespace TileRidge.Tiles;

/// <summary>
/// Where 3D building footprints come from.
///
/// Both sources here were measured rather than recalled, at Manhattan, Toronto and Amsterdam:
/// keyless, <c>Access-Control-Allow-Origin: *</c> so the browser build needs no proxy, a Web
/// Mercator quadtree so the existing loader and disk cache apply unchanged, and a height on
/// essentially every footprint.
/// </summary>
public static class BuildingSources
{
    public const string DefaultUserAgent = "TileRidge/0.1 (+https://github.com/steven-powell/tileridge)";

    /// <summary>
    /// Attribution for OpenFreeMap. Required: the data is OpenStreetMap's under ODbL.
    /// </summary>
    public const string OpenFreeMapAttribution =
        "Buildings © OpenStreetMap contributors, OpenMapTiles, OpenFreeMap";

    /// <summary>The TileJSON document that names the current tile URL.</summary>
    public const string OpenFreeMapTileJson = "https://tiles.openfreemap.org/planet";

    /// <summary>
    /// OpenFreeMap's planet tiles, in the OpenMapTiles schema.
    ///
    /// The URL has to be resolved at runtime and cannot be written down: it carries the stamp of
    /// the planet build it came from, as in <c>/planet/20261214_190122_pt/{z}/{x}/{y}.pbf</c>, and
    /// that changes when they republish. The unstamped path answers HTTP 200 with an empty body,
    /// which is the worst kind of wrong answer — it looks like a tile with no buildings in it, so
    /// a hardcoded URL would show an empty world rather than an error. Resolving the stamp means
    /// a failure happens once, here, where it can be reported.
    ///
    /// Measured: about 0.13 s per tile and 0.6 MB over a city, heights on 100% of footprints.
    /// </summary>
    public static async Task<ITileByteSource?> OpenFreeMapAsync(
        string userAgent = DefaultUserAgent,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        var template = await ResolveTileUrlAsync(OpenFreeMapTileJson, userAgent, httpClient, cancellationToken)
            .ConfigureAwait(false);
        if (template is null) return null;

        // Level 14 is as deep as the source publishes; the renderer overzooms past it.
        var schema = new GlobalSphericalMercator("pbf", YAxis.OSM, 0, 14, "OpenFreeMap");
        var source = new HttpTileSource(schema, template, name: "OpenFreeMap buildings");
        return new BruTileByteSource(source, httpClient, userAgent);
    }

    /// <summary>
    /// Reads a TileJSON document and returns its tile URL template, or null if it cannot be had.
    ///
    /// Deliberately returns null rather than throwing: a building layer that cannot start is a
    /// missing feature, not a broken map, and the caller decides how loudly to say so.
    /// </summary>
    public static async Task<string?> ResolveTileUrlAsync(
        string tileJsonUrl,
        string userAgent = DefaultUserAgent,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        var http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var ownsHttp = httpClient is null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, tileJsonUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json)) return null;

            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("tiles", out var tiles)) return null;
            if (tiles.ValueKind != JsonValueKind.Array || tiles.GetArrayLength() == 0) return null;

            var template = tiles[0].GetString();
            if (string.IsNullOrWhiteSpace(template)) return null;

            // BruTile wants {z}/{x}/{y}; TileJSON uses the same spelling, so this is a sanity
            // check rather than a rewrite. A template missing them would silently fetch one tile
            // over and over.
            if (!template.Contains("{z}") || !template.Contains("{x}") || !template.Contains("{y}"))
                return null;

            return template;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
        finally
        {
            if (ownsHttp) http.Dispose();
        }
    }
}
