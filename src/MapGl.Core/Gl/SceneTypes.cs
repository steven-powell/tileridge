using System.Numerics;
using System.Runtime.InteropServices;

namespace MapGl.Gl;

/// <summary>
/// One instance of a model: where it stands, which way it faces, how big, what colour.
///
/// Positions are metres east and north of a scene anchor rather than absolute Web Mercator,
/// because at Amsterdam's coordinates a float32 steps about half a metre — enough to make a car
/// jitter between frames and a wall miss its neighbour. The anchor is held in double precision
/// and only the small offset reaches the GPU.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct SceneInstance
{
    public float EastMetres, NorthMetres, UpMetres;
    public float YawRadians;
    public float Scale;
    public float Red, Green, Blue;
}

/// <summary>A mesh to draw, and the instances of it.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct SceneDrawRecord(
    uint Mesh,
    uint InstanceBuffer,
    int InstanceCount);

/// <summary>State shared by everything in the scene for one frame.</summary>
public readonly record struct SceneFrameUniforms(
    Matrix4x4 ViewProjection,
    /// <summary>Scene anchor relative to the render origin, in map units.</summary>
    float AnchorX, float AnchorY,
    /// <summary>Map units per metre horizontally, and for an object's own height.</summary>
    float UnitsPerMetre,
    /// <summary>Map units per metre for ground height, which carries the exaggeration.</summary>
    float GroundUnitsPerMetre,
    float LightX, float LightY, float LightZ,
    float FadeStart, float FadeEnd,
    /// <summary>
    /// Height in metres over which a wall darkens towards its foot. Zero switches it off.
    /// Appended last on purpose: both devices read these as a flat run of floats, so a field
    /// inserted anywhere else would silently shift every uniform after it.
    /// </summary>
    float BaseShadeMetres = 0f,
    /// <summary>1 by day, 0 at night. Appended last, for the same reason as the field above.</summary>
    float Daylight = 1f);
