namespace TileRidge.Sun;

/// <summary>
/// A simulated clock that drives the light, optionally running faster than real time.
///
/// Simulated time is an anchor plus the wall time since it, multiplied by the speed — not an
/// accumulation of frame deltas. A renderer that draws on demand stops producing deltas the
/// moment nothing moves, so accumulating them would stop the sun whenever the view was still,
/// and the hosts clamp a long delta to avoid a tab that has been in the background snapping the
/// camera round. Wall time has neither problem.
/// </summary>
public sealed class SunClock
{
    private TimeProvider _time = TimeProvider.System;
    private DateTimeOffset _anchorSimulated;
    private long _anchorWall;
    private double _speed = 1;
    private bool _enabled;

    public SunClock()
    {
        _anchorSimulated = _time.GetUtcNow();
        _anchorWall = _time.GetTimestamp();
    }

    /// <summary>Raised when the sun has moved enough to be worth redrawing.</summary>
    public event Action? Moved;

    /// <summary>
    /// Where the clock reads. Injectable so the tests can run a day in a millisecond rather than
    /// waiting for one.
    /// </summary>
    public TimeProvider Time
    {
        get => _time;
        set { _time = value; Rebase(Now); }
    }

    /// <summary>Follow the sun rather than the manual azimuth and altitude.</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (value == _enabled) return;
            // Frozen on the way out and restarted from that same instant on the way in. Rebasing
            // only on the way in snapped the clock back to the last anchor, so ten minutes at 64x
            // followed by a toggle rewound the best part of half a day.
            if (!value) _anchorSimulated = Now;
            // Never told what time to start from, it starts from now rather than from whenever
            // the engine happened to be built, which could be hours ago in a long-running app.
            else if (!_timeWasSet) _anchorSimulated = _time.GetUtcNow();
            _anchorWall = _time.GetTimestamp();
            _enabled = value;
            Moved?.Invoke();
        }
    }

    /// <summary>
    /// How many simulated seconds pass per real second: 1, 4, 16, 64, or anything else.
    ///
    /// Rebased when it changes, so raising the speed carries on from the time now showing rather
    /// than recomputing the whole elapsed period at the new rate and jumping days.
    /// </summary>
    public double TimeScale
    {
        get => _speed;
        set
        {
            var v = Math.Clamp(value, 0, 100000);
            if (Math.Abs(v - _speed) < 1e-9) return;
            var showing = Now;
            _speed = v;
            Rebase(showing);
            Moved?.Invoke();
        }
    }

    /// <summary>The simulated instant, in UTC.</summary>
    public DateTimeOffset Now
    {
        get
        {
            // Held still while it is off: a clock nobody is watching should not be running, or
            // turning it back on would jump forward by however long it was away.
            if (!_enabled) return _anchorSimulated;
            var elapsed = _time.GetElapsedTime(_anchorWall);
            return _anchorSimulated + TimeSpan.FromTicks((long)(elapsed.Ticks * _speed));
        }
    }

    /// <summary>Whether anyone has said what time it is; see the first-enable rule above.</summary>
    private bool _timeWasSet;

    /// <summary>Moves the simulated clock to an instant and carries on from there.</summary>
    public void SetTime(DateTimeOffset utc)
    {
        _timeWasSet = true;
        Rebase(utc);
        Moved?.Invoke();
    }

    private void Rebase(DateTimeOffset simulated)
    {
        _anchorSimulated = simulated;
        _anchorWall = _time.GetTimestamp();
    }

    /// <summary>The sun's position now, for a place on the map.</summary>
    public SunAngle AngleAt(double latitudeDegrees, double longitudeDegrees) =>
        SolarPosition.At(Now, latitudeDegrees, longitudeDegrees);

    /// <summary>
    /// How much daylight there is, 1 by day and 0 at night, ramped through twilight.
    ///
    /// Civil twilight — the sun six degrees below the horizon — is where useful light ends, and
    /// the ramp starts a little above the horizon because the last few degrees before sunset are
    /// already much dimmer than noon.
    /// </summary>
    public static float DaylightAt(double altitudeDegrees)
    {
        const double full = 6.0, none = -6.0;
        if (altitudeDegrees >= full) return 1f;
        if (altitudeDegrees <= none) return 0f;
        var t = (altitudeDegrees - none) / (full - none);
        // Smoothstep, so dusk eases rather than ending on a visible line.
        return (float)(t * t * (3 - 2 * t));
    }
}
