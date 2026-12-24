using System.Text.Json;
using TileRidge.Scene;

namespace TileRidge.Render;

/// <summary>How the camera's motion along a leg is paced.</summary>
public enum Easing
{
    /// <summary>A constant speed from one end of the leg to the other.</summary>
    Linear,
    /// <summary>Starts from rest and comes to rest.</summary>
    InOut,
    /// <summary>Starts from rest and arrives at full speed.</summary>
    In,
    /// <summary>Starts at full speed and comes to rest.</summary>
    Out,
}

/// <summary>
/// What a tour file asks the camera to do over one of its legs.
///
/// These come from the GeoJSON feature's own <c>properties</c>, which is where a format that was
/// designed for this kind of thing already puts them: a tour is then one file that any other
/// tool can still read as an ordinary set of lines, rather than a line file plus a script.
///
/// Every value is optional, and a leg that gives none of them flies exactly as it did before any
/// of this existed. That is not a courtesy — it is what keeps an ordinary recorded track, which
/// carries whatever properties its recorder felt like writing, from being flown differently
/// because one of those happened to share a name with something here.
/// </summary>
public sealed record LegDirections
{
    public static readonly LegDirections None = new();

    /// <summary>Words to put across the middle of the frame as the leg opens.</summary>
    public string? Title { get; init; }

    /// <summary>How long the title is on screen, fade in and fade out included.</summary>
    public double TitleSeconds { get; init; } = 3.5;

    /// <summary>How big the lettering is, as a multiple of its usual size.</summary>
    public double TitleSize { get; init; } = 1;

    /// <summary>How long this leg lasts. Unset, it shares what is left of --seconds.</summary>
    public double? Seconds { get; init; }

    /// <summary>Camera tilt at the start of the leg, in degrees from straight down.</summary>
    public double? Pitch { get; init; }

    /// <summary>Camera tilt at the end of the leg; the two are eased between.</summary>
    public double? PitchTo { get; init; }

    /// <summary>
    /// How much ground one pixel covers at the start of the leg, in real metres.
    ///
    /// Real metres rather than the Mercator units the camera actually holds. The two differ by
    /// 1/cos(latitude), which is nothing in one city and a factor of two across a world tour:
    /// the same number would frame Quito and Reykjavik at visibly different scales, and a file
    /// written while looking at one of them would be wrong for the other.
    /// </summary>
    public double? MetresPerPixel { get; init; }

    /// <summary>The same at the end of the leg; the two are eased between.</summary>
    public double? MetresPerPixelTo { get; init; }

    /// <summary>Degrees a second added to the heading, counted from this leg's own start.</summary>
    public double Spin { get; init; }

    /// <summary>A fixed heading for the leg, instead of the direction the line runs in.</summary>
    public double? Bearing { get; init; }

    /// <summary>How the camera is paced from one end of the leg to the other.</summary>
    public Easing Ease { get; init; } = Easing.Linear;

    /// <summary>Which basemap to draw this leg on, instead of the one the command line chose.</summary>
    public string? Basemap { get; init; }

    /// <summary>
    /// Whether the streamed buildings are drawn over this leg.
    ///
    /// Off is the useful one. OpenStreetMap maps some monuments as buildings, so a leg that
    /// wants to show the thing itself — a model of it, or the photography — has to stop the
    /// extruded footprint standing in the same place.
    /// </summary>
    public bool? Buildings { get; init; }

    /// <summary>
    /// What falls over this leg: none, rain or snow, instead of what the command line chose.
    ///
    /// Per leg because a flight crosses weather: snow belongs over the alpine and not in the
    /// valley eight hundred metres below it.
    /// </summary>
    public string? Weather { get; init; }

    /// <summary>How hard it comes down over this leg, 0 to 1.</summary>
    public double? WeatherIntensity { get; init; }

    /// <summary>True when the file asked for nothing at all, so the leg flies as it always did.</summary>
    public bool IsEmpty =>
        Title is null && Seconds is null && Ease == Easing.Linear
        && Basemap is null && Buildings is null
        && Weather is null && WeatherIntensity is null && !AimsTheCamera;

    /// <summary>
    /// True when the file says where the camera should point or how far above the ground it
    /// should be — which is what makes a Point worth holding over.
    ///
    /// A title is not enough, and neither is a length. Pins drawn in a map editor routinely
    /// carry a <c>title</c>, and a file of twenty labelled pins beside one line would otherwise
    /// turn into a twenty-one leg tour in which twenty of the legs stare due north from
    /// wherever the command line last left the camera.
    /// </summary>
    public bool AimsTheCamera =>
        Pitch is not null || PitchTo is not null || MetresPerPixel is not null
        || MetresPerPixelTo is not null || Spin != 0 || Bearing is not null;

    public static LegDirections From(MapShape shape) => From(shape.Properties);

