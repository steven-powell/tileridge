using System.Numerics;
using System.Runtime.InteropServices;

namespace TileRidge.Gl;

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
    /// <summary>
    /// Opaque unless something says otherwise.
    ///
    /// The parameterless constructor is what makes that true: a struct's fields are zero by
    /// default, so an alpha added without one would have turned every instance in the library
    /// invisible at a stroke - every building, every car, every pin - and done it silently. With
    /// it, <c>new SceneInstance { ... }</c> starts opaque and only a caller that sets
    /// <see cref="Alpha"/> gets anything else. An array of them, which the runtime zeroes
    /// without running any constructor, does not: every element has to be assigned.
    /// </summary>
    public SceneInstance() { }

    public float EastMetres, NorthMetres, UpMetres;
    public float YawRadians;
    public float Scale;
    public float Red, Green, Blue;

    /// <summary>0 invisible, 1 solid.</summary>
    public float Alpha = 1f;
}

/// <summary>A mesh to draw, and the instances of it.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct SceneDrawRecord(
    uint Mesh,
    uint InstanceBuffer,
    int InstanceCount,
    /// <summary>
    /// True when these instances may be see-through, which changes how they are drawn: the
    /// depth buffer is read but not written, so a translucent thing never hides what is behind
    /// it from something drawn later. Everything solid leaves this alone.
    /// </summary>
    bool Translucent = false);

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
    float Daylight = 1f,
    /// <summary>
    /// 1 where these solids may be darkened by a ray-traced shadow, 0 where they may not.
    ///
    /// Buildings, traffic, people and placed models are things in the world and are shaded by
    /// whatever stands over them. Markers are not: they are sized in pixels so they stay legible,
    /// and a pin that goes dark because a tower is between it and the sun reads as a fault rather
    /// than as light. Only the Vulkan backend can trace at all, so elsewhere this is inert.
    ///
    /// Appended last, for the same reason as the two fields above.
    /// </summary>
    float ReceivesShadows = 1f,
    /// <summary>
    /// 1 to colour each building by the style in its vertices, 0 to use the instance colour.
    ///
    /// Appended last, for the same reason as the fields above: both desktop devices read this
    /// struct as a flat run of floats and the browser reads it by index, so a field inserted
    /// anywhere else silently shifts every one after it.
    /// </summary>
    float StyleColouring = 0f,
    /// <summary>
    /// Where the eye is, in the same space as a vertex's world position: map units from the
    /// render origin, which is the point the camera is centred on.
    ///
    /// Needed for reflections, which depend on the angle between the eye and the surface and so
    /// cannot be worked out from the light direction alone. Appended last, for the same reason
    /// as the fields above: both desktop devices read this struct as a flat run of floats and
    /// the browser reads it by index, so a field inserted anywhere else silently shifts every
    /// one after it.
    /// </summary>
    float EyeX = 0f, float EyeY = 0f, float EyeZ = 0f,
    /// <summary>Strength of reflections on glass, 0 to 1. Appended last, as above.</summary>
    float Reflections = 0f,
    /// <summary>
    /// The colour behind the map, which is what a reflection off glass pointed at the sky has
    /// to agree with. Taking it from the engine rather than inventing a blue means bright glass
    /// can never sit under a dark backdrop. Appended last, as above.
    /// </summary>
    float SkyR = 0f, float SkyG = 0f, float SkyB = 0f,
    /// <summary>
    /// 1 where the lamps standing on the map may brighten these solids, 0 where they may not.
    ///
    /// Buildings, traffic, people and placed models are things in the world and a floodlight
    /// falls on them. Pins and the shapes a caller drew are not: they are sized in pixels or
    /// drawn as annotation, and the same reasoning that keeps a pin its own colour after dark
    /// keeps it its own colour inside a beam. The tile pass draws the same line, where Mapsui's
    /// vector layers are composited after the lighting rather than before it.
    ///
    /// Appended last, for the same reason as the fields above.
    /// </summary>
    float LitByLamps = 1f,
    /// <summary>
    /// How far a reflection off glass is the sky's own colour rather than the backdrop-derived
    /// approximation, 0 to 1. 0 keeps exactly what was drawn before a sky existed.
    ///
    /// <para>This is what stops a sunset putting an orange sky behind a tower whose windows
    /// still reflect a blue one. Appended last, as above.</para>
    /// </summary>
    float SkyStrength = 0f,
    /// <summary>How much dust is in that sky, matching the sky pass. Appended last, as above.</summary>
    float SkyHaze = 1f,
    /// <summary>
    /// Where the sun really is, which is not where <c>LightX/Y/Z</c> says it is: the lighting
    /// vector is held above the horizon so that no slope is shaded from underneath, while a sky
    /// needs the true altitude or it has no sunset in it. Appended last, as above.
    /// </summary>
    float SunX = 0f, float SunY = 0f, float SunZ = 1f);
