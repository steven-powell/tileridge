using System.Numerics;
using TileRidge.Scene;

namespace TileRidge.ModelFiles;

/// <summary>Which way is up in the file being read.</summary>
public enum ModelAxis
{
    /// <summary>Y, which is what glTF says and what most exporters write.</summary>
    YUp,
    /// <summary>Z, which is what this engine uses and what CAD tools tend to write.</summary>
    ZUp,
}

/// <summary>
/// How big a model should be once it is standing on the map, and which way round.
///
/// Models arrive at whatever size their author worked in. glTF says the unit is the metre but
/// says nothing about the size of the thing itself, and a pyramid exported for a game engine is
/// as likely to be two units tall as a hundred and forty. Nothing in the file can tell you which,
/// so the caller says how big the real thing is and the model is scaled to match.
/// </summary>
public sealed record ModelFit
{
    /// <summary>How tall the real thing is, in metres.</summary>
    public double? HeightMetres { get; init; }

    /// <summary>How far it spans east to west, in metres.</summary>
    public double? WidthMetres { get; init; }

    /// <summary>How far it spans north to south, in metres.</summary>
    public double? DepthMetres { get; init; }

    /// <summary>A plain multiplier, for a file whose units are already known to be metres.</summary>
    public double? Scale { get; init; }

    /// <summary>Turn the model this many degrees clockwise from north as it is read.</summary>
    public double YawDegrees { get; init; }

    /// <summary>Drop it so its lowest point sits at zero, rather than wherever the file put it.</summary>
    public bool RestOnGround { get; init; } = true;

    /// <summary>Move it so its footprint is centred on the origin.</summary>
    public bool CentreOnOrigin { get; init; } = true;

    /// <summary>Which way is up in the file.</summary>
    public ModelAxis Up { get; init; } = ModelAxis.YUp;

    /// <summary>
    /// How many colours to take out of the model's texture, or 0 to ignore its textures.
    ///
    /// The renderer draws a part in one flat colour and samples no texture, so a model whose
    /// paint lives entirely in a picture - which is most of what a library hands out, a single
    /// material with a white base colour and one atlas - arrives white. Set this and every
    /// triangle is sampled at the middle of its texture coordinates and dealt into one part per
    /// colour found, so a red car comes in as red bodywork, black tyres and grey glass.
    ///
    /// About 12 suits a vehicle or a figure. Fewer flattens the thing towards one colour; many
    /// more mostly adds parts that differ by a shade, and each part is a draw. Ignored by a model
    /// whose materials already carry their own colours, which arrive as they are either way.
    /// </summary>
    public int TextureColours { get; init; }

    /// <summary>True when nothing was said about size, so the file's own units are kept.</summary>
    public bool KeepsOwnSize =>
        HeightMetres is null && WidthMetres is null && DepthMetres is null && Scale is null;
}

/// <summary>
/// One run of triangles that share a colour.
///
/// A model is split by material rather than carrying a colour per vertex, which is what lets it
/// go through the renderer that already exists: the scene shader takes its colour from the
/// instance, so a model of five materials is five instances standing in the same place. The cost
/// is that a material's texture is reduced to its base colour — see the note on the type below.
/// </summary>
public sealed class ModelPart
{
    /// <summary>Interleaved position, normal and ground, exactly as <see cref="MeshBuilder"/> writes them.</summary>
    public required float[] Vertices { get; init; }

    public required uint[] Indices { get; init; }

    /// <summary>The material's base colour.</summary>
    public required ShapeColour Colour { get; init; }

    /// <summary>What the file called this material, for the log.</summary>
    public string? MaterialName { get; init; }

    public int TriangleCount => Indices.Length / 3;
    public int VertexCount => Vertices.Length / MeshBuilder.Stride;
}

/// <summary>
/// A model read from a file, in metres, x east, y north, z up, ready to stand on the map.
///
/// **Colours, not textures.** Each material becomes one part with one flat colour, taken from
/// glTF's <c>baseColorFactor</c> or OBJ's <c>Kd</c>. A material's image is not sampled: the scene
/// vertex carries a position, a normal and a ground height and nothing else, so a texture would
/// mean a new vertex attribute and a new pipeline on each of the three backends. At the scale a
/// map draws a building at, flat material colours with the renderer's own lighting read as the
/// shape they are; close up they read as plastic.
/// </summary>
public sealed class ModelMesh
{
    public required IReadOnlyList<ModelPart> Parts { get; init; }

    /// <summary>The corner of its bounding box nearest the origin, in metres.</summary>
    public required Vector3 Min { get; init; }

    /// <summary>The far corner of its bounding box, in metres.</summary>
    public required Vector3 Max { get; init; }

    /// <summary>What the file was called, for the log.</summary>
    public string? Name { get; init; }

    /// <summary>
    /// What the file's own <c>asset.copyright</c> said, if it said anything. The credit line a
    /// model wants shown normally lives there, and it is the only place a licence's terms
    /// travel with the geometry.
    /// </summary>
    public string? Copyright { get; init; }

    /// <summary>What the model was scaled by to reach the size that was asked for.</summary>
    public double AppliedScale { get; init; } = 1;

    public Vector3 Size => Max - Min;
    public int TriangleCount => Parts.Sum(p => p.TriangleCount);
    public int VertexCount => Parts.Sum(p => p.VertexCount);

    public override string ToString() =>
        $"{Name ?? "model"}: {Parts.Count} part(s), {TriangleCount} triangles, "
      + $"{Size.X:F1} x {Size.Y:F1} x {Size.Z:F1} m";
}
