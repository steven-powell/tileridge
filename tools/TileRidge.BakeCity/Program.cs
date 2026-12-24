using System.Globalization;
using System.Text;
using TileRidge.Scene;

// Bakes one district of OpenStreetMap buildings and streets into a compact file the samples ship.
//
// Overpass takes the better part of a minute for even a few blocks, so this is a build-time tool.
// The samples can now fetch a district for the view they are on, through the same code: see
// OverpassCity, which holds the query and the conversion so the two cannot drift.
//
//   dotnet run --project tools/TileRidge.BakeCity -- <name> <south> <west> <north> <east> <out.json>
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

Console.WriteLine($"Querying Overpass for {name}... (this takes around a minute)");
using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
http.DefaultRequestHeaders.UserAgent.ParseAdd("TileRidge-BakeCity/0.1 (+https://github.com/steven-powell/tileridge)");

// No clamp here. The build-time tool is allowed to ask for whatever box it is given; it is the
// samples, asking on a keypress, that hold themselves to a district.
var result = await OverpassCity.FetchAsync(http, name, south, west, north, east,
                                          progress: line => Console.WriteLine($"  {line}"));

if (result.Json.Length == 0)
{
    Console.Error.WriteLine("Overpass would not answer; try again later.");
    return 1;
}

Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
// No byte-order mark: it is JSON, and a BOM trips up ordinary parsers.
await File.WriteAllTextAsync(outPath, result.Json, new UTF8Encoding(false));

Console.WriteLine($"  {result.Buildings} buildings ({result.Classified} identified by their own tags), "
                  + $"{result.Streets} streets");
Console.WriteLine($"  wrote {new FileInfo(outPath).Length / 1024} KB to {outPath}");
return 0;
