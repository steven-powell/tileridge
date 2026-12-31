namespace TileRidge.Data;

/// <summary>
/// Turns a number into a colour: the legend of a data field, as code.
///
/// <para>A ramp is a list of stops, each a value and the colour that value should read as, and
/// anything between two stops is mixed between them. Alpha is part of a stop rather than a
/// separate opacity, because the interesting fields fade out at one end: clear sky is not white
/// at nought per cent cloud, it is nothing at all, and a radar field with no rain in it must let
/// the map through rather than paint it blue.</para>
///
/// <para>Stops are sorted on construction, so they can be written in whatever order reads best.</para>
/// </summary>
public sealed class ColourRamp
{
    private readonly (double Value, float R, float G, float B, float A)[] _stops;

    public ColourRamp(params (double Value, float R, float G, float B, float A)[] stops)
    {
        if (stops is null || stops.Length == 0) throw new ArgumentException("a ramp needs at least one stop", nameof(stops));
        _stops = stops.OrderBy(s => s.Value).ToArray();
    }

    /// <summary>The colour this value reads as, straight (not premultiplied), each part 0..1.</summary>
    public (float R, float G, float B, float A) At(double value)
    {
        if (double.IsNaN(value)) return (0, 0, 0, 0);
        if (value <= _stops[0].Value) return (_stops[0].R, _stops[0].G, _stops[0].B, _stops[0].A);
        var last = _stops[^1];
        if (value >= last.Value) return (last.R, last.G, last.B, last.A);

        for (var i = 1; i < _stops.Length; i++)
        {
            var b = _stops[i];
            if (value > b.Value) continue;
            var a = _stops[i - 1];
            var span = b.Value - a.Value;
            var t = (float)(span <= 0 ? 0 : (value - a.Value) / span);
            return (a.R + (b.R - a.R) * t,
                    a.G + (b.G - a.G) * t,
                    a.B + (b.B - a.B) * t,
                    a.A + (b.A - a.A) * t);
        }
        return (last.R, last.G, last.B, last.A);
    }

    /// <summary>The stops, in value order, for a legend to draw.</summary>
    public IReadOnlyList<(double Value, float R, float G, float B, float A)> Stops => _stops;

    /// <summary>White cloud, invisible where the sky is clear. The value is cover in per cent.</summary>
    public static ColourRamp CloudCover { get; } = new(
        (0, 1f, 1f, 1f, 0f),
        (25, 1f, 1f, 1f, 0.10f),
        (55, 0.97f, 0.97f, 0.98f, 0.45f),
        (80, 0.93f, 0.94f, 0.96f, 0.72f),
        (100, 0.88f, 0.90f, 0.94f, 0.88f));

    /// <summary>Air temperature in Celsius, cold blue to hot red, and translucent throughout.</summary>
    public static ColourRamp Temperature { get; } = new(
        (-40, 0.30f, 0.10f, 0.50f, 0.60f),
        (-20, 0.20f, 0.35f, 0.80f, 0.60f),
        (-5, 0.35f, 0.70f, 0.90f, 0.55f),
        (0, 0.60f, 0.85f, 0.90f, 0.50f),
        (10, 0.45f, 0.80f, 0.45f, 0.50f),
        (20, 0.95f, 0.85f, 0.35f, 0.55f),
        (30, 0.95f, 0.55f, 0.20f, 0.60f),
        (40, 0.85f, 0.15f, 0.15f, 0.65f),
        (50, 0.60f, 0.05f, 0.25f, 0.70f));

    /// <summary>Precipitation in millimetres an hour: nothing, then green through to violet.</summary>
    public static ColourRamp Precipitation { get; } = new(
        (0.0, 0.0f, 0.0f, 0.0f, 0.00f),
        (0.1, 0.40f, 0.75f, 0.95f, 0.45f),
        (0.5, 0.20f, 0.70f, 0.35f, 0.65f),
        (2.0, 0.95f, 0.85f, 0.25f, 0.75f),
        (8.0, 0.90f, 0.40f, 0.15f, 0.85f),
        (25.0, 0.80f, 0.15f, 0.55f, 0.90f));

    /// <summary>Wind speed in kilometres an hour, calm to gale.</summary>
    public static ColourRamp WindSpeed { get; } = new(
        (0, 0.55f, 0.75f, 0.55f, 0.25f),
        (15, 0.45f, 0.80f, 0.85f, 0.40f),
        (35, 0.95f, 0.85f, 0.35f, 0.55f),
        (60, 0.95f, 0.50f, 0.20f, 0.65f),
        (100, 0.80f, 0.15f, 0.30f, 0.75f));
}
