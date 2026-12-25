using System.Numerics;
using System.Text.Json;

namespace TileRidge.ModelFiles;

/// <summary>
/// A model's node hierarchy, its skins and its animation clips, and the machinery to work out
/// where every vertex is at a given moment.
///
/// <para><b>Matrix conventions, which is where this goes wrong.</b> glTF stores a matrix in
/// column-major order and transforms a column vector, <c>v' = M v</c>.
/// <see cref="Matrix4x4"/> is row-major and transforms a row vector, <c>v' = v M</c>, which makes
/// it the transpose. Reading glTF's sixteen floats straight into the constructor therefore gives
/// the right matrix for this library already - but it reverses the order of every product, so
/// glTF's <c>A B v</c> is written here as <c>B * A</c>. Every multiplication below is the other
/// way round from the specification on purpose.</para>
/// </summary>
public sealed class GltfRig
{
    /// <summary>One node's own transform, kept as its parts so an animation can replace any of them.</summary>
    public struct NodeTransform
    {
        public Vector3 Translation;
        public Quaternion Rotation;
        public Vector3 Scale;

        /// <summary>
        /// Scale, then rotate, then translate - glTF's <c>T R S</c>, written backwards because
        /// these matrices multiply the other way round.
        /// </summary>
        public readonly Matrix4x4 ToMatrix() =>
            Matrix4x4.CreateScale(Scale)
            * Matrix4x4.CreateFromQuaternion(Rotation)
            * Matrix4x4.CreateTranslation(Translation);
    }

    /// <summary>What a skin needs to pose its mesh: which nodes are joints, and their bind poses.</summary>
    public sealed class Skin
    {
        public required int[] JointNodes { get; init; }
        public required Matrix4x4[] InverseBind { get; init; }
    }

    /// <summary>One curve: a node, which of its parts to drive, and the keys to drive it with.</summary>
    public sealed class Channel
    {
        public required int Node { get; init; }
        public required string Path { get; init; }          // translation, rotation or scale
        public required float[] Times { get; init; }
        public required float[] Values { get; init; }       // 3 or 4 per key
        public required bool Step { get; init; }
    }

    /// <summary>One clip, as a file names it.</summary>
    public sealed class Clip
    {
        public string? Name { get; init; }
        public required List<Channel> Channels { get; init; }
        public double Duration { get; init; }
    }

    private NodeTransform[] _rest = [];
    private int[] _parent = [];
    private Matrix4x4[] _global = [];
    private NodeTransform[] _posed = [];

    public List<Skin> Skins { get; } = [];
    public List<Clip> Clips { get; } = [];
    public int NodeCount => _rest.Length;

    /// <summary>Reads the hierarchy, the skins and the clips out of a parsed glTF document.</summary>
    public static GltfRig Read(
        JsonElement root,
        IReadOnlyList<JsonElement> nodes,
        Func<int, int, float[]> readFloats)
    {
        var rig = new GltfRig();
        var count = nodes.Count;
        rig._rest = new NodeTransform[count];
        rig._parent = new int[count];
        rig._global = new Matrix4x4[count];
        rig._posed = new NodeTransform[count];
        System.Array.Fill(rig._parent, -1);

        for (var i = 0; i < count; i++)
        {
            var node = nodes[i];
            rig._rest[i] = ReadTransform(node);
            if (!node.TryGetProperty("children", out var children)) continue;
            foreach (var child in children.EnumerateArray())
            {
                var c = child.GetInt32();
                if (c >= 0 && c < count) rig._parent[c] = i;
            }
        }

        foreach (var skin in Array(root, "skins"))
        {
            if (!skin.TryGetProperty("joints", out var joints)) continue;
            var jointNodes = joints.EnumerateArray().Select(j => j.GetInt32()).ToArray();
            var inverseBind = new Matrix4x4[jointNodes.Length];
            if (skin.TryGetProperty("inverseBindMatrices", out var ibm)
                && ibm.ValueKind == JsonValueKind.Number)
            {
                var floats = readFloats(ibm.GetInt32(), 16);
                for (var j = 0; j < jointNodes.Length && (j + 1) * 16 <= floats.Length; j++)
                    inverseBind[j] = FromGltf(floats, j * 16);
            }
            else
            {
                // "If the inverseBindMatrices property is not defined, all inverse bind matrices
                // of the skin are implicitly identity."
                System.Array.Fill(inverseBind, Matrix4x4.Identity);
            }
            rig.Skins.Add(new Skin { JointNodes = jointNodes, InverseBind = inverseBind });
        }

        foreach (var animation in Array(root, "animations"))
        {
            var samplers = animation.TryGetProperty("samplers", out var s)
                ? s.EnumerateArray().ToList() : [];
            var channels = new List<Channel>();
            double duration = 0;

            foreach (var channel in animation.TryGetProperty("channels", out var c)
                         ? c.EnumerateArray() : default)
            {
                if (!channel.TryGetProperty("target", out var target)) continue;
                if (!target.TryGetProperty("path", out var pathValue)) continue;
                var path = pathValue.GetString();
                if (path is not ("translation" or "rotation" or "scale")) continue;   // weights: morphs, not ours
                if (!target.TryGetProperty("node", out var nodeRef)
                    || nodeRef.ValueKind != JsonValueKind.Number) continue;
                if (!channel.TryGetProperty("sampler", out var samplerRef)) continue;
                var si = samplerRef.GetInt32();
                if (si < 0 || si >= samplers.Count) continue;
                var sampler = samplers[si];

                var interpolation = sampler.TryGetProperty("interpolation", out var it)
                    ? it.GetString() : "LINEAR";
                if (interpolation == "CUBICSPLINE")
                    throw new NotSupportedException(
                        "CUBICSPLINE animation is not read. Re-export the clip with linear keys.");

                var times = readFloats(sampler.GetProperty("input").GetInt32(), 1);
                var values = readFloats(sampler.GetProperty("output").GetInt32(),
                                        path == "rotation" ? 4 : 3);
                if (times.Length == 0) continue;
                duration = Math.Max(duration, times[^1]);
                channels.Add(new Channel
                {
                    Node = nodeRef.GetInt32(),
                    Path = path!,
                    Times = times,
                    Values = values,
                    Step = interpolation == "STEP",
                });
            }
            if (channels.Count == 0) continue;
            rig.Clips.Add(new Clip
            {
                Name = animation.TryGetProperty("name", out var n) ? n.GetString() : null,
                Channels = channels,
                Duration = duration,
            });
        }
        return rig;
    }

