namespace TileRidge.Scene;

/// <summary>What is falling, if anything.</summary>
public enum WeatherKind
{
    /// <summary>Nothing. Costs one branch a frame and no draw at all.</summary>
    None,
    /// <summary>Thin bright streaks, slanted by the wind and falling fast.</summary>
    Rain,
    /// <summary>Slow fat flakes that drift sideways as they fall.</summary>
    Snow,
}

/// <summary>
/// Rain or snow around the camera.
///
/// <para>Drawn as one instanced quad per particle in a box that follows the eye, with every
/// position worked out in the vertex shader from the particle's own index. Nothing is stored
/// per particle and nothing is uploaded per frame: turning the intensity up is a larger
/// instance count, not a bigger buffer. That matters most in a browser, where a buffer upload
/// a frame is an interop crossing a frame.</para>
///
/// <para>The box is sized from the view rather than in fixed metres. A kilometre-wide box of
/// rain is invisible from orbit and a hundred metres of it is a wall of white at street level,
/// so the box scales with how much ground a pixel covers.</para>
/// </summary>
public sealed class WeatherOptions
{
    private WeatherKind _kind = WeatherKind.None;
    private double _intensity = 0.5;

    /// <summary>Raised when something changed that the next frame has to show.</summary>
    internal Action? Changed { get; set; }

    /// <summary>What is falling. <see cref="WeatherKind.None"/> draws nothing at all.</summary>
    public WeatherKind Kind
    {
        get => _kind;
        set { if (value == _kind) return; _kind = value; Changed?.Invoke(); }
    }

    /// <summary>
    /// How hard it is coming down, 0 to 1. Drives the number of particles, not their size:
    /// heavier rain is more of it, not bigger drops.
    /// </summary>
    public double Intensity
    {
        get => _intensity;
        set
        {
            var v = Math.Clamp(value, 0, 1);
            if (Math.Abs(v - _intensity) < 1e-6) return;
            _intensity = v;
            Changed?.Invoke();
        }
    }

    /// <summary>The most particles drawn, at intensity 1.</summary>
    public int MaxParticles { get; set; } = 24_000;

    /// <summary>
    /// How far the wind pushes it sideways, as a fraction of how fast it falls. Rain slanting
    /// slightly is also what keeps it from being a field of dots when seen from straight above.
    /// </summary>
    public double Wind { get; set; } = 0.25;

    /// <summary>Which way the wind blows, degrees clockwise from north.</summary>
    public double WindBearingDegrees { get; set; } = 135;

    /// <summary>True when there is anything to draw.</summary>
    public bool Falling => _kind != WeatherKind.None && _intensity > 0;

    /// <summary>How many particles this frame draws.</summary>
    public int ParticleCount => Falling
        ? Math.Max(1, (int)(MaxParticles * _intensity))
        : 0;

    public override string ToString() =>
        Falling ? $"{_kind} {_intensity:P0} ({ParticleCount:N0})" : "no weather";
}
