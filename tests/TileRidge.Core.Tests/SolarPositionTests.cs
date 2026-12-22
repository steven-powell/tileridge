using TileRidge.Sun;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// The sun is checked against the sky, not against itself.
///
/// A solar position that is quietly wrong looks exactly like one that is right until somebody
/// who knows where the sun should be looks at the screen. So every check here is a fact about
/// the real sun — it is overhead at the equator at an equinox, it rises due east at an equinox,
/// it is due north at midday in Sydney, it does not rise at all inside the Arctic circle in
/// December — rather than a value this code produced on an earlier run.
/// </summary>
public class SolarPositionTests
{
    /// <summary>Highest the sun gets that day, by sampling every four minutes.</summary>
    private static SunAngle HighestOfDay(DateTimeOffset dayUtc, double lat, double lon)
    {
        var best = new SunAngle(0, -90);
        var start = new DateTimeOffset(dayUtc.UtcDateTime.Date, TimeSpan.Zero);
        for (int m = 0; m < 24 * 60; m += 4)
        {
            var a = SolarPosition.At(start.AddMinutes(m), lat, lon);
            if (a.AltitudeDegrees > best.AltitudeDegrees) best = a;
        }
        return best;
    }

    [Fact]
    public void AtAnEquinoxNoonOnTheEquator_TheSunIsOverhead()
    {
        // 20 March 2025 is an equinox: the sun stands over the equator.
        var highest = HighestOfDay(new DateTimeOffset(2025, 3, 20, 0, 0, 0, TimeSpan.Zero), 0, 0);
        Assert.True(highest.AltitudeDegrees > 89.0,
            $"the equinox sun should be all but overhead at the equator, got {highest.AltitudeDegrees:F2}°");
    }

    [Fact]
    public void AtAnEquinox_TheSunRisesDueEast()
    {
        // True at every latitude, which is what makes it a good check: it pins the azimuth
        // convention without depending on the declination being exactly zero.
        var start = new DateTimeOffset(2025, 3, 20, 0, 0, 0, TimeSpan.Zero);
        SunAngle? atRise = null;
        var previous = SolarPosition.At(start, 51.48, 0);        // Greenwich
        for (int m = 1; m < 24 * 60; m++)
        {
            var now = SolarPosition.At(start.AddMinutes(m), 51.48, 0);
            if (previous.AltitudeDegrees < 0 && now.AltitudeDegrees >= 0) { atRise = now; break; }
            previous = now;
        }
        Assert.NotNull(atRise);
        Assert.True(Math.Abs(atRise!.Value.AzimuthDegrees - 90) < 2.0,
            $"an equinox sunrise is due east, got {atRise.Value.AzimuthDegrees:F1}°");
    }

    [Theory]
    // Noon altitude is 90 minus the angle between the latitude and the sun's declination, which
    // on these dates is about +23.44 and -23.44.
    [InlineData("2025-06-21", 0.0, 66.6)]      // equator, northern summer: sun to the north
    [InlineData("2025-12-21", 0.0, 66.6)]      // equator, northern winter: sun to the south
    [InlineData("2025-06-21", 51.48, 62.0)]    // Greenwich in June
    [InlineData("2025-12-21", 51.48, 15.1)]    // and in December
    [InlineData("2025-12-21", 46.85, 19.7)]    // Rainier in December
    [InlineData("2025-12-21", 60.57, 6.0)]     // Mount Logan, barely above the horizon
    public void TheNoonSunReachesTheHeightTheLatitudeAllows(string date, double latitude, double expected)
    {
        var day = DateTimeOffset.Parse(date + "T00:00:00Z");
        var highest = HighestOfDay(day, latitude, 0);
        Assert.True(Math.Abs(highest.AltitudeDegrees - expected) < 1.0,
            $"at {latitude}° on {date} the noon sun should reach about {expected}°, got {highest.AltitudeDegrees:F1}°");
    }

    [Fact]
    public void InsideTheArcticCircleInDecember_TheSunNeverRises()
    {
        var highest = HighestOfDay(new DateTimeOffset(2025, 12, 21, 0, 0, 0, TimeSpan.Zero), 80, 0);
        Assert.True(highest.AltitudeDegrees < 0,
            $"80°N in December is polar night, but the sun reached {highest.AltitudeDegrees:F1}°");
    }