    /// <summary>
    /// Poses the whole hierarchy at a moment in a clip, and hands back one matrix per joint.
    ///
    /// Every node starts at its resting transform and the clip's channels replace what they
    /// drive, which matters because a channel may target an ancestor of the skeleton rather than
    /// a joint: a walk cycle that moves the whole figure does it that way.
    /// </summary>
    public Matrix4x4[] JointMatrices(Skin skin, Clip? clip, double seconds)
    {
        System.Array.Copy(_rest, _posed, _rest.Length);
        if (clip is not null)
            foreach (var channel in clip.Channels)
            {
                if (channel.Node < 0 || channel.Node >= _posed.Length) continue;
                Apply(ref _posed[channel.Node], channel, seconds);
            }

        // Parents before children. glTF does not require that order in the array, so each node
        // walks up to a root rather than trusting the index.
        for (var i = 0; i < _posed.Length; i++) _global[i] = Global(i);

        var matrices = new Matrix4x4[skin.JointNodes.Length];
        for (var j = 0; j < matrices.Length; j++)
        {
            var node = skin.JointNodes[j];
            var global = node >= 0 && node < _global.Length ? _global[node] : Matrix4x4.Identity;
            // The specification's W * M_j * B_j, with the product reversed for row vectors.
            matrices[j] = skin.InverseBind[j] * global;
        }
        return matrices;
    }

    /// <summary>
    /// Poses the hierarchy and hands back where each joint actually is, rather than the matrix
    /// that skins a vertex to it.
    ///
    /// <see cref="JointMatrices"/> folds in the inverse bind matrix, which is what a vertex
    /// needs and no use at all for reading a skeleton: the translation of one of those is not
    /// the joint's position. Anything that wants to know where a knee is, or which way a thigh
    /// points, wants these.
    /// </summary>
    public Matrix4x4[] JointGlobals(Skin skin, Clip? clip, double seconds)
    {
        System.Array.Copy(_rest, _posed, _rest.Length);
        if (clip is not null)
            foreach (var channel in clip.Channels)
            {
                if (channel.Node < 0 || channel.Node >= _posed.Length) continue;
                Apply(ref _posed[channel.Node], channel, seconds);
            }
        for (var i = 0; i < _posed.Length; i++) _global[i] = Global(i);

        var globals = new Matrix4x4[skin.JointNodes.Length];
        for (var j = 0; j < globals.Length; j++)
        {
            var node = skin.JointNodes[j];
            globals[j] = node >= 0 && node < _global.Length ? _global[node] : Matrix4x4.Identity;
        }
        return globals;
    }

