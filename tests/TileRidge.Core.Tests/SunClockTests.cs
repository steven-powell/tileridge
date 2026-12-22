using TileRidge.Sun;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// The clock that carries the sun. Driven by a fake time source, so a day passes in a
/// millisecond and the behaviour that matters — that speed changes do not make time jump, and
/// that a still view does not stop the sun — is checked rather than assumed.
/// </summary>
public class SunClockTests
{
    private static (SunClock Clock, FakeTimeProvider Time) Build(DateTimeOffset start)
    {
        var time = new FakeTimeProvider(start);
        var clock = new SunClock { Time = time };
        clock.SetTime(start);
        // Running, because a clock that is not driving the light is deliberately held still.
        clock.Enabled = true;
        return (clock, time);
    }

    [Fact]
    public void AtNormalSpeed_SimulatedTimeTracksRealTime()
    {
        var (clock, time) = Build(new DateTimeOffset(2025, 6, 21, 9, 0, 0, TimeSpan.Zero));
        time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(9.5, clock.Now.UtcDateTime.TimeOfDay.TotalHours, 3);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(16)]
    [InlineData(64)]
    public void AtSpeed_AnHourOfRealTimePassesThatManyHours(double speed)
    {
        var (clock, time) = Build(new DateTimeOffset(2025, 6, 21, 0, 0, 0, TimeSpan.Zero));
        clock.TimeScale = speed;
        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(speed, (clock.Now - new DateTimeOffset(2025, 6, 21, 0, 0, 0, TimeSpan.Zero)).TotalHours, 2);
    }

    [Fact]
    public void ChangingSpeed_CarriesOnFromTheTimeShowing()
    {
        // The trap: recomputing the whole elapsed period at the new rate, which turns an hour at
        // 1x into 64 hours the instant the speed is raised.
        var (clock, time) = Build(new DateTimeOffset(2025, 6, 21, 0, 0, 0, TimeSpan.Zero));
        time.Advance(TimeSpan.FromHours(1));
        var before = clock.Now;

        clock.TimeScale = 64;
        Assert.Equal(before, clock.Now);            // no jump at the moment of the change

        time.Advance(TimeSpan.FromMinutes(1));
        // To the second: 64/60 of an hour is not a whole number of ticks, and the sun does not
        // care about the hundred-nanosecond difference.
        Assert.True(Math.Abs((clock.Now - before.AddHours(64.0 / 60)).TotalSeconds) < 1,
            $"expected about {before.AddHours(64.0 / 60):O}, got {clock.Now:O}");
    }

    [Fact]
    public void TheSunKeepsMovingWhileNothingIsDrawn()
    {
        // Driven by wall time rather than frame deltas, so a view nobody is touching still sees
        // the light move. Accumulating deltas would freeze the sun exactly when the renderer
        // went idle, which is most of the time.
        var (clock, time) = Build(new DateTimeOffset(2025, 6, 21, 6, 0, 0, TimeSpan.Zero));
        clock.TimeScale = 64;
        var first = clock.AngleAt(51.48, 0);
        time.Advance(TimeSpan.FromMinutes(5));      // no frames drawn in between
        var later = clock.AngleAt(51.48, 0);
        Assert.True(later.AltitudeDegrees > first.AltitudeDegrees + 1,
            $"the morning sun should have climbed: {first.AltitudeDegrees:F1}° then {later.AltitudeDegrees:F1}°");
    }

