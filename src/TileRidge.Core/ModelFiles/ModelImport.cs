using System.Numerics;
using TileRidge.Scene;

namespace TileRidge.ModelFiles;

/// <summary>
/// Reads a model file and makes it the right size, the right way up and the right way round to
/// stand on the map.
///
/// Three things have to happen to a file before it is a thing on a map, and none of them is in
/// the file.
///
/// **Which way is up.** glTF says Y and this engine says Z; OBJ says nothing at all. The
/// conversion is a relabelling, not a rotation of the data, so a model does not end up mirrored.
///
/// **How big it is.** A file's units mean whatever its author meant. The caller says how big the
/// real thing is — <c>HeightMetres</c> for the Great Pyramid is 138.5 — and the model is scaled
/// uniformly to match. Given more than one dimension, the smallest of the scales is used, so the
/// model fits inside all of them rather than bursting out of one.
///
/// **Where its origin is.** A model may be centred on anything. By default it comes out standing
/// on z = 0 with its footprint centred on the origin, which is what an instance's position and
/// yaw then mean.
/// </summary>
public static class ModelImport
{
    /// <summary>The file extensions this will read.</summary>
    public static IReadOnlyList<string> Extensions { get; } = [".glb", ".gltf", ".obj"];

    public static bool CanRead(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Reads a model from disk, following any material or buffer file it names.
    /// </summary>
    public static ModelMesh Load(string path, ModelFit fit)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(fit);
        var folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        using var stream = File.OpenRead(path);
        var extension = Path.GetExtension(path).ToLowerInvariant();

        string? copyright = null;
        var parts = extension switch
        {
            ".glb" or ".gltf" => GltfReader.Read(stream, out copyright,
                uri => File.ReadAllBytes(Beside(folder, uri)), fit.TextureColours),
            ".obj" => ObjReader.Read(stream, name =>
            {
                var beside = Beside(folder, name);
                return File.Exists(beside) ? File.OpenRead(beside) : null;
            }),
            _ => throw new NotSupportedException(
                $"{extension}: models are read from {string.Join(", ", Extensions)}. "
              + "FBX and USDZ are not read — export to glTF binary (.glb) instead, which every "
              + "tool that writes them also writes."),
        };
        return Assemble(parts, fit, Path.GetFileName(path), copyright);
    }