    private Matrix4x4 Global(int node)
    {
        var m = _posed[node].ToMatrix();
        var parent = _parent[node];
        var guard = 0;
        while (parent >= 0 && guard++ < _posed.Length)
        {
            m *= _posed[parent].ToMatrix();
            parent = _parent[parent];
        }
        return m;
    }

    private static void Apply(ref NodeTransform node, Channel channel, double seconds)
    {
        var (a, b, t) = Bracket(channel.Times, seconds);
        if (channel.Step) t = 0;
        switch (channel.Path)
        {
            case "translation":
                node.Translation = Vector3.Lerp(Vec3(channel.Values, a), Vec3(channel.Values, b), t);
                break;
            case "rotation":
                // Slerp, not lerp: halfway between two rotations is a rotation, and the straight
                // line between two unit quaternions is not one. A limb lerped through a wide turn
                // visibly shrinks at the midpoint.
                node.Rotation = Quaternion.Slerp(Quat(channel.Values, a), Quat(channel.Values, b), t);
                break;
            case "scale":
                node.Scale = Vector3.Lerp(Vec3(channel.Values, a), Vec3(channel.Values, b), t);
                break;
        }
    }

    /// <summary>The two keys a moment falls between, and how far between them it is.</summary>
    private static (int A, int B, float T) Bracket(float[] times, double seconds)
    {
        if (times.Length == 1) return (0, 0, 0f);
        if (seconds <= times[0]) return (0, 0, 0f);
        if (seconds >= times[^1]) return (times.Length - 1, times.Length - 1, 0f);

        var lo = 0;
        var hi = times.Length - 1;
        while (hi - lo > 1)
        {
            var mid = (lo + hi) / 2;
            if (times[mid] <= seconds) lo = mid; else hi = mid;
        }
        var span = times[hi] - times[lo];
        return (lo, hi, span > 1e-9f ? (float)((seconds - times[lo]) / span) : 0f);
    }

    private static Vector3 Vec3(float[] v, int i) =>
        i * 3 + 2 < v.Length ? new Vector3(v[i * 3], v[i * 3 + 1], v[i * 3 + 2]) : Vector3.Zero;

    private static Quaternion Quat(float[] v, int i) =>
        i * 4 + 3 < v.Length
            ? Quaternion.Normalize(new Quaternion(v[i * 4], v[i * 4 + 1], v[i * 4 + 2], v[i * 4 + 3]))
            : Quaternion.Identity;

    private static NodeTransform ReadTransform(JsonElement node)
    {
        if (node.TryGetProperty("matrix", out var matrix) && matrix.ValueKind == JsonValueKind.Array)
        {
            var m = matrix.EnumerateArray().Select(v => (float)v.GetDouble()).ToArray();
            if (m.Length >= 16 && Matrix4x4.Decompose(FromGltf(m, 0), out var s, out var r, out var t))
                return new NodeTransform { Translation = t, Rotation = r, Scale = s };
            return new NodeTransform { Translation = Vector3.Zero, Rotation = Quaternion.Identity, Scale = Vector3.One };
        }

        return new NodeTransform
        {
            Translation = Read3(node, "translation", Vector3.Zero),
            Rotation = ReadQuat(node, "rotation"),
            Scale = Read3(node, "scale", Vector3.One),
        };
    }

    private static Vector3 Read3(JsonElement node, string name, Vector3 fallback)
    {
        if (!node.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return fallback;
        var a = v.EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
        return a.Length >= 3 ? new Vector3(a[0], a[1], a[2]) : fallback;
    }

    private static Quaternion ReadQuat(JsonElement node, string name = "rotation")
    {
        if (!node.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array)
            return Quaternion.Identity;
        var a = v.EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
        return a.Length >= 4
            ? Quaternion.Normalize(new Quaternion(a[0], a[1], a[2], a[3]))
            : Quaternion.Identity;
    }

    /// <summary>
    /// glTF's sixteen floats, read straight into a row-vector matrix.
    ///
    /// No transpose: glTF is column-major holding a matrix for column vectors, and this library
    /// is row-major holding one for row vectors, which is its transpose. The two cancel, and the
    /// same sixteen numbers in the same order mean the right thing in both.
    /// </summary>
    private static Matrix4x4 FromGltf(float[] m, int at) => new(
        m[at + 0], m[at + 1], m[at + 2], m[at + 3],
        m[at + 4], m[at + 5], m[at + 6], m[at + 7],
        m[at + 8], m[at + 9], m[at + 10], m[at + 11],
        m[at + 12], m[at + 13], m[at + 14], m[at + 15]);

    private static IReadOnlyList<JsonElement> Array(JsonElement root, string name) =>
        root.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().ToList() : [];
}
