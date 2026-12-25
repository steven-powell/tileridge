using System.Numerics;

namespace TileRidge.ModelFiles;

/// <summary>
/// Reads a rigged model and poses it, on the processor, at import.
/// </summary>
public static class ModelAnimation
{
    /// <summary>The most poses one clip may be baked into. Beyond this it is all memory.</summary>
    public const int MaxPoses = 64;

    /// <summary>
    /// Reads a file with a skeleton in it and bakes one of its clips into a ring of meshes.
    /// </summary>
    /// <param name="path">A .glb or .gltf holding a skin and at least one animation.</param>
    /// <param name="fit">How big the thing is and which way is up, as for any model.</param>
    /// <param name="clipName">
    /// Which clip, by the name the file gives it. Null takes the first, which is what a file
    /// with only one has. A name that is not there is an error rather than a silent fallback:
    /// asking for "Walk" and quietly getting "Die" is worse than being told.
    /// </param>
    /// <param name="poses">How many moments through the clip to bake. 24 suits a walk.</param>
    public static AnimatedModel Load(string path, ModelFit fit, string? clipName = null, int poses = 24)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(fit);
        var folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        using var stream = File.OpenRead(path);
        var rigged = GltfReader.ReadRigged(stream, uri => File.ReadAllBytes(Beside(folder, uri)));
        return Bake(rigged, fit, clipName, poses, Path.GetFileName(path));
    }

    /// <summary>The same, from a stream. Only a .glb, which holds everything in one file.</summary>
    public static AnimatedModel Load(Stream stream, ModelFit fit, string? clipName = null, int poses = 24)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(fit);
        return Bake(GltfReader.ReadRigged(stream), fit, clipName, poses, null);
    }

    /// <summary>The names of the clips a file holds, in the order it holds them.</summary>
    public static IReadOnlyList<string> ClipNames(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var stream = File.OpenRead(path);
        var rigged = GltfReader.ReadRigged(stream);
        return [.. rigged.Rig.Clips.Select((c, i) => c.Name ?? $"clip {i}")];
    }

    /// <summary>
    /// Lends a walk to a figure that has no skeleton, and bakes the result like any other clip.
    ///
    /// <para>Most dressed human figures a model library hands out are a single static mesh with
    /// nothing in it to pose. This fits a pair of legs to one by measuring it - where its legs
    /// part, how far apart they stand, which way its toes point - weights its vertices to those
    /// legs and to its own body, and bends them through a walk read from somewhere else. What
    /// comes back is an ordinary <see cref="AnimatedModel"/>, so a crowd of these draws exactly
    /// as a crowd of properly rigged ones does.</para>
    ///
    /// <para>It is a fit, not a rig an artist made. The arms go with the body, because a figure
    /// standing with its arms against its sides offers nothing to tell an arm from a ribcage by,
    /// and an arm picked out by guesswork is a tear across the chest. What the upper body does
    /// instead is rise and fall with the hips and turn against the stride. At the size a person
    /// is on a map that reads as walking; at arm's length it would not.</para>
    /// </summary>
    /// <param name="figure">A static figure, already imported at the size it should be.</param>
    /// <param name="walk">The motion, from <see cref="WalkCycle.FromFile"/>.</param>
    /// <param name="poses">How many moments through the cycle to bake.</param>
    /// <exception cref="InvalidDataException">The mesh is not a standing two-legged figure.</exception>
    public static AnimatedModel Retarget(ModelMesh figure, WalkCycle walk, int poses = 12)
    {
        ArgumentNullException.ThrowIfNull(figure);
        ArgumentNullException.ThrowIfNull(walk);
        if (poses < 1 || poses > MaxPoses)
            throw new ArgumentOutOfRangeException(nameof(poses), poses, $"1 to {MaxPoses}.");
        if (walk.DurationSeconds <= 0)
            throw new ArgumentException("The walk has no duration to bake through.", nameof(walk));

        var measure = HumanoidWalk.Measure(figure);
        var baked = new List<ModelMesh>(poses);
        for (var i = 0; i < poses; i++)
            baked.Add(HumanoidWalk.Pose(figure, measure, walk, walk.DurationSeconds * i / poses));

        // The donor's credit travels with the motion, because the motion is still the donor's
        // work even when none of its geometry is left. The figure's own credit is kept too.
        var credit = string.Join("; ", new[] { figure.Copyright, walk.Copyright }
            .Where(c => !string.IsNullOrWhiteSpace(c)));

        return new AnimatedModel(baked, walk.DurationSeconds, walk.ClipName,
                                 credit.Length > 0 ? credit : null);
    }

    /// <summary>What <see cref="Retarget"/> made of a figure, for a caller that wants to look.</summary>
    public static HumanoidMeasure MeasureFigure(ModelMesh figure)
    {
        ArgumentNullException.ThrowIfNull(figure);
        return HumanoidWalk.Measure(figure);
    }

    private static AnimatedModel Bake(
        GltfReader.Rigged rigged, ModelFit fit, string? clipName, int poses, string? name)
    {
        if (rigged.Skinned.Count == 0)
            throw new InvalidDataException(
                $"{name ?? "the model"} has no skinned mesh: nothing in it is attached to a skeleton. "
              + "Read it with ModelImport.Load instead.");
        if (rigged.Rig.Clips.Count == 0)
            throw new InvalidDataException($"{name ?? "the model"} has a skeleton but no animation.");

        // Blank counts as unasked. A caller passing an empty string through from a setting or a
        // command line means "no preference", not "the clip whose name is nothing".
        if (string.IsNullOrWhiteSpace(clipName)) clipName = null;
        var clip = clipName is null
            ? rigged.Rig.Clips[0]
            : rigged.Rig.Clips.FirstOrDefault(c => string.Equals(c.Name, clipName, StringComparison.OrdinalIgnoreCase))
              ?? throw new ArgumentException(
                  $"no clip called '{clipName}'. This file has: "
                + string.Join(", ", rigged.Rig.Clips.Select((c, i) => c.Name ?? $"clip {i}")),
                  nameof(clipName));

        poses = Math.Clamp(poses, 1, MaxPoses);
        var duration = clip.Duration > 1e-6 ? clip.Duration : 1.0;

        // Pass one: pose every moment and keep the vertices, so the size of the whole cycle is
        // known before any of it is written. A figure measured on one pose and drawn in another
        // steps through the ground on its lowest frame.
        var posed = new List<List<GltfReader.RawPart>>(poses);
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        for (var p = 0; p < poses; p++)
        {
            var at = duration * p / poses;
            var parts = PoseAt(rigged, clip, at, fit.TextureColours);
            foreach (var part in parts)
                foreach (var v in part.Positions)
                {
                    var placed = ModelImport.Place(v, fit);
                    min = Vector3.Min(min, placed);
                    max = Vector3.Max(max, placed);
                }
            posed.Add(parts);
        }
        // Anything in the file that is not skinned - a prop, a base - stands still through all
        // of it, and still has to be measured or it would decide nothing and be clipped.
        foreach (var part in rigged.Static)
            foreach (var v in part.Positions)
            {
                var placed = ModelImport.Place(v, fit);
                min = Vector3.Min(min, placed);
                max = Vector3.Max(max, placed);
            }

        var shared = ModelImport.Measure(min, max, fit);
        var meshes = new List<ModelMesh>(poses);
        for (var p = 0; p < poses; p++)
        {
            var parts = posed[p];
            if (rigged.Static.Count > 0) parts = [.. parts, .. rigged.Static];
            meshes.Add(ModelImport.AssembleShared(parts, fit, name, rigged.Copyright, shared));
        }
        return new AnimatedModel(meshes, duration, clip.Name, rigged.Copyright);
    }

    /// <summary>
    /// Skins every vertex of every skinned primitive at one moment.
    ///
    /// The specification's sum, for each vertex: the weighted sum over its four joints of that
    /// joint's global transform times its inverse bind matrix. Written the other way round here
    /// because these matrices multiply row vectors.
    /// </summary>
    private static List<GltfReader.RawPart> PoseAt(
        GltfReader.Rigged rigged, GltfRig.Clip clip, double seconds, int colours)
    {
        var parts = new List<GltfReader.RawPart>(rigged.Skinned.Count);
        var matricesPerSkin = new Dictionary<int, Matrix4x4[]>();

        foreach (var primitive in rigged.Skinned)
        {
            if (primitive.Skin < 0 || primitive.Skin >= rigged.Rig.Skins.Count) continue;
            if (!matricesPerSkin.TryGetValue(primitive.Skin, out var joints))
                matricesPerSkin[primitive.Skin] = joints =
                    rigged.Rig.JointMatrices(rigged.Rig.Skins[primitive.Skin], clip, seconds);

            var count = primitive.Positions.Count;
            var positions = new List<Vector3>(count);
            var normals = new List<Vector3>(primitive.Normals.Count > 0 ? count : 0);

            for (var i = 0; i < count; i++)
            {
                var skinned = Blend(primitive, joints, i);
                positions.Add(Vector3.Transform(primitive.Positions[i], skinned));
                if (primitive.Normals.Count > i)
                {
                    // The rotation part only: a normal is a direction, so it must not be moved,
                    // and it is renormalised afterwards because a joint may carry a scale.
                    var n = Vector3.TransformNormal(primitive.Normals[i], skinned);
                    normals.Add(n.LengthSquared() > 1e-20f ? Vector3.Normalize(n) : Vector3.UnitZ);
                }
            }

            // The same splitting by texture colour the unskinned path does, and for the same
            // reason: a figure whose clothes and face live in a picture arrives white without it.
            // The clustering reads the picture and the texture coordinates, neither of which the
            // pose changes, so every pose is split the same way into the same parts in the same
            // order - which is what lets one pose be swapped for another.
            List<GltfReader.RawPart>? split = null;
            if (colours >= 2 && primitive.BaseColourImage is { } image && primitive.TexCoords.Count > 0)
                split = TextureColours.Split(
                    positions, normals, primitive.Indices, primitive.TexCoords, image,
                    primitive.Colour, primitive.MaterialName, primitive.DoubleSided, colours);

            if (split is not null) parts.AddRange(split);
            else parts.Add(new GltfReader.RawPart(
                positions, normals, primitive.Indices,
                primitive.Colour, primitive.MaterialName, primitive.DoubleSided));
        }
        return parts;
    }

    private static Matrix4x4 Blend(GltfReader.SkinnedPrimitive primitive, Matrix4x4[] joints, int vertex)
    {
        var at = vertex * 4;
        if (at + 3 >= primitive.Weights.Length) return Matrix4x4.Identity;
        var m = new Matrix4x4();
        var any = false;
        for (var k = 0; k < 4; k++)
        {
            var w = primitive.Weights[at + k];
            if (w <= 0f) continue;
            var j = primitive.Joints[at + k];
            if (j >= joints.Length) continue;
            m += joints[j] * w;
            any = true;
        }
        return any ? m : Matrix4x4.Identity;
    }

    private static string Beside(string folder, string uri)
    {
        var full = Path.GetFullPath(Path.Combine(folder, Uri.UnescapeDataString(uri)));
        if (!full.StartsWith(Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException($"the model points outside its own folder: {uri}");
        return full;
    }
}