    /// <summary>
    /// Reads a model from a stream. Only formats that hold everything in one file can be read
    /// this way: a .gltf that points at a .bin, or an .obj that points at a .mtl, needs the path.
    /// </summary>
    public static ModelMesh Load(Stream stream, string format, ModelFit fit)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(fit);
        var extension = format.StartsWith('.') ? format.ToLowerInvariant() : "." + format.ToLowerInvariant();
        string? copyright = null;
        var parts = extension switch
        {
            ".glb" or ".gltf" => GltfReader.Read(stream, out copyright, null, fit.TextureColours),
            ".obj" => ObjReader.Read(stream),
            _ => throw new NotSupportedException($"{format}: not one of {string.Join(", ", Extensions)}."),
        };
        return Assemble(parts, fit, null, copyright);
    }

    /// <summary>
    /// Refuses a path that climbs out of the model's own folder.
    ///
    /// A model file names its buffers and materials by relative path, and a model file is
    /// something downloaded from the internet. "../../.." in that name is a file read the person
    /// running this did not ask for.
    /// </summary>
    private static string Beside(string folder, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(folder, relative));
        var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException(
                $"the model points at {relative}, which is outside its own folder.");
        return full;
    }

    /// <summary>
    /// How a model is sized and where it is moved to, worked out once.
    ///
    /// Shared between the poses of an animated model, which is the whole point of it: assembled
    /// independently, each pose would be measured on its own and get its own scale and its own
    /// offset, so a walking figure would pulse in size and slide about under its own feet as the
    /// bounding box of its arms and legs changed from frame to frame.
    /// </summary>
    internal readonly record struct Fitting(float Scale, Vector3 Shift);

    /// <summary>Assembles one pose of an animated model with a size worked out across all of them.</summary>
    internal static ModelMesh AssembleShared(
        IReadOnlyList<GltfReader.RawPart> raw, ModelFit fit, string? name, string? copyright,
        Fitting shared) => Assemble(raw, fit, name, copyright, shared);

    private static ModelMesh Assemble(
        IReadOnlyList<GltfReader.RawPart> raw, ModelFit fit, string? name, string? copyright = null,
        Fitting? shared = null)
    {
        if (raw.Count == 0 || raw.All(p => p.Indices.Count == 0))
            throw new InvalidDataException("the model holds no triangles.");

        var yaw = (float)(fit.YawDegrees * Math.PI / 180);
        var cos = MathF.Cos(yaw);
        var sin = MathF.Sin(yaw);

        // Clockwise about up, the same way the scene shader turns an instance by its yaw, so a
        // model given a yaw on import and one given it at draw time point the same way.
        Vector3 Turn(Vector3 v) =>
            fit.YawDegrees == 0 ? v : new Vector3(v.X * cos + v.Y * sin, -v.X * sin + v.Y * cos, v.Z);

        // Pass one: where everything ends up, so the size is known before anything is written.
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var placed = new List<(Vector3[] P, Vector3[] N, List<uint> I, ShapeColour C, string? M, bool D)>();
        foreach (var part in raw)
        {
            if (part.Indices.Count == 0) continue;
            var positions = new Vector3[part.Positions.Count];
            var normals = new Vector3[part.Positions.Count];
            for (var i = 0; i < positions.Length; i++)
            {
                positions[i] = Turn(Upright(part.Positions[i], fit.Up));
                min = Vector3.Min(min, positions[i]);
                max = Vector3.Max(max, positions[i]);
                normals[i] = i < part.Normals.Count
                    ? Turn(Upright(part.Normals[i], fit.Up)) : Vector3.Zero;
            }
            placed.Add((positions, normals, part.Indices, part.Colour, part.MaterialName, part.DoubleSided));
        }
        if (placed.Count == 0) throw new InvalidDataException("the model holds no triangles.");

        var measured = Measure(min, max, fit);
        var (scale, shift) = shared ?? measured;

        var parts = new List<ModelPart>(placed.Count);
        var finalMin = new Vector3(float.MaxValue);
        var finalMax = new Vector3(float.MinValue);
        foreach (var (positions, normals, indices, colour, material, doubleSided) in placed)
        {
            // A double-sided part is written twice over: once as it is, and once with every
            // triangle wound the other way and its normals turned round. The copy needs its own
            // vertices rather than only its own indices, because a vertex carries the normal and
            // the two sides disagree about which way it points.
            var copies = doubleSided ? 2 : 1;
            var count = positions.Length;
            var vertices = new float[count * copies * MeshBuilder.Stride];
            for (var copy = 0; copy < copies; copy++)
            {
                var facing = copy == 0 ? 1f : -1f;
                for (var i = 0; i < count; i++)
                {
                    var p = (positions[i] + shift) * scale;
                    if (copy == 0)
                    {
                        finalMin = Vector3.Min(finalMin, p);
                        finalMax = Vector3.Max(finalMax, p);
                    }
                    var at = (copy * count + i) * MeshBuilder.Stride;
                    vertices[at] = p.X; vertices[at + 1] = p.Y; vertices[at + 2] = p.Z;
                    var n = normals[i];
                    if (n.LengthSquared() > 1e-20f) n = Vector3.Normalize(n);
                    vertices[at + 3] = n.X * facing;
                    vertices[at + 4] = n.Y * facing;
                    vertices[at + 5] = n.Z * facing;
                    vertices[at + 6] = 0;   // ground: the instance carries it
                }
            }

            var all = new List<uint>(indices.Count * copies);
            all.AddRange(indices);
            if (doubleSided)
            {
                var offset = (uint)count;
                for (var t = 0; t + 2 < indices.Count; t += 3)
                {
                    // Reversed, so the face the first copy turns away is the one this draws.
                    all.Add(indices[t] + offset);
                    all.Add(indices[t + 2] + offset);
                    all.Add(indices[t + 1] + offset);
                }
            }

            // A file without normals is normal: flat ones from the winding, as the renderer's own
            // mesh builder does, rather than a model that comes out unlit.
            FillMissingNormals(vertices, all);
            parts.Add(new ModelPart
            {
                Vertices = vertices,
                Indices = [.. all],
                Colour = colour,
                MaterialName = material,
            });
        }

        return new ModelMesh
        {
            Parts = parts,
            Min = finalMin,
            Max = finalMax,
            Name = name,
            Copyright = copyright,
            AppliedScale = scale,
        };
    }

    /// <summary>Works out the scale and the offset from a bounding box.</summary>
    internal static Fitting Measure(Vector3 min, Vector3 max, ModelFit fit) => new(
        ScaleFor(fit, max - min),
        // The footprint's centre and the lowest point, so the model stands where its instance
        // says it does.
        new Vector3(
            fit.CentreOnOrigin ? -(min.X + max.X) * 0.5f : 0,
            fit.CentreOnOrigin ? -(min.Y + max.Y) * 0.5f : 0,
            fit.RestOnGround ? -min.Z : 0));

    /// <summary>Turns a position the way <see cref="Assemble"/> does, for measuring.</summary>
    internal static Vector3 Place(Vector3 v, ModelFit fit)
    {
        var upright = Upright(v, fit.Up);
        if (fit.YawDegrees == 0) return upright;
        var yaw = (float)(fit.YawDegrees * Math.PI / 180);
        var cos = MathF.Cos(yaw);
        var sin = MathF.Sin(yaw);
        return new Vector3(upright.X * cos + upright.Y * sin, -upright.X * sin + upright.Y * cos, upright.Z);
    }

    private static float ScaleFor(ModelFit fit, Vector3 size)
    {
        if (fit.Scale is { } plain) return (float)plain;
        var scales = new List<double>();
        if (fit.WidthMetres is { } w && size.X > 1e-6f) scales.Add(w / size.X);
        if (fit.DepthMetres is { } d && size.Y > 1e-6f) scales.Add(d / size.Y);
        if (fit.HeightMetres is { } h && size.Z > 1e-6f) scales.Add(h / size.Z);
        // The smallest, so a model given more than one dimension fits inside all of them rather
        // than bursting out of one.
        return scales.Count == 0 ? 1f : (float)scales.Min();
    }

    /// <summary>
    /// Relabels the axes so the file's up becomes this engine's up, and its front becomes north.
    ///
    /// The glTF specification is explicit about which way a model faces: "glTF defines +Y as up;
    /// the front side of a glTF asset faces +Z, and the left side faces +X." The map is +Z up,
    /// +Y north and +X east, and a placement's yaw is measured clockwise from north, so yaw 0
    /// has to leave a model facing north.
    ///
    /// So the asset's front (+Z) becomes north, its up (+Y) becomes up, and its left (+X)
    /// becomes west, which is the left of something facing north. The determinant is +1, so this
    /// is a rotation and not a reflection: a relabelling that mirrored the model would reverse
    /// every triangle's winding and turn it inside out under back-face culling.
    ///
    /// This used to send the front south, which imported every correctly-authored model facing
    /// backwards. Note that glTF 1.0 had -Z forward and plenty of assets still follow it; one
    /// that comes in back to front is authored the old way, and <see cref="ModelFit.YawDegrees"/>
    /// of 180 turns it round.
    /// </summary>
    internal static Vector3 Upright(Vector3 v, ModelAxis up) => up switch
    {
        ModelAxis.YUp => new Vector3(-v.X, v.Z, v.Y),
        _ => v,
    };

    private static void FillMissingNormals(float[] vertices, List<uint> indices)
    {
        var stride = MeshBuilder.Stride;
        for (var i = 0; i + 2 < indices.Count; i += 3)
        {
            var a = (int)indices[i] * stride;
            var b = (int)indices[i + 1] * stride;
            var c = (int)indices[i + 2] * stride;
            if (a + 6 >= vertices.Length || b + 6 >= vertices.Length || c + 6 >= vertices.Length) continue;
            if (HasNormal(vertices, a) && HasNormal(vertices, b) && HasNormal(vertices, c)) continue;

            var pa = new Vector3(vertices[a], vertices[a + 1], vertices[a + 2]);
            var pb = new Vector3(vertices[b], vertices[b + 1], vertices[b + 2]);
            var pc = new Vector3(vertices[c], vertices[c + 1], vertices[c + 2]);
            var n = Vector3.Cross(pb - pa, pc - pa);
            if (n.LengthSquared() < 1e-20f) n = Vector3.UnitZ;
            else n = Vector3.Normalize(n);
            foreach (var at in (int[])[a, b, c])
                if (!HasNormal(vertices, at))
                {
                    vertices[at + 3] = n.X; vertices[at + 4] = n.Y; vertices[at + 5] = n.Z;
                }
        }

        static bool HasNormal(float[] v, int at) =>
            v[at + 3] != 0 || v[at + 4] != 0 || v[at + 5] != 0;
    }
}