    public static LegDirections From(IReadOnlyDictionary<string, object?>? properties)
    {
        if (properties is null || properties.Count == 0) return None;

        // Keys are matched with the punctuation and the case taken out, so title-seconds,
        // titleSeconds and Title_Seconds are one key, and an American spelling of metre works.
        // A tour file is written by hand, and a silently ignored key looks exactly like a
        // feature that does not work.
        var wanted = new Dictionary<string, object?>();
        foreach (var kv in properties) wanted[Normalise(kv.Key)] = kv.Value;

        var titleSeconds = Number(wanted, "titleseconds");
        var titleSize = Number(wanted, "titlesize");
        return new LegDirections
        {
            Title = Text(wanted, "title"),
            TitleSeconds = titleSeconds is > 0 ? titleSeconds.Value : 3.5,
            // Clamped rather than refused: a title four times its usual size is already wider
            // than the frame, and there is nothing useful on the other side of that.
            TitleSize = titleSize is null ? 1 : Math.Clamp(titleSize.Value, 0.25, 4),
            Seconds = Positive(wanted, "seconds"),
            Pitch = Number(wanted, "pitch"),
            PitchTo = Number(wanted, "pitchto"),
            MetresPerPixel = Positive(wanted, "metresperpixel"),
            MetresPerPixelTo = Positive(wanted, "metresperpixelto"),
            Spin = Number(wanted, "spin") ?? 0,
            Bearing = Number(wanted, "bearing"),
            Ease = EaseOf(Text(wanted, "ease")),
            Basemap = Text(wanted, "basemap"),
            Buildings = Flag(wanted, "buildings"),
            Weather = Text(wanted, "weather")?.ToLowerInvariant(),
            WeatherIntensity = Number(wanted, "weatherIntensity"),
        };
    }

    private static string Normalise(string key)
    {
        var cleaned = new string(key.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return cleaned.Replace("meters", "metres");
    }

    private static Easing EaseOf(string? name) => name?.ToLowerInvariant().Replace("-", "") switch
    {
        null or "" or "linear" or "none" => Easing.Linear,
        "inout" or "both" or "smooth" => Easing.InOut,
        "in" => Easing.In,
        "out" => Easing.Out,
        _ => throw new ArgumentException(
            $"ease: '{name}' is not one of linear, in, out, in-out"),
    };

    private static bool? Flag(Dictionary<string, object?> p, string key)
    {
        if (!p.TryGetValue(key, out var raw) || raw is null) return null;
        return raw switch
        {
            bool b => b,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            JsonElement { ValueKind: JsonValueKind.String } e => Parse(e.GetString(), key),
            string s => Parse(s, key),
            _ => null,
        };

        static bool? Parse(string? text, string key) => text?.Trim().ToLowerInvariant() switch
        {
            null or "" => null,
            "true" or "yes" or "on" => true,
            "false" or "no" or "off" => false,
            _ => throw new ArgumentException($"{key}: expected true or false, not '{text}'"),
        };
    }

    private static string? Text(Dictionary<string, object?> p, string key)
    {
        if (!p.TryGetValue(key, out var raw) || raw is null) return null;
        if (raw is string s) return string.IsNullOrWhiteSpace(s) ? null : s;
        if (raw is JsonElement { ValueKind: JsonValueKind.String } e)
        {
            var text = e.GetString();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        return null;
    }

    private static double? Positive(Dictionary<string, object?> p, string key)
    {
        var value = Number(p, key);
        if (value is null) return null;
        if (value <= 0) throw new ArgumentException($"{key}: must be more than zero, not {value}");
        return value;
    }

    private static double? Number(Dictionary<string, object?> p, string key)
    {
        if (!p.TryGetValue(key, out var raw) || raw is null) return null;
        var value = raw switch
        {
            double d => d,
            float f => f,
            int i => i,
            long l => l,
            // Everything loaded from a file arrives as a JsonElement boxed into an object, so
            // this is the case that actually runs; the rest are for a tour built in code.
            JsonElement { ValueKind: JsonValueKind.Number } e => e.GetDouble(),
            JsonElement { ValueKind: JsonValueKind.String } e when double.TryParse(
                e.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
            string s when double.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => (double?)null,
        };
        if (value is null) return null;
        if (double.IsNaN(value.Value) || double.IsInfinity(value.Value))
            throw new ArgumentException($"{key}: not a usable number");
        return value;
    }

    /// <summary>Where along a leg the camera is, a fraction of the way through its time.</summary>
    public double Pace(double u)
    {
        u = Math.Clamp(u, 0, 1);
        return Ease switch
        {
            Easing.InOut => u * u * (3 - 2 * u),
            Easing.In => u * u,
            Easing.Out => u * (2 - u),
            _ => u,
        };
    }
}
