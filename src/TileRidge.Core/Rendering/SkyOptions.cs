namespace TileRidge.Rendering;

/// <summary>
/// Whether to draw a sky, and what kind of air it is made of.
/// <para>Off by default. A map seen from above has no sky in it, and a renderer that quietly
/// changed what every existing view looked like would be the wrong default. The sky only enters
/// the frame once the camera is tilted far enough for the horizon to come into view, which is
/// <c>90 - FieldOfView / 2</c>: 67.5 degrees at the default 45 degree lens. The default
/// <c>MapCamera.MaxPitch</c> is 60, so an application wanting a sky raises that too.</para>
/// </summary>
public sealed class SkyOptions
{
    /// <summary>Raised whenever a setting changes, so the host can ask for a frame.</summary>
    public Action? Changed { get; set; }

    private bool _enabled;
    private double _haze = 1.0;
    private double _sunDisc = 1.0;

    /// <summary>
    /// Draws the atmosphere behind the map. When off the frame is cleared to
    /// <see cref="TileRidgeEngine.BackgroundColor"/> exactly as before, and glass keeps the
    /// backdrop-derived reflection it had.
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set { if (_enabled != value) { _enabled = value; Changed?.Invoke(); } }
    }

    /// <summary>
    /// How much dust is in the air, relative to a clear day. Above 1 the haze near the sun grows
    /// whiter and the horizon pales; below it the sky deepens towards the colour of thin air.
    /// </summary>
    public double Haze
    {
        get => _haze;
        set
        {
            var v = Math.Clamp(value, 0.1, 6.0);
            if (Math.Abs(_haze - v) > 1e-9) { _haze = v; Changed?.Invoke(); }
        }
    }

    /// <summary>
    /// How bright the sun's own disc is, 0 to leave it out. The glare around it comes from the
    /// scattering itself and is there either way.
    /// </summary>
    public double SunDisc
    {
        get => _sunDisc;
        set
        {
            var v = Math.Clamp(value, 0.0, 4.0);
            if (Math.Abs(_sunDisc - v) > 1e-9) { _sunDisc = v; Changed?.Invoke(); }
        }
    }

    /// <summary>
    /// How far the sky's own colour replaces the backdrop in a reflection off glass, 0 to 1.
    ///
    /// <para>This is what keeps a mirrored tower and the sky beside it the same colour. Without
    /// it a sunset would put an orange sky behind a building whose windows still reflected a blue
    /// one, which reads immediately as wrong.</para>
    /// </summary>
    public double ReflectionStrength
    {
        get => _reflectionStrength;
        set
        {
            var v = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(_reflectionStrength - v) > 1e-9) { _reflectionStrength = v; Changed?.Invoke(); }
        }
    }
    private double _reflectionStrength = 1.0;
}