    [Fact]
    public void TurningItOnDoesNotReplayTheTimeItWasOff()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2025, 6, 21, 12, 0, 0, TimeSpan.Zero));
        var clock = new SunClock { Time = time };
        clock.SetTime(new DateTimeOffset(2025, 6, 21, 12, 0, 0, TimeSpan.Zero));
        time.Advance(TimeSpan.FromHours(5));        // five hours with the sun not running
        clock.Enabled = true;
        Assert.Equal(12.0, clock.Now.UtcDateTime.TimeOfDay.TotalHours, 2);
    }

    [Theory]
    [InlineData(45, 1f)]        // high sun: full daylight
    [InlineData(10, 1f)]
    [InlineData(0, 0.5f)]       // on the horizon: halfway through the ramp
    [InlineData(-10, 0f)]       // well past civil twilight: night
    public void DaylightRampsThroughTwilightRatherThanSwitching(double altitude, float expected)
    {
        Assert.Equal(expected, SunClock.DaylightAt(altitude), 2);
    }

    [Fact]
    public void DaylightIsMonotonic()
    {
        // However the ramp is shaped, the sun going down must never brighten the scene.
        var previous = 1f;
        for (var alt = 20.0; alt >= -20.0; alt -= 0.5)
        {
            var d = SunClock.DaylightAt(alt);
            Assert.True(d <= previous + 1e-6, $"daylight rose from {previous} to {d} at {alt}°");
            previous = d;
        }
    }
}

/// <summary>
/// Turning the sun off and on again. Separate because the first version got it wrong in a way
/// only a toggle shows: it rebased to the last anchor rather than to the time on the clock, so
/// ten minutes at sixty-four times speed rewound about half a day.
/// </summary>
public class SunClockToggleTests
{
    private static (SunClock Clock, FakeTimeProvider Time) Build(DateTimeOffset start)
    {
        var time = new FakeTimeProvider(start);
        var clock = new SunClock { Time = time };
        clock.SetTime(start);
        return (clock, time);
    }

    [Fact]
    public void TurningItOffAndOnAgainCarriesOnFromWhereItStopped()
    {
        var noon = new DateTimeOffset(2025, 6, 21, 12, 0, 0, TimeSpan.Zero);
        var (clock, time) = Build(noon);
        clock.Enabled = true;

        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(13, clock.Now.UtcDateTime.Hour);

        clock.Enabled = false;
        time.Advance(TimeSpan.FromHours(5));        // five hours with the sun switched off
        Assert.Equal(13, clock.Now.UtcDateTime.Hour);   // the clock was not running

        clock.Enabled = true;
        Assert.Equal(13, clock.Now.UtcDateTime.Hour);   // and it did not jump on the way back
    }

    [Fact]
    public void AToggleAtSpeedDoesNotRewind()
    {
        // The exact shape of the bug: at 64x, ten minutes of wall time is over ten hours of
        // simulated time, and the first version threw all of it away on the way back in.
        var (clock, time) = Build(new DateTimeOffset(2025, 6, 21, 0, 0, 0, TimeSpan.Zero));
        clock.TimeScale = 64;
        clock.Enabled = true;
        time.Advance(TimeSpan.FromMinutes(10));
        var before = clock.Now;

        clock.Enabled = false;
        clock.Enabled = true;

        Assert.Equal(before, clock.Now);
    }
}

/// <summary>
/// Where the clock starts when nobody says. Separate because the first version started from
/// whenever the engine happened to be constructed, which in a long-running app is not now.
/// </summary>
public class SunClockFirstEnableTests
{
    [Fact]
    public void WithNoTimeSetItStartsFromNowRatherThanFromConstruction()
    {
        var built = new DateTimeOffset(2025, 6, 21, 9, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(built);
        var clock = new SunClock { Time = time };

        time.Advance(TimeSpan.FromHours(7));          // the app has been open all day
        clock.Enabled = true;

        Assert.Equal(16, clock.Now.UtcDateTime.Hour); // not 9
    }

    [Fact]
    public void AnExplicitTimeIsNotOverwrittenByTheFirstEnable()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2025, 6, 21, 9, 0, 0, TimeSpan.Zero));
        var clock = new SunClock { Time = time };
        clock.SetTime(new DateTimeOffset(2025, 1, 1, 3, 0, 0, TimeSpan.Zero));

        time.Advance(TimeSpan.FromHours(7));
        clock.Enabled = true;

        Assert.Equal(new DateTime(2025, 1, 1, 3, 0, 0), clock.Now.UtcDateTime);
    }
}
