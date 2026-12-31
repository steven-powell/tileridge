using System.Globalization;
using System.Reflection;

namespace TileRidge.Planets;

/// <summary>A named feature on a body, as the IAU has it.</summary>
/// <param name="Name">The approved name.</param>
/// <param name="Longitude">East-positive, -180 to 180. The gazetteer's own 0..360 is converted when the table is built.</param>
/// <param name="Latitude">Planetocentric, -90 to 90.</param>
/// <param name="DiameterKm">How wide the feature is. What decides whether it is worth a label at this zoom.</param>
/// <param name="Code">The gazetteer's two-letter feature-type code: MO a mons, ME a mare, AA a crater, and so on.</param>
/// <param name="Kind">The feature type in words - Mons, Mare, Vallis, Crater.</param>
public readonly record struct PlanetaryFeature(
    string Name,
    double Longitude,
    double Latitude,
    double DiameterKm,
    string Code,
    string Kind)
{
    /// <summary>
    /// Roughly how wide this feature is on screen, in pixels, at a given ground resolution - the
    /// one number that decides whether a label belongs on the frame.
    /// </summary>
    public double PixelsAcross(double groundMetresPerPixel)
        => groundMetresPerPixel <= 0 ? 0 : DiameterKm * 1000.0 / groundMetresPerPixel;
}

/// <summary>
/// The named features of each body, from the IAU Gazetteer of Planetary Nomenclature.
///
/// <para>Embedded rather than fetched. The gazetteer has no feed worth having - its own CSV
/// request answers with twenty-four megabytes of HTML - and a planetarium should not need a
/// network to put a name on a crater. The tables are built by
/// <c>tools/scripts/fetch-planet-names.py</c> from the USGS shapefiles and are about a hundred
/// kilobytes for every body together.</para>
///
/// <para>Four hundred features a body at most, largest first. Mars alone has over two thousand
/// named craters, and a label is for recognising a place rather than for cataloguing one.</para>
/// </summary>
public static class PlanetaryNames
{
    private static readonly Dictionary<string, IReadOnlyList<PlanetaryFeature>> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    /// <summary>Who to credit. Public domain, and credited anyway.</summary>
    public const string Attribution = "Feature names: IAU Gazetteer of Planetary Nomenclature (USGS Astrogeology)";

    /// <summary>
    /// The named features of a body, largest first. Empty for a body with no table rather than
    /// null, so a caller never has to ask whether names exist.
    /// </summary>
    public static IReadOnlyList<PlanetaryFeature> For(PlanetaryBody body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return For(body.Name);
    }

    /// <summary>The named features of a body by name, largest first.</summary>
    public static IReadOnlyList<PlanetaryFeature> For(string bodyName)
    {
        ArgumentNullException.ThrowIfNull(bodyName);
        lock (Gate)
        {
            if (Cache.TryGetValue(bodyName, out var hit)) return hit;
            var loaded = Load(bodyName);
            Cache[bodyName] = loaded;
            return loaded;
        }
    }

    /// <summary>
    /// The features worth labelling in a view: big enough on screen to be worth naming, small
    /// enough that the name is about a place rather than about the whole planet, and no more
    /// than <paramref name="limit"/> of them.
    /// </summary>
    /// <param name="body">Which world.</param>
    /// <param name="groundMetresPerPixel">The view's scale, from <c>Camera.GroundResolution</c>.</param>
    /// <param name="limit">
    /// The most to return, or 0 for all of them. <b>Leave this at 0 when the caller is going to
    /// decide which are on screen.</b> Capping here takes the largest in the band across the
    /// whole body, and on a close view every one of those is somewhere else - which read as
    /// "there are no names at this zoom" when the table was full of them.
    /// </param>
    public static IEnumerable<PlanetaryFeature> Worth(
        PlanetaryBody body, double groundMetresPerPixel, int limit = 0)
    {
        // Under about forty pixels a name is longer than the thing it names. Over about half the
        // frame the feature is what you are looking at, and labelling it says nothing - which is
        // why a whole-planet view shows the great basins and a close one shows the craters in
        // them, from one table and one rule.
        const double smallest = 40.0;
        const double largest = 1400.0;
        return For(body)
            .Where(f =>
            {
                var across = f.PixelsAcross(groundMetresPerPixel);
                return across >= smallest && across <= largest;
            })
            .Take(limit > 0 ? limit : int.MaxValue);
    }

    private static IReadOnlyList<PlanetaryFeature> Load(string bodyName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resource = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith($".{bodyName}.csv", StringComparison.OrdinalIgnoreCase));
        if (resource is null) return [];

        using var stream = assembly.GetManifestResourceStream(resource);
        if (stream is null) return [];
        using var reader = new StreamReader(stream);

        var features = new List<PlanetaryFeature>();
        _ = reader.ReadLine();                            // the header
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            var parts = Split(line);
            if (parts.Length < 6) continue;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)) continue;
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)) continue;
            _ = double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var diameter);
            features.Add(new PlanetaryFeature(parts[0], lon, lat, diameter, parts[4], parts[5]));
        }
        return features;
    }

    /// <summary>
    /// Splits a line of the table. Quoted fields are handled because a handful of approved names
    /// carry a comma - and a name that silently loses half of itself is worse than a parse error.
    /// </summary>
    private static string[] Split(string line)
    {
        var fields = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c != '"') { current.Append(c); continue; }
                if (i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; continue; }
                quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { fields.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        fields.Add(current.ToString());
        return [.. fields];
    }
}
