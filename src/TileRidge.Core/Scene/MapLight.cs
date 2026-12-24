using System.Numerics;
using TileRidge.Camera;

namespace TileRidge.Scene;

/// <summary>
/// A light standing somewhere on the map and shining in one direction: a street lamp, a floodlight,
/// or the camera an NVR system is showing the coverage of.
///
/// Placed and aimed the way a real fitting is -- where it stands, how high, which way it faces and
/// how wide its beam -- rather than as a direction vector, so the same numbers that describe a
/// camera to <see cref="CameraSimulation"/> describe its light here.
///
/// The sun is not one of these. It is a single direction for the whole world and stays where it
/// is, in <see cref="TileRidgeEngine.SetLight"/>.
/// </summary>
/// <param name="WorldX">Where it stands, in world Mercator.</param>
/// <param name="WorldY">Where it stands, in world Mercator.</param>
/// <param name="HeightMetres">How far above the ground it is.</param>
/// <param name="BearingDegrees">
/// Which way it faces, as a compass bearing: 0 north, 90 east. The compass bearing, not the
/// camera's own anticlockwise one, because this is a description of a thing in the world.
/// </param>
/// <param name="TiltDegrees">How far below the horizontal it points. 0 is level, 90 straight down.</param>
/// <param name="ConeDegrees">The full angle of the beam. 360 makes it a lamp rather than a spot.</param>
/// <param name="RangeMetres">How far the light reaches. Nothing past this is touched at all.</param>
/// <param name="Colour">Its colour, 0 to 1 per channel.</param>
/// <param name="Intensity">How bright, with 1 a normal lamp. Scales the colour.</param>
/// <param name="GroundMetres">
/// The elevation of the ground it stands on, in metres. Added to <paramref name="HeightMetres"/>
/// so a light on a hillside is above the hillside and not above sea level.
/// </param>
public readonly record struct MapLight(
    double WorldX,
    double WorldY,
    double HeightMetres,
    double BearingDegrees,
    double TiltDegrees,
    double ConeDegrees = 70,
    double RangeMetres = 120,
    ShapeColour Colour = default,
    double Intensity = 1.0,
    double GroundMetres = 0)
{
    /// <summary>How soft the edge of the beam is, as a fraction of the cone's half angle.</summary>
    public double EdgeSoftness { get; init; } = 0.35;

    /// <summary>The colour actually used: the one given, or a warm white when none was.</summary>
    public ShapeColour EffectiveColour =>
        Colour is { R: 0, G: 0, B: 0 } ? new ShapeColour(1.0f, 0.93f, 0.78f) : Colour;

    /// <summary>
    /// The light a camera casts: standing where the camera stands, aimed where it aims, with a
    /// beam as wide as its lens and reaching as far as it sees.
    ///
    /// Takes the pose's own compass bearing and tilt rather than deriving them from a map camera,
    /// for the reason given on <see cref="CameraSimulation"/>: the map camera's bearing turns
    /// anticlockwise, and going through it is how the sign gets lost.
    /// </summary>
    /// <param name="pose">Where the camera is and what it looks at.</param>
    /// <param name="groundMetres">The elevation the camera's mast stands on.</param>
    /// <param name="aspectRatio">
    /// The view's width over its height. Pass the same one given to
    /// <see cref="CameraSimulation.ViewCone"/>, because the beam has to span the same angle the
    /// wedge does or the light and the outline of where it reaches disagree.
    /// </param>
    public static MapLight ForCamera(MapCameraPose pose, double groundMetres = 0,
                                     double aspectRatio = 16.0 / 9.0) => new(
        pose.X, pose.Y,
        pose.HeightMetres,
        pose.BearingDegrees,
        pose.TiltDegrees,
        // A pose's field of view is the VERTICAL angle, and the wedge spans the horizontal one
        // worked out from it and the aspect: tan(h/2) = tan(v/2) * aspect. Taking the vertical
        // angle here would light a cone narrower than the wedge drawn around it, which is the
        // one thing this must not do -- the whole point is that the two agree.
        ConeDegrees: HorizontalFieldOfView(pose.FieldOfViewDegrees, aspectRatio),
        RangeMetres: pose.RangeMetres,
        GroundMetres: groundMetres);

    /// <summary>The horizontal field of view a vertical one gives on a view of this shape.</summary>
    public static double HorizontalFieldOfView(double verticalDegrees, double aspectRatio)
    {
        var halfVertical = Math.Clamp(verticalDegrees, 0, 179) * 0.5 * Math.PI / 180;
        var halfHorizontal = Math.Atan(Math.Tan(halfVertical) * Math.Max(aspectRatio, 0.01));
        return Math.Min(halfHorizontal * 2 * 180 / Math.PI, 358);
    }

    /// <summary>Which way the beam points, as a unit vector in map axes with z up.</summary>
    public Vector3 Direction
    {
        get
        {
            var bearing = BearingDegrees * Math.PI / 180;
            var tilt = TiltDegrees * Math.PI / 180;
            var level = Math.Cos(tilt);
            // Map axes: north is +y, east is +x, so a compass bearing b runs (sin b, cos b).
            return Vector3.Normalize(new Vector3(
                (float)(Math.Sin(bearing) * level),
                (float)(Math.Cos(bearing) * level),
                (float)-Math.Sin(tilt)));
        }
    }
}

/// <summary>
/// The lights standing on the map, as the shaders can take them.
///
/// A small fixed number, because they travel as uniforms read by every pixel of every pass: the
/// cost of one more is paid by the whole frame, and a map is not a games engine. Four is enough
/// for the cameras covering one yard, which is what asked for this.
/// </summary>
public sealed class MapLightSet
{
    /// <summary>How many the shaders have room for. Raising it means changing them too.</summary>
    public const int Capacity = 4;

    /// <summary>Raised when a light is added, changed or removed, so the engine can redraw.</summary>
    internal Action? Changed { get; set; }

    private readonly List<MapLight> _lights = [];

    /// <summary>The lights, in the order they were added.</summary>
    public IReadOnlyList<MapLight> Lights => _lights;

    /// <summary>How many are set.</summary>
    public int Count => _lights.Count;

    /// <summary>
    /// Light the map from these, over and above the sun.
    ///
    /// Off by default, and with it off the shaders take exactly the path they always did.
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set { if (value == _enabled) return; _enabled = value; Changed?.Invoke(); }
    }
    private bool _enabled;

    /// <summary>Adds a light. Returns false when there is no room for another.</summary>
    public bool Add(MapLight light)
    {
        if (_lights.Count >= Capacity) return false;
        _lights.Add(light);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Replaces the light at an index, for moving one that is already there.</summary>
    public void Set(int index, MapLight light)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _lights.Count);
        if (_lights[index] == light) return;
        _lights[index] = light;
        Changed?.Invoke();
    }

    /// <summary>Takes them all off.</summary>
    public void Clear()
    {
        if (_lights.Count == 0) return;
        _lights.Clear();
        Changed?.Invoke();
    }
}
