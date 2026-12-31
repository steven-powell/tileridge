using TileRidge.Data;

namespace TileRidge.Weather;

/// <summary>
/// One fetch of the weather over a rectangle of the world: the readings as they came back, and
/// the same numbers arranged as grids ready to be drawn.
///
/// <para>Both forms, because they are wanted for different things. The grids become the fields
/// painted over the ground, where what matters is a value anywhere. The readings stay as a list
/// because a symbol belongs at a place - one icon, one arrow, one number per post, not an icon
/// smeared across a tile.</para>
/// </summary>
public sealed class WeatherSnapshot
{
    internal WeatherSnapshot(IReadOnlyList<WeatherReading> readings,
                             double west, double south, double stepLon, double stepLat,
                             int columns, int rows, DateTimeOffset taken)
    {
        Readings = readings;
        West = west; South = south; StepLon = stepLon; StepLat = stepLat;
        Columns = columns; Rows = rows;
        Taken = taken;

        Temperature = Build(r => r.TemperatureC);
        Precipitation = Build(r => r.PrecipitationMm);
        Snowfall = Build(r => r.SnowfallCm);
        CloudCover = Build(r => r.CloudCoverPercent);
        WindSpeed = Build(r => r.WindSpeedKmh);

        ValueGrid Build(Func<WeatherReading, double> pick)
        {
            var values = new double[columns * rows];
            for (var i = 0; i < values.Length; i++)
                values[i] = i < readings.Count ? pick(readings[i]) : double.NaN;
            return new ValueGrid(west, south, stepLon, stepLat, columns, rows, values);
        }
    }

    /// <summary>Every post, row-major from the south-west corner.</summary>
    public IReadOnlyList<WeatherReading> Readings { get; }

    public double West { get; }
    public double South { get; }
    public double StepLon { get; }
    public double StepLat { get; }
    public int Columns { get; }
    public int Rows { get; }

    /// <summary>When this was fetched, by our clock.</summary>
    public DateTimeOffset Taken { get; }

    public ValueGrid Temperature { get; }
    public ValueGrid Precipitation { get; }
    public ValueGrid Snowfall { get; }
    public ValueGrid CloudCover { get; }
    public ValueGrid WindSpeed { get; }

    /// <summary>The reading nearest a place, for driving what falls on the camera.</summary>
    public WeatherReading Nearest(double lon, double lat)
    {
        var best = Readings[0];
        var bestD = double.MaxValue;
        foreach (var r in Readings)
        {
            var dx = (r.Lon - lon) * Math.Cos(lat * Math.PI / 180.0);
            var dy = r.Lat - lat;
            var d = dx * dx + dy * dy;
            if (d >= bestD) continue;
            bestD = d;
            best = r;
        }
        return best;
    }

    /// <summary>Whether a rectangle is inside what this snapshot covers, with a little to spare.</summary>
    public bool Covers(double west, double south, double east, double north)
        => west >= West - StepLon && east <= West + StepLon * (Columns - 1) + StepLon
        && south >= South - StepLat && north <= South + StepLat * (Rows - 1) + StepLat;
}
