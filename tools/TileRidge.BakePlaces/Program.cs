using System.Globalization;
using System.IO.Compression;
using System.Text;
using TileRidge.Places;

// Turns the GeoNames "cities15000" dump into the compact file the samples search.
//
// Build-time only: nothing in the library or the samples calls this, and the baked file is what
// ships. Run it again to refresh the data.
//
//   dotnet run --project tools/TileRidge.BakePlaces -- samples/Shared/places/places.bin.gz
//
// GeoNames is CC BY 4.0, so anything shipping this file has to credit it. The attribution line
// is written into the file itself rather than left to whoever remembers.

const string Url = "https://download.geonames.org/export/dump/cities15000.zip";
const string Ua = "TileRidge/0.1 (+https://github.com/steven-powell/tileridge)";

var outPath = args.Length > 0 ? args[0] : "places.bin.gz";
var source = args.Length > 1 ? args[1] : null;    // an already-downloaded zip or txt

byte[] text;
if (source is null)
{
    Console.WriteLine($"fetching {Url}");
    using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd(Ua);
    var zip = await http.GetByteArrayAsync(Url);
    Console.WriteLine($"  {zip.Length:N0} bytes");
    text = Unzip(zip);
}
else
{
    var bytes = File.ReadAllBytes(source);
    text = source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? Unzip(bytes) : bytes;
}

static byte[] Unzip(byte[] zip)
{
    using var archive = new ZipArchive(new MemoryStream(zip));
    var entry = archive.Entries.First(e => e.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
    using var s = entry.Open();
    using var ms = new MemoryStream();
    s.CopyTo(ms);
    return ms.ToArray();
}

var places = new List<Place>();
var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

foreach (var line in Encoding.UTF8.GetString(text).Split('\n'))
{
    if (line.Length == 0) continue;
    var f = line.Split('\t');
    // 1 name, 2 ascii name, 4 latitude, 5 longitude, 8 country code, 14 population
    if (f.Length < 15) continue;
    if (!double.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)) continue;
    if (!double.TryParse(f[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)) continue;
    long.TryParse(f[14], out var population);

    var name = string.IsNullOrWhiteSpace(f[1]) ? f[2] : f[1];
    var ascii = string.IsNullOrWhiteSpace(f[2]) ? name : f[2];
    var country = f[8].Trim();
    if (name.Length == 0) continue;

    // One entry per name and country: GeoNames carries several administrative records for the
    // same town, and a drop-down with four identical rows in it helps nobody.
    if (!seen.Add($"{ascii}|{country}|{Math.Round(lat, 1)}|{Math.Round(lon, 1)}")) continue;
    places.Add(new Place(name, ascii, country, lat, lon, population));
}

// Biggest first, so a prefix search can stop as soon as it has enough and the answers are the
// ones a person most likely meant. "Paris" is the French one before it is the Texan one.
places.Sort((a, b) => b.Population.CompareTo(a.Population));

Console.WriteLine($"{places.Count:N0} places");
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
using (var file = File.Create(outPath))
using (var gz = new GZipStream(file, CompressionLevel.SmallestSize))
    PlaceIndex.Write(gz, places, PlaceIndex.GeoNamesAttribution);

Console.WriteLine($"wrote {outPath}: {new FileInfo(outPath).Length:N0} bytes");

// Read it back and prove it says what went in, rather than trusting the writer.
using (var check = File.OpenRead(outPath))
{
    var index = PlaceIndex.Load(check);
    Console.WriteLine($"read back {index.Count:N0} places; credit: {index.Attribution}");
    foreach (var q in new[] { "paris", "whitehor", "tokyo", "são paulo" })
    {
        var hits = index.Search(q, 3);
        Console.WriteLine($"  \"{q}\" -> " + string.Join("; ",
            hits.Select(h => $"{h.Name}, {h.Country} ({h.Latitude:F2},{h.Longitude:F2}) pop {h.Population:N0}")));
    }
}
