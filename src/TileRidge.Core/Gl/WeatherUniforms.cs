using System.Numerics;

namespace TileRidge.Gl;

/// <summary>
/// Everything one weather pass needs, packed to the 128 bytes every Vulkan implementation
/// guarantees for push constants.
///
/// <para>That budget is why there is no "rain or snow" flag here. Rain is a long thin quad and
/// snow is a short fat one, so the two differ only in <see cref="AlongX"/>'s length against
/// <see cref="HalfWidthNdcX"/> — which the shader can see for itself, and which is also what
/// decides whether a particle drifts as it falls.</para>
///
/// <para>Pixel sizes arrive already in normalised device coordinates, separately for x and y,
/// which is how the aspect ratio is carried without spending a slot on it.</para>
/// </summary>
/// <param name="BoxOriginX">The box's low corner, in the same space the view-projection expects.</param>
/// <param name="BoxSizeX">How far the box spans. Positions wrap inside it.</param>
/// <param name="PhaseX">How far through the box everything has drifted, 0 to 1, wrapped.</param>
/// <param name="AlongX">The direction and length a particle is stretched along, in scene units.</param>
/// <param name="HalfWidthNdcX">Half a particle's width, in NDC x.</param>
/// <param name="HalfWidthNdcY">The same width in NDC y, which carries the aspect ratio.</param>
/// <param name="Brightness">How bright to draw it. Scaled by daylight, or rain glows at night.</param>
/// <param name="Count">How many particles. Zero draws nothing.</param>
public readonly record struct WeatherUniforms(
    Matrix4x4 ViewProjection,
    float BoxOriginX, float BoxOriginY, float BoxOriginZ, float HalfWidthNdcX,
    float BoxSizeX, float BoxSizeY, float BoxSizeZ, float HalfWidthNdcY,
    float PhaseX, float PhaseY, float PhaseZ, float Brightness,
    float AlongX, float AlongY, float AlongZ, float Count);
