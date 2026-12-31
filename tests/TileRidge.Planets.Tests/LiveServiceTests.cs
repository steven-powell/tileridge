using BruTile;
using TileRidge.Tiles;
using Xunit;

namespace TileRidge.Planets.Tests;

/// <summary>
/// That the catalogue still matches what NASA actually publishes.
///
/// <para>Skipped by default, because it needs the network and a run of it takes a minute. Run it
/// deliberately after editing <see cref="PlanetaryBodies"/>, or when a layer starts drawing black:</para>
///
/// <code>dotnet test tests/TileRidge.Planets.Tests --filter "FullyQualifiedName~LiveServiceTests"</code>
///
/// <para>It exists because all three things a layer carries fail <i>quietly</i>. A wrong layer
/// name or image format is a 404, which the tile loader records as permanently absent - the map
/// simply has a hole in it. And a maximum level deeper than the service published is worse than
/// either: Trek answers a request outside a layer's grid with <b>200 and a blank tile</b>, so the
/// ground goes black with nothing anywhere reporting an error. Hence the spread test below: a
/// real mosaic has range in it, and Trek's filler does not.</para>
/// </summary>
public class LiveServiceTests
{
    private const string Why = "needs the network; run deliberately after changing the catalogue";

    [Fact(Skip = Why)]
    public async Task EveryPublishedLayerServesARealTileAtBothEndsOfItsRange()
    {
        var problems = new List<string>();

        foreach (var body in PlanetaryBodies.All)
        foreach (var layer in body.Layers)
        {
            using var source = new TrekTileSource(body.TrekName, layer.Layer, layer.Extension, layer.MaxLevel);
            foreach (var z in new[] { 0, layer.MaxLevel })
            {
                var across = 2 << z;
                var down = 1 << z;
                var info = new TileInfo { Index = new TileIndex(across / 2, Math.Max(0, down / 2 - 1), z) };
                var what = $"{body.Name}/{layer.Layer} at level {z}";
                try
                {
                    var bytes = await source.GetTileAsync(info, CancellationToken.None);
                    if (bytes is null or { Length: 0 }) { problems.Add($"{what}: nothing came back"); continue; }

                    var (pixels, w, h) = ImageTileDecoder.DecodeToRgba(bytes);
                    if (pixels is null) { problems.Add($"{what}: {bytes.Length} bytes that are not an image - wrong extension?"); continue; }
                    if (w != 256 || h != 256) { problems.Add($"{what}: {w}x{h}, not 256 square"); continue; }

                    int min = 255, max = 0;
                    for (var i = 0; i < pixels.Length; i += 4)
                    {
                        if (pixels[i] < min) min = pixels[i];
                        if (pixels[i] > max) max = pixels[i];
                    }
                    if (max - min < 6) problems.Add($"{what}: flat tile (spread {max - min}) - the level is past what is published");
                }
                catch (Exception e)
                {
                    problems.Add($"{what}: {e.GetType().Name} {e.Message}");
                }
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }
}
