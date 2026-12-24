namespace TileRidge.Gl;

/// <summary>
/// One <see cref="TileRidge.Scene.MapLight"/> as the shaders take it: three vec4, already in the
/// space the vertex shaders put their world positions in -- map units, measured from the view
/// centre, with z up.
///
/// Everything is resolved on the way in. The shaders do no unit conversion, know nothing about
/// Mercator or exaggeration, and read the same numbers whichever pass they are.
/// </summary>
/// <param name="X">Where it is, in map units from the view centre.</param>
/// <param name="Y">Where it is, in map units from the view centre.</param>
/// <param name="Z">Where it is, in map units above the reference plane.</param>
/// <param name="RangeUnits">How far it reaches, in map units. Beyond this it adds nothing.</param>
/// <param name="DirX">Which way it points, unit length, in map axes.</param>
/// <param name="DirY">Which way it points.</param>
/// <param name="DirZ">Which way it points.</param>
/// <param name="CosOuter">Cosine of the beam's half angle. Outside this it adds nothing.</param>
/// <param name="R">Colour times intensity.</param>
/// <param name="G">Colour times intensity.</param>
/// <param name="B">Colour times intensity.</param>
/// <param name="CosInner">Cosine of the half angle inside which it is at full strength.</param>
public readonly record struct GpuLight(
    float X, float Y, float Z, float RangeUnits,
    float DirX, float DirY, float DirZ, float CosOuter,
    float R, float G, float B, float CosInner)
{
    /// <summary>How many floats one light is, for the backends that pack them by hand.</summary>
    public const int Floats = 12;
}
