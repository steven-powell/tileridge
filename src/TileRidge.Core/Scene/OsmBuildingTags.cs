using System.Globalization;

namespace TileRidge.Scene;

/// <summary>
/// Reads OpenStreetMap tags into the things this renderer draws from.
///
/// Worth having because the streamed vector tiles carry no building type at all -- only a height,
/// a min-height, a colour and a hide flag -- so <see cref="BuildingStyle"/> there is inferred from
/// what stands on the footprint and what land it sits on. That works well in a suburb and poorly
/// in a dense centre, where most footprints have no tenant polygon over them. OpenStreetMap's own
/// `building` tag says outright what the building is, for every footprint that carries one, which
/// is why fetching it is worth a slow query.
/// </summary>
public static class OsmBuildingTags
{
    /// <summary>
    /// What a building is, from its tags. <see cref="BuildingStyle.Unknown"/> when nothing says.
    /// </summary>
    /// <param name="tag">A function from tag key to value, or null when the key is absent.</param>
    public static BuildingStyle StyleOf(Func<string, string?> tag)
    {
        ArgumentNullException.ThrowIfNull(tag);

        // `building` first: it is the tag that is actually about the building, and the rest are
        // about whatever occupies it.
        var style = FromBuilding(tag("building"));
        if (style != BuildingStyle.Unknown) return style;

        // A tenant on the footprint. `shop` and `office` are the two that are unambiguous even
        // without reading their value.
        if (!string.IsNullOrEmpty(tag("shop"))) return BuildingStyle.Retail;
        if (!string.IsNullOrEmpty(tag("office"))) return BuildingStyle.Commercial;

        var tourism = tag("tourism");
        if (tourism is "hotel" or "motel" or "hostel" or "guest_house") return BuildingStyle.Retail;
        if (!string.IsNullOrEmpty(tourism)) return BuildingStyle.Civic;

        var amenity = tag("amenity");
        if (amenity is not null && amenity.Length > 0)
        {
            if (amenity is "restaurant" or "cafe" or "bar" or "pub" or "fast_food" or "bank"
                        or "pharmacy" or "fuel" or "marketplace" or "cinema" or "nightclub")
                return BuildingStyle.Retail;
            // Everything else with an amenity -- school, hospital, place of worship, library,
            // town hall -- is somewhere the public goes.
            return BuildingStyle.Civic;
        }

        if (!string.IsNullOrEmpty(tag("industrial")) || !string.IsNullOrEmpty(tag("craft")))
            return BuildingStyle.Industrial;
        if (!string.IsNullOrEmpty(tag("healthcare")) || !string.IsNullOrEmpty(tag("leisure")))
            return BuildingStyle.Civic;

        return BuildingStyle.Unknown;
    }

    private static BuildingStyle FromBuilding(string? value) => value switch
    {
        // `yes` is the commonest value of all and says nothing beyond "this is a building".
        null or "" or "yes" or "roof" or "construction" => BuildingStyle.Unknown,

        "house" or "detached" or "semidetached_house" or "terrace" or "bungalow" or "residential"
            or "apartments" or "dormitory" or "static_caravan" or "houseboat" or "cabin"
            or "farm" or "allotment_house" => BuildingStyle.Residential,

        "commercial" or "office" or "kiosk" => BuildingStyle.Commercial,

        "retail" or "supermarket" or "shop" or "hotel" or "mall" => BuildingStyle.Retail,

        "industrial" or "warehouse" or "factory" or "manufacture" or "hangar" or "silo"
            or "storage_tank" or "digester" or "slurry_tank" or "works" => BuildingStyle.Industrial,

        "school" or "university" or "college" or "kindergarten" or "hospital" or "clinic"
            or "church" or "cathedral" or "chapel" or "mosque" or "synagogue" or "temple"
            or "shrine" or "religious" or "monastery" or "civic" or "government" or "public"
            or "train_station" or "transportation" or "fire_station" or "museum" or "library"
            or "sports_hall" or "stadium" or "grandstand" or "toilets" => BuildingStyle.Civic,

        // Farm outbuildings, garages, sheds and the like: a real answer, but not one of these
        // six, so it keeps the colour the renderer has always used.
        _ => BuildingStyle.Unknown,
    };

    /// <summary>
    /// What the tags say about the roof: true for a pitched one, false for a flat one, null when
    /// nothing says and the shape rule should decide.
    ///
    /// Only a yes or no, not a shape. The renderer builds one kind of pitched roof, so a tag
    /// saying gabled, hipped or pyramidal all mean the same thing here -- but knowing that a
    /// warehouse is explicitly flat, or that a large hall is explicitly gabled, is worth having
    /// either way, because the shape rule can only guess from size.
    /// </summary>
    public static bool? PitchedRoof(Func<string, string?> tag)
    {
        ArgumentNullException.ThrowIfNull(tag);
        return tag("roof:shape") switch
        {
            "flat" => false,
            "gabled" or "hipped" or "pyramidal" or "half-hipped" or "gambrel" or "mansard"
                or "saltbox" or "round" or "dome" or "onion" or "cone" or "pitched" => true,
            _ => null,
        };
    }

    /// <summary>
    /// Height in metres: an explicit tag wins, then storeys, then <paramref name="fallback"/>.
    /// </summary>
    public static double HeightOf(Func<string, string?> tag, out bool wasExplicit, double fallback = 8.0)
    {
        ArgumentNullException.ThrowIfNull(tag);
        wasExplicit = true;
        if (TryMetres(tag("height"), out var m)) return m;
        if (double.TryParse(tag("building:levels"), NumberStyles.Float, CultureInfo.InvariantCulture,
                            out var levels) && levels > 0)
            return Math.Max(2.5, levels * 3.2);             // a storey is about 3.2 m
        wasExplicit = false;
        return fallback;
    }

    /// <summary>
    /// Metres out of a tag value. Tags carry "12", "12 m", "12.5m" and occasionally feet.
    /// </summary>
    public static bool TryMetres(string? raw, out double metres)
    {
        metres = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim().ToLowerInvariant();
        var feet = s.EndsWith('\'') || s.EndsWith("ft", StringComparison.Ordinal);
        var digits = new string(s.TakeWhile(c => char.IsDigit(c) || c == '.').ToArray());
        if (!double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out metres)) return false;
        if (feet) metres *= 0.3048;
        return metres is > 0 and < 1000;
    }

    /// <summary>Ways a car would not use, so traffic does not drive down a footpath.</summary>
    public static bool IsDrivableHighway(string? value) =>
        !string.IsNullOrEmpty(value)
        && value is not ("footway" or "path" or "steps" or "cycleway" or "pedestrian" or "service"
                      or "track" or "corridor" or "platform" or "bridleway" or "construction"
                      or "proposed" or "raceway" or "elevator");
}
