using System.Globalization;
using System.Text;
using System.Text.Json;

// Bakes one district of OpenStreetMap buildings and streets into a compact file the samples ship.
//
// Overpass takes the better part of a minute for even a few blocks, so this is a build-time tool:
// nothing calls it at run time. Re-run it with a different bounding box to add another district.
//
//   dotnet run --project tools/MapGl.BakeCity -- <name> <south> <west> <north> <east> <outputPath>
//
// Data is OpenStreetMap, under the Open Database Licence.

if (args.Length < 6)
{
    Console.Error.WriteLine("usage: <name> <south> <west> <north> <east> <out.json>");
    return 1;
}

var name = args[0];
var (south, west, north, east) = (D(args[1]), D(args[2]), D(args[3]), D(args[4]));
var outPath = args[5];
static double D(string s) => double.Parse(s, CultureInfo.InvariantCulture);

var query = $"[out:json][timeout:90];(way[building]({south},{west},{north},{east});" +
            $"way[highway]({south},{west},{north},{east}););out geom;";

Console.WriteLine($"Querying Overpass for {name}... (this takes around a minute)");
using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
http.DefaultRequestHeaders.UserAgent.ParseAdd("MapGl-BakeCity/0.1");
// Overpass is a shared free service: it is often slow and sometimes simply refuses. Retry a
// few times with a growing wait rather than failing the build on a transient 502.
var sw = System.Diagnostics.Stopwatch.StartNew();
string json = "";
// Only the main instance carries the whole planet. The regional mirrors answer in under a
// second with valid JSON and zero elements, which looks like success and is not — hence the
// element count check below rather than merely "did it parse".
string[] endpoints = ["https://overpass-api.de/api/interpreter"];
for (int attempt = 0; attempt < 6 && json.Length == 0; attempt++)
{
    var endpoint = endpoints[attempt % endpoints.Length];
    try
    {
        var resp = await http.GetAsync(endpoint + "?data=" + Uri.EscapeDataString(query));
        if (!resp.IsSuccessStatusCode)
        {
            Console.WriteLine($"  {endpoint.Split('/')[2]}: {(int)resp.StatusCode} {resp.StatusCode}, retrying");
            await Task.Delay(TimeSpan.FromSeconds(5 * (attempt + 1)));
            continue;
        }
        var body = await resp.Content.ReadAsStringAsync();
        if (!body.TrimStart().StartsWith("{"))
        {
            Console.WriteLine($"  {endpoint.Split('/')[2]}: returned an error page, retrying");
            await Task.Delay(TimeSpan.FromSeconds(5 * (attempt + 1)));
            continue;
        }
        using (var probe = JsonDocument.Parse(body))
        {
            if (!probe.RootElement.TryGetProperty("elements", out var els) || els.GetArrayLength() == 0)
            {
                Console.WriteLine($"  {endpoint.Split('/')[2]}: answered with no data, retrying");
                await Task.Delay(TimeSpan.FromSeconds(5 * (attempt + 1)));
                continue;
            }
        }
        json = body;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  {endpoint.Split('/')[2]}: {ex.GetType().Name}, retrying");
        await Task.Delay(TimeSpan.FromSeconds(5 * (attempt + 1)));
    }
}
if (json.Length == 0) { Console.Error.WriteLine("Overpass would not answer; try again later."); return 1; }
Console.WriteLine($"  {json.Length / 1024} KB in {sw.Elapsed.TotalSeconds:F0}s");

using var doc = JsonDocument.Parse(json);
var buildings = new List<object>();
var streets = new List<object>();
int noHeight = 0;

foreach (var el in doc.RootElement.GetProperty("elements").EnumerateArray())
{
    if (!el.TryGetProperty("geometry", out var geom)) continue;
    var tags = el.TryGetProperty("tags", out var t) ? t : default;

    var ring = new List<double[]>();
    foreach (var p in geom.EnumerateArray())
        ring.Add([p.GetProperty("lon").GetDouble(), p.GetProperty("lat").GetDouble()]);
    if (ring.Count < 2) continue;

    if (tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty("building", out _))
    {
        if (ring.Count < 4) continue;                       // not a closed footprint
        var height = HeightOf(tags, out var explicitHeight);
        if (!explicitHeight) noHeight++;
        buildings.Add(new { h = Math.Round(height, 1), r = ring });
    }
    else if (tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty("highway", out var hw))
    {
        var kind = hw.GetString() ?? "";
        // Only ways a car would use, so the traffic does not drive down footpaths.
        if (kind is "footway" or "path" or "steps" or "cycleway" or "pedestrian" or "service"
                 or "track" or "corridor" or "platform") continue;
        streets.Add(new { r = ring });
    }
}

// Height in metres: an explicit tag wins, then storeys, then a modest default.
static double HeightOf(JsonElement tags, out bool wasExplicit)
{
    wasExplicit = true;
    if (tags.TryGetProperty("height", out var h) && TryMetres(h.GetString(), out var m)) return m;
    if (tags.TryGetProperty("building:levels", out var l)
        && double.TryParse(l.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var levels))
        return Math.Max(2.5, levels * 3.2);                 // a storey is about 3.2 m
    wasExplicit = false;
    return 8.0;                                             // two or three storeys
}

// Tags carry things like "12", "12 m", "12.5m", and occasionally feet.
static bool TryMetres(string? raw, out double metres)
{
    metres = 0;
    if (string.IsNullOrWhiteSpace(raw)) return false;
    var s = raw.Trim().ToLowerInvariant();
    var feet = s.EndsWith("'") || s.EndsWith("ft");
    var digits = new string(s.TakeWhile(c => char.IsDigit(c) || c == '.').ToArray());
    if (!double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out metres)) return false;
    if (feet) metres *= 0.3048;
    return metres is > 0 and < 1000;
}

var payload = new { name, bbox = new[] { south, west, north, east }, buildings, streets };
var opts = new JsonSerializerOptions { WriteIndented = false };
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
// No byte-order mark: it is JSON, and a BOM trips up ordinary parsers.
await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(payload, opts), new UTF8Encoding(false));

Console.WriteLine($"  {buildings.Count} buildings ({noHeight} needed a default height), {streets.Count} streets");
Console.WriteLine($"  wrote {new FileInfo(outPath).Length / 1024} KB to {outPath}");
return 0;
