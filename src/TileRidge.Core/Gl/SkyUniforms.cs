using System.Numerics;

namespace TileRidge.Gl;

/// <summary>
/// Everything one sky pass needs, inside the 128 bytes every Vulkan implementation guarantees
/// for push constants. Four vec4 is enough, so there is room left for whatever a sky grows next.
///
/// <para>The ray basis arrives already scaled: <see cref="RightX"/> carries
/// <c>tan(fov/2) * aspect</c> and <see cref="UpX"/> carries <c>tan(fov/2)</c>, so the fragment
/// shader is one add and one normalise rather than a trigonometric reconstruction of a camera it
/// cannot see. It is taken from the view matrix the camera already built, not rebuilt from pitch
/// and bearing: bearing turns the view anticlockwise, and a second derivation is a second chance
/// to get that backwards.</para>
/// </summary>
/// <param name="ForwardX">The view ray through the centre of the frame, unit length.</param>
/// <param name="Daylight">0 at night, 1 by day. The same value the ground is lit by.</param>
/// <param name="RightX">Camera right, scaled by <c>tan(fov/2) * aspect</c>.</param>
/// <param name="Haze">How much dust: 1 is clear air, higher is hazier and whiter near the sun.</param>
/// <param name="UpX">Camera up, scaled by <c>tan(fov/2)</c>.</param>
/// <param name="SunDisc">How bright the sun's own disc is. 0 leaves it out.</param>
/// <param name="SunX">Unit vector pointing at the sun, +Z up.</param>
/// <param name="Enabled">1 draws the sky, 0 draws nothing at all.</param>
public readonly record struct SkyUniforms(
    float ForwardX, float ForwardY, float ForwardZ, float Daylight,
    float RightX, float RightY, float RightZ, float Haze,
    float UpX, float UpY, float UpZ, float SunDisc,
    float SunX, float SunY, float SunZ, float Enabled)
{
    public Vector3 Forward => new(ForwardX, ForwardY, ForwardZ);
    public Vector3 Right => new(RightX, RightY, RightZ);
    public Vector3 Up => new(UpX, UpY, UpZ);
    public Vector3 Sun => new(SunX, SunY, SunZ);

    /// <summary>
    /// The world-space ray through a point in normalised device coordinates, which is what the
    /// fragment shader computes per pixel. Here so a test can ask where the horizon falls without
    /// reading pixels back.
    /// </summary>
    public Vector3 RayAt(float ndcX, float ndcY)
        => Vector3.Normalize(Forward + Right * ndcX + Up * ndcY);
}