    [Fact]
    public void InsideTheArcticCircleInJune_TheSunNeverSets()
    {
        var start = new DateTimeOffset(2025, 6, 21, 0, 0, 0, TimeSpan.Zero);
        for (int m = 0; m < 24 * 60; m += 10)
        {
            var a = SolarPosition.At(start.AddMinutes(m), 80, 0);
            Assert.True(a.AltitudeDegrees > 0,
                $"80°N in June is midnight sun, but at minute {m} the sun was at {a.AltitudeDegrees:F1}°");
        }
    }

    [Fact]
    public void SouthOfTheEquator_TheMiddaySunIsInTheNorth()
    {
        // The check that would catch a hemisphere sign error, which a northern-only test cannot.
        var highest = HighestOfDay(new DateTimeOffset(2025, 6, 21, 0, 0, 0, TimeSpan.Zero), -33.87, 151.21);
        var fromNorth = Math.Min(highest.AzimuthDegrees, 360 - highest.AzimuthDegrees);
        Assert.True(fromNorth < 5.0,
            $"Sydney's midday sun should be due north, got a bearing of {highest.AzimuthDegrees:F1}°");
    }

    [Fact]
    public void NorthOfTheEquator_TheMiddaySunIsInTheSouth()
    {
        var highest = HighestOfDay(new DateTimeOffset(2025, 6, 21, 0, 0, 0, TimeSpan.Zero), 51.48, 0);
        Assert.True(Math.Abs(highest.AzimuthDegrees - 180) < 5.0,
            $"Greenwich's midday sun should be due south, got {highest.AzimuthDegrees:F1}°");
    }

    [Fact]
    public void TheSunMovesWestwardThroughTheDay()
    {
        // East in the morning, south at midday, west in the evening. A sign error anywhere in
        // the hour angle reverses this.
        var noon = SolarPosition.At(new DateTimeOffset(2025, 6, 21, 12, 0, 0, TimeSpan.Zero), 51.48, 0);
        var morning = SolarPosition.At(new DateTimeOffset(2025, 6, 21, 8, 0, 0, TimeSpan.Zero), 51.48, 0);
        var evening = SolarPosition.At(new DateTimeOffset(2025, 6, 21, 16, 0, 0, TimeSpan.Zero), 51.48, 0);
        Assert.True(morning.AzimuthDegrees < noon.AzimuthDegrees, $"morning {morning.AzimuthDegrees:F0}° vs noon {noon.AzimuthDegrees:F0}°");
        Assert.True(evening.AzimuthDegrees > noon.AzimuthDegrees, $"evening {evening.AzimuthDegrees:F0}° vs noon {noon.AzimuthDegrees:F0}°");
    }
}

/// <summary>
/// Finding dawn, rather than assuming it is at six. Checked against times that can be looked up
/// for real places, because a sunrise this code agrees with itself about is worth nothing.
/// </summary>
public class SunriseSearchTests
{
    private static readonly DateTimeOffset MidDecember = new(2025, 12, 20, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void RainierSunriseInDecemberIsAboutAQuarterToEight()
    {
        // 46.85 N, 121.76 W. Published sunrise there on 20 December is 07:51 local (15:51 UTC).
        var dawn = SolarPosition.NextCrossing(MidDecember, 46.8523, -121.7603, -0.833, rising: true);
        Assert.NotNull(dawn);
        var utcHour = dawn!.Value.UtcDateTime.TimeOfDay.TotalHours;
        Assert.InRange(utcHour, 15.5, 16.2);
    }

    [Fact]
    public void LondonSunriseInDecemberIsAboutEight()
    {
        // 51.5 N, 0.13 W. Published sunrise on 20 December is 08:03 local, which is UTC there.
        var dawn = SolarPosition.NextCrossing(MidDecember, 51.5074, -0.1278, -0.833, rising: true);
        Assert.NotNull(dawn);
        Assert.InRange(dawn!.Value.UtcDateTime.TimeOfDay.TotalHours, 7.7, 8.4);
    }

    [Fact]
    public void InsideTheArcticCircleInDecemberTheSunNeverRises()
    {
        // 80 N in December: polar night, so there is no crossing to find and the honest answer
        // is none, not a time that happens to be the least dark.
        Assert.Null(SolarPosition.NextCrossing(MidDecember, 80.0, 20.0, -0.833, rising: true));
    }

    [Fact]
    public void SunsetIsFoundAsWellAsSunrise()
    {
        var dusk = SolarPosition.NextCrossing(MidDecember, 51.5074, -0.1278, -0.833, rising: false);
        Assert.NotNull(dusk);
        // Published sunset in London on 20 December is 15:53.
        Assert.InRange(dusk!.Value.UtcDateTime.TimeOfDay.TotalHours, 15.6, 16.2);
    }
}
