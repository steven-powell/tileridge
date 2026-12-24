namespace TileRidge.ModelFiles;

/// <summary>
/// A model with a skeleton, read and posed at import into a ring of ordinary meshes.
///
/// <para>The skinning itself - the joint hierarchy, the inverse bind matrices, the weighted sum
/// over four joints a vertex - is done here on the processor, once, at a fixed number of moments
/// through the clip. What comes out is a set of plain <see cref="ModelMesh"/>, so everything that
/// draws a model draws these: the renderer learns nothing new, the vertex layout does not change,
/// and a walking figure costs the same to draw as a standing one.</para>
///
/// <para>The cost is memory and the fact that the poses are discrete. A figure of a few thousand
/// triangles at twenty-four poses is a few megabytes, and twenty-four poses of a one-second walk
/// is a step every two frames at twenty-four to the second, which no one can see at the size a
/// person is on a map. What it buys is that a thousand people can each be at a different point in
/// their stride for the price of one draw per pose, which is the thing a crowd needs.</para>
///
/// <para>It is not a general animation system. Clips cannot be blended, a pose cannot be built
/// at an arbitrary moment after import, and nothing can be driven by code at run time. For a
/// character standing in front of a camera that would all matter. For people on a map it does
/// not.</para>
/// </summary>
public sealed class AnimatedModel
{
    internal AnimatedModel(IReadOnlyList<ModelMesh> poses, double seconds, string? clip, string? copyright)
    {
        Poses = poses;
        DurationSeconds = seconds;
        ClipName = clip;
        Copyright = copyright;
    }

    /// <summary>
    /// The poses, evenly spaced through the clip and wrapping: the one after the last is the
    /// first again, so the cycle closes without a jump.
    /// </summary>
    public IReadOnlyList<ModelMesh> Poses { get; }

    /// <summary>How long one time through the clip takes.</summary>
    public double DurationSeconds { get; }

    /// <summary>The clip's own name, where the file gave it one.</summary>
    public string? ClipName { get; }

    /// <summary>What the file says about crediting it, if anything.</summary>
    public string? Copyright { get; }

    /// <summary>The size of the thing, across every pose: see <see cref="ModelMesh.Size"/>.</summary>
    public System.Numerics.Vector3 Size => Poses.Count > 0 ? Poses[0].Size : System.Numerics.Vector3.Zero;

    /// <summary>Which pose is showing at a moment, wrapping round the clip.</summary>
    public int PoseIndexAt(double seconds)
    {
        if (Poses.Count == 0) return 0;
        if (DurationSeconds <= 1e-9) return 0;
        var t = seconds % DurationSeconds;
        if (t < 0) t += DurationSeconds;
        var index = (int)(t / DurationSeconds * Poses.Count);
        return index >= Poses.Count ? Poses.Count - 1 : index;
    }

    /// <summary>The mesh showing at a moment.</summary>
    public ModelMesh PoseAt(double seconds) => Poses[PoseIndexAt(seconds)];

    public override string ToString() =>
        $"{ClipName ?? "clip"}: {Poses.Count} poses over {DurationSeconds:F2}s, "
      + $"{(Poses.Count > 0 ? Poses[0].Parts.Sum(p => p.TriangleCount) : 0):N0} triangles each";
}
