namespace TileRidge.Weather;

/// <summary>What the weather is at one place, as the model has it.</summary>
/// <param name="Lon">Longitude the reading was taken at, degrees.</param>
/// <param name="Lat">Latitude, degrees.</param>
/// <param name="TemperatureC">Air temperature two metres up, Celsius.</param>
/// <param name="PrecipitationMm">Precipitation in the last hour, millimetres - rain and melted snow alike.</param>
/// <param name="SnowfallCm">Of which snow, in centimetres of depth.</param>
/// <param name="CloudCoverPercent">How much of the sky is covered, 0 to 100.</param>
/// <param name="WindSpeedKmh">Wind ten metres up, kilometres an hour.</param>
/// <param name="WindFromDegrees">Where that wind is coming from, degrees clockwise from north.</param>
public readonly record struct WeatherReading(
    double Lon, double Lat,
    double TemperatureC,
    double PrecipitationMm,
    double SnowfallCm,
    double CloudCoverPercent,
    double WindSpeedKmh,
    double WindFromDegrees)
{
    /// <summary>Whether what is falling is snow rather than rain.</summary>
    public bool IsSnow => SnowfallCm > 0.01;

    /// <summary>Whether anything is falling at all.</summary>
    public bool IsWet => PrecipitationMm > 0.02 || SnowfallCm > 0.01;

    /// <summary>
    /// How hard it is coming down, 0 to 1, for driving the particles the engine already has.
    ///
    /// Not a linear reading of the millimetres. Rain goes from "you would put a hood up" to
    /// "you would not go out" across about ten millimetres an hour, and a linear scale spends
    /// nearly all of its range on weather nobody is standing in; the square root keeps the
    /// interesting end of it legible.
    /// </summary>
    public double Intensity
    {
        get
        {
            var mm = Math.Max(PrecipitationMm, SnowfallCm * 7.0);   // ~7 mm of snow to 1 mm of water
            if (mm <= 0.02) return 0;
            return Math.Clamp(Math.Sqrt(mm / 10.0), 0.08, 1.0);
        }
    }
}
