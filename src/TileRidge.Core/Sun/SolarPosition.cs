namespace TileRidge.Sun;

/// <summary>Where the sun is, as the map's light wants it: a compass bearing and a height.</summary>
public readonly record struct SunAngle(double AzimuthDegrees, double AltitudeDegrees)
{
    /// <summary>True when the sun is above the horizon.</summary>
    public bool IsUp => AltitudeDegrees > 0;
}

/// <summary>
/// The sun's position for a moment and a place, by the NOAA solar position algorithm.
///
/// Good to a hundredth of a degree, which is far beyond what a shadow needs, but the algorithm
/// is the one with published reference values — and a solar position that is quietly wrong is
/// indistinguishable from one that is right until someone who knows the sky looks at it. The
/// tests check it against facts rather than against itself: the sun is overhead at the equator
/// at an equinox noon, rises due east at an equinox, and never rises inside the Arctic circle
/// in December.
/// </summary>
public static class SolarPosition
{
    /// <summary>
    /// Azimuth clockwise from north and altitude above the horizon, for a UTC instant.
    ///
    /// Altitude is geometric: it goes negative at night rather than being clamped, because
    /// whether the sun has set is exactly what the caller needs to know.
    /// </summary>
    public static SunAngle At(DateTimeOffset utc, double latitudeDegrees, double longitudeDegrees)
    {
        var julianDay = ToJulianDay(utc.UtcDateTime);
        var t = (julianDay - 2451545.0) / 36525.0;          // Julian centuries since J2000.0

        // The sun's position as if the earth's orbit were circular, then the correction for the
        // fact that it is not.
        var meanLongitude = Wrap360(280.46646 + t * (36000.76983 + t * 0.0003032));
        var meanAnomaly = 357.52911 + t * (35999.05029 - 0.0001537 * t);
        var eccentricity = 0.016708634 - t * (0.000042037 + 0.0000001267 * t);

        var m = Radians(meanAnomaly);
        var centre = Math.Sin(m) * (1.914602 - t * (0.004817 + 0.000014 * t))
                   + Math.Sin(2 * m) * (0.019993 - 0.000101 * t)
                   + Math.Sin(3 * m) * 0.000289;

        var trueLongitude = meanLongitude + centre;
        var apparentLongitude = trueLongitude - 0.00569
                              - 0.00478 * Math.Sin(Radians(125.04 - 1934.136 * t));

        // The tilt of the earth's axis, which is what gives us seasons.
        var meanObliquity = 23.0 + (26.0 + (21.448 - t * (46.815 + t * (0.00059 - t * 0.001813))) / 60.0) / 60.0;
        var obliquity = meanObliquity + 0.00256 * Math.Cos(Radians(125.04 - 1934.136 * t));

        var declination = Degrees(Math.Asin(Math.Sin(Radians(obliquity)) * Math.Sin(Radians(apparentLongitude))));

        // How far the real sun runs ahead of or behind clock time, in minutes.
        var y = Math.Tan(Radians(obliquity / 2));
        y *= y;
        var l0 = Radians(meanLongitude);
        var equationOfTime = 4 * Degrees(
            y * Math.Sin(2 * l0)
            - 2 * eccentricity * Math.Sin(m)
            + 4 * eccentricity * y * Math.Sin(m) * Math.Cos(2 * l0)
            - 0.5 * y * y * Math.Sin(4 * l0)
            - 1.25 * eccentricity * eccentricity * Math.Sin(2 * m));

        var utcMinutes = utc.UtcDateTime.TimeOfDay.TotalMinutes;
        // True solar time at this longitude, in minutes from local solar midnight.
        var trueSolarTime = Mod(utcMinutes + equationOfTime + 4 * longitudeDegrees, 1440);
        var hourAngle = trueSolarTime / 4 < 0 ? trueSolarTime / 4 + 180 : trueSolarTime / 4 - 180;

        var lat = Radians(latitudeDegrees);
        var dec = Radians(declination);
        var ha = Radians(hourAngle);

        var cosZenith = Math.Sin(lat) * Math.Sin(dec) + Math.Cos(lat) * Math.Cos(dec) * Math.Cos(ha);
        cosZenith = Math.Clamp(cosZenith, -1, 1);
        var zenith = Math.Acos(cosZenith);
        var altitude = 90 - Degrees(zenith);

        double azimuth;
        var denominator = Math.Cos(lat) * Math.Sin(zenith);
        if (Math.Abs(denominator) < 1e-9)
        {
            // Directly overhead, or at a pole: the bearing is meaningless, so pick a stable one.
            azimuth = hourAngle > 0 ? 180 : 0;
        }
        else
        {
            var cosAzimuth = Math.Clamp((Math.Sin(lat) * cosZenith - Math.Sin(dec)) / denominator, -1, 1);
            azimuth = Degrees(Math.Acos(cosAzimuth));
            // Acos gives the angle from south; before solar noon the sun is east of it.
            azimuth = hourAngle > 0 ? Wrap360(azimuth + 180) : Wrap360(540 - azimuth);
        }

        return new SunAngle(azimuth, altitude);
    }

    /// <summary>
    /// The Julian day number, which is what every term above is written against.
    /// </summary>
    private static double ToJulianDay(DateTime utc)
    {
        int year = utc.Year, month = utc.Month;
        double day = utc.Day + utc.TimeOfDay.TotalDays;
        if (month <= 2) { year -= 1; month += 12; }
        var a = Math.Floor(year / 100.0);
        var b = 2 - a + Math.Floor(a / 4.0);
        return Math.Floor(365.25 * (year + 4716)) + Math.Floor(30.6001 * (month + 1)) + day + b - 1524.5;
    }

    private static double Radians(double degrees) => degrees * Math.PI / 180.0;
    private static double Degrees(double radians) => radians * 180.0 / Math.PI;
    private static double Wrap360(double degrees) => Mod(degrees, 360);
    private static double Mod(double value, double modulus)
    {
        var r = value % modulus;
        return r < 0 ? r + modulus : r;
    }

    /// <summary>
    /// The next moment the sun passes the given altitude at this place, searched forward from
    /// <paramref name="from"/> over at most <paramref name="withinHours"/>, or null if it never
    /// does — which is the ordinary answer inside the polar circles in winter and summer.
    ///
    /// Needed because "dawn is six in the morning" is only true near an equinox. At Rainier in
    /// December the sun does not clear the horizon until a quarter to eight, so a jump to six
    /// landed in the dark and looked like the feature was broken.
    /// </summary>
    public static DateTimeOffset? NextCrossing(
        DateTimeOffset from, double latitudeDegrees, double longitudeDegrees,
        double altitudeDegrees, bool rising, double withinHours = 26)
    {
        // Ten-minute steps to find the bracket, then bisection: a crossing is a smooth sign
        // change, so there is nothing to be gained from a finer scan.
        const double StepMinutes = 10;
        var steps = (int)(withinHours * 60 / StepMinutes);
        var previous = At(from, latitudeDegrees, longitudeDegrees).AltitudeDegrees - altitudeDegrees;

        for (var i = 1; i <= steps; i++)
        {
            var t = from.AddMinutes(i * StepMinutes);
            var current = At(t, latitudeDegrees, longitudeDegrees).AltitudeDegrees - altitudeDegrees;
            var crossed = rising ? previous < 0 && current >= 0 : previous > 0 && current <= 0;
            if (crossed)
            {
                var low = t.AddMinutes(-StepMinutes);
                var high = t;
                for (var b = 0; b < 24; b++)
                {
                    var mid = low + (high - low) / 2;
                    var value = At(mid, latitudeDegrees, longitudeDegrees).AltitudeDegrees - altitudeDegrees;
                    if (rising == value < 0) low = mid; else high = mid;
                }
                return low + (high - low) / 2;
            }
            previous = current;
        }
        return null;
    }
}
