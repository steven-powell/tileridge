using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using TileRidge.ModelFiles;
using TileRidge.Scene;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// Posing a skinned model, checked against a rig whose answer can be worked out by hand.
///
/// Two joints, one above the other, and four vertices: two at the foot weighted wholly to the
/// lower joint, two at the top weighted wholly to the upper one. The clip turns the upper joint
/// a quarter turn and leaves the lower one alone. Everything about where those four points end
/// up is arithmetic, so this says whether the matrices are multiplied the right way round -
/// which is the one thing about skinning that is easy to get wrong and impossible to see in a
/// number.
///
/// The specification's sum is Σ Wᵢ · M_{Jᵢ} · B_{Jᵢ}, with M the joint node's global transform
/// and B its inverse bind matrix, for column vectors. These matrices are for row vectors, so the
/// product is written the other way round. Swap it and this goes red.
/// </summary>
public class SkinnedModelTests
{
    // In the file: joint 0 at the origin, joint 1 two above it. Vertices at the foot belong to
    // joint 0, vertices at the top to joint 1.
    private static readonly float[] Positions =
    [
        0, 0, 0,
        1, 0, 0,
        0, 2, 0,
        1, 2, 0,
    ];
    private static readonly ushort[] Faces = [0, 1, 2, 1, 3, 2];
    private static readonly ushort[] Joints = [0,0,0,0,  0,0,0,0,  1,0,0,0,  1,0,0,0];
    private static readonly float[] Weights = [1,0,0,0,  1,0,0,0,  1,0,0,0,  1,0,0,0];

    private static ModelFit Plain => new()
    {
        Scale = 1,
        CentreOnOrigin = false,
        RestOnGround = false,
    };

    private static List<Vector3> Vertices(ModelMesh mesh)
    {
        var all = new List<Vector3>();
        foreach (var part in mesh.Parts)
            for (var i = 0; i + MeshBuilder.Stride <= part.Vertices.Length; i += MeshBuilder.Stride)
                all.Add(new Vector3(part.Vertices[i], part.Vertices[i + 1], part.Vertices[i + 2]));
        return all;
    }

    private static bool Holds(List<Vector3> points, Vector3 wanted, float tolerance = 1e-3f) =>
        points.Any(p => (p - wanted).Length() < tolerance);

    /// <summary>
    /// A quarter turn of the upper joint moves what hangs from it and nothing else.
    ///
    /// In the file, the top outer corner is at (1, 2, 0) and the joint it belongs to is at
    /// (0, 2, 0). Turning that joint a quarter turn about the file's Z takes the corner to
    /// (0, 3, 0): out along X becomes up along Y, about the joint rather than about the origin.
    /// The foot, which belongs to the other joint, must not move at all.
    ///
    /// Read in map axes, where the file's front becomes north and its up becomes up:
    /// (1, 2, 0) reads as (-1, 0, 2), and (0, 3, 0) reads as (0, 0, 3).
    /// </summary>
    [Fact]
    public void TurningAJointMovesWhatHangsFromItAndNothingElse()
    {
        var model = ModelAnimation.Load(new MemoryStream(RiggedGlb()), Plain, poses: 4);

        Assert.Equal(4, model.Poses.Count);
        var rest = Vertices(model.Poses[0]);
        // At rest: the arm is still out along the file's X, which reads as west.
        Assert.True(Holds(rest, new Vector3(-1, 0, 2)), $"rest: {string.Join(" ", rest)}");

        // A quarter of the way through the clip is the quarter turn.
        var turned = Vertices(model.Poses[1]);
        Assert.True(Holds(turned, new Vector3(0, 0, 3)), $"turned: {string.Join(" ", turned)}");

        // And the foot, on the other joint, has not moved in either.
        foreach (var points in new[] { rest, turned })
        {
            Assert.True(Holds(points, new Vector3(0, 0, 0)));
            Assert.True(Holds(points, new Vector3(-1, 0, 0)));
        }
    }

    /// <summary>
    /// The ring closes: a clip baked into N poses wraps, so the pose after the last is the first.
    /// A cycle that did not would hitch once every time round.
    /// </summary>
    [Fact]
    public void TheRingOfPosesWraps()
    {
        var model = ModelAnimation.Load(new MemoryStream(RiggedGlb()), Plain, poses: 8);

        Assert.Equal(model.PoseIndexAt(0), model.PoseIndexAt(model.DurationSeconds));
        Assert.Equal(model.PoseIndexAt(0.1), model.PoseIndexAt(0.1 + model.DurationSeconds * 3));
        // And a time before the start wraps round rather than clamping.
        Assert.Equal(model.PoseIndexAt(model.DurationSeconds * 0.75), model.PoseIndexAt(-model.DurationSeconds * 0.25));
    }

    /// <summary>
    /// Every pose is measured and scaled as one, not each on its own. Assembled independently a
    /// walking figure would be re-measured each pose, so it would pulse in size and slide under
    /// its own feet as the bounding box of its limbs changed.
    /// </summary>
    [Fact]
    public void EveryPoseSharesOneSizeAndOneFooting()
    {
        var model = ModelAnimation.Load(new MemoryStream(RiggedGlb()),
            new ModelFit { HeightMetres = 10 }, poses: 6);

        var heights = model.Poses.Select(p => p.Size.Z).ToList();
        var lowest = model.Poses.Select(p => p.Min.Z).ToList();
        // The tallest pose is the one that sets the height; the others are shorter, and none is
        // re-stretched to fill it.
        Assert.Equal(10, heights.Max(), 2);
        Assert.True(heights.Min() < heights.Max(), "every pose is the same height, so none of them moved");
        // The lowest point across the cycle rests on the ground, and nothing dips below it.
        Assert.Equal(0, lowest.Min(), 3);
        Assert.True(lowest.All(z => z >= -1e-3f), "a pose sinks below the ground");
    }

    [Fact]
    public void AClipCanBeAskedForByName()
    {
        var glb = RiggedGlb(clipName: "Walk");

        var model = ModelAnimation.Load(new MemoryStream(glb), Plain, "Walk", poses: 4);
        Assert.Equal("Walk", model.ClipName);

        // And asking for one that is not there says so, rather than quietly playing another.
        var bad = Assert.Throws<ArgumentException>(
            () => ModelAnimation.Load(new MemoryStream(glb), Plain, "Die", poses: 4));
        Assert.Contains("Walk", bad.Message);
    }

    [Fact]
    public void AModelWithNoSkeletonSaysSoRatherThanDrawingNothing()
    {
        // Triangles, no skin.
        var glb = RiggedGlb(withSkin: false);
        var error = Assert.Throws<InvalidDataException>(
            () => ModelAnimation.Load(new MemoryStream(glb), Plain, poses: 4));
        Assert.Contains("skeleton", error.Message);
    }

    /// <summary>
    /// Weights are meant to sum to one and routinely do not. Left alone, a vertex whose weights
    /// sum to a half ends up halfway between where it should be and the origin, which collapses
    /// a limb towards the middle of the model.
    /// </summary>
    [Fact]
    public void WeightsThatDoNotSumToOneAreNormalised()
    {
        float[] half = [0.5f,0,0,0,  0.5f,0,0,0,  0.25f,0,0,0,  0.25f,0,0,0];
        var model = ModelAnimation.Load(new MemoryStream(RiggedGlb(weights: half)), Plain, poses: 4);

        var rest = Vertices(model.Poses[0]);
        Assert.True(Holds(rest, new Vector3(-1, 0, 2)), $"rest: {string.Join(" ", rest)}");
        Assert.True(Holds(rest, new Vector3(-1, 0, 0)));
    }

    // ---- a glTF binary with two joints and a clip ------------------------------------------

    private static byte[] RiggedGlb(
        string? clipName = null, bool withSkin = true, float[]? weights = null)
    {
        weights ??= Weights;
        var positionBytes = Bytes(Positions);
        var jointBytes = new byte[Joints.Length * 2];
        for (var i = 0; i < Joints.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(jointBytes.AsSpan(i * 2), Joints[i]);
        var weightBytes = Bytes(weights);
        var indexBytes = new byte[Faces.Length * 2];
        for (var i = 0; i < Faces.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(indexBytes.AsSpan(i * 2), Faces[i]);

        // Inverse bind matrices: joint 0 sits at the origin, joint 1 two up, so undoing the bind
        // pose is nothing and a translation of minus two. Column-major, as glTF stores them.
        float[] ibm =
        [
            1,0,0,0,  0,1,0,0,  0,0,1,0,  0,0,0,1,
            1,0,0,0,  0,1,0,0,  0,0,1,0,  0,-2,0,1,
        ];
        var ibmBytes = Bytes(ibm);

        // Four keys through one second: rest, a quarter turn, a half turn, and back to rest, so
        // the clip closes on itself.
        float[] times = [0f, 0.25f, 0.5f, 1.0f];
        var q90 = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2);
        var q180 = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI);
        float[] rotations =
        [
            0, 0, 0, 1,
            q90.X, q90.Y, q90.Z, q90.W,
            q180.X, q180.Y, q180.Z, q180.W,
            0, 0, 0, 1,
        ];
        var timeBytes = Bytes(times);
        var rotationBytes = Bytes(rotations);

        var blobs = new[] { positionBytes, jointBytes, weightBytes, indexBytes, ibmBytes, timeBytes, rotationBytes };
        var offsets = new int[blobs.Length];
        var at = 0;
        for (var i = 0; i < blobs.Length; i++) { offsets[i] = at; at = Align(at + blobs[i].Length); }
        var binary = new byte[at];
        for (var i = 0; i < blobs.Length; i++) blobs[i].CopyTo(binary, offsets[i]);

        string View(int i) =>
            $"{{\"buffer\":0,\"byteOffset\":{offsets[i]},\"byteLength\":{blobs[i].Length}}}";

        var skinBits = withSkin
            ? """
              ,"skins":[{"joints":[1,2],"inverseBindMatrices":4,"skeleton":1}]
              """
            : "";
        var skinOnNode = withSkin ? ",\"skin\":0" : "";
        var jointAttrs = withSkin ? ",\"JOINTS_0\":1,\"WEIGHTS_0\":2" : "";
        var animName = clipName is null ? "" : $"\"name\":\"{clipName}\",";
        var animBits = withSkin
            ? $$"""
                ,"animations":[{ {{animName}}
                  "samplers":[{"input":5,"output":6,"interpolation":"LINEAR"}],
                  "channels":[{"sampler":0,"target":{"node":2,"path":"rotation"} }] }]
                """
            : "";

        var json = $$"""
            {"asset":{"version":"2.0"},
             "buffers":[{"byteLength":{{binary.Length}} }],
             "bufferViews":[{{View(0)}},{{View(1)}},{{View(2)}},{{View(3)}},{{View(4)}},{{View(5)}},{{View(6)}}],
             "accessors":[
               {"bufferView":0,"componentType":5126,"count":4,"type":"VEC3",
                "min":[0,0,0],"max":[1,2,0]},
               {"bufferView":1,"componentType":5123,"count":4,"type":"VEC4"},
               {"bufferView":2,"componentType":5126,"count":4,"type":"VEC4"},
               {"bufferView":3,"componentType":5123,"count":6,"type":"SCALAR"},
               {"bufferView":4,"componentType":5126,"count":2,"type":"MAT4"},
               {"bufferView":5,"componentType":5126,"count":4,"type":"SCALAR","min":[0],"max":[1]},
               {"bufferView":6,"componentType":5126,"count":4,"type":"VEC4"}],
             "materials":[{"pbrMetallicRoughness":{"baseColorFactor":[1,1,1,1]} }],
             "meshes":[{"primitives":[
               {"attributes":{"POSITION":0{{jointAttrs}} },"indices":3,"material":0}]}],
             "nodes":[
               {"mesh":0{{skinOnNode}} },
               {"children":[2]},
               {"translation":[0,2,0]}],
             "scenes":[{"nodes":[0,1]}],"scene":0{{skinBits}}{{animBits}} }
            """;

        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var jsonPadded = new byte[Align(jsonBytes.Length)];
        System.Array.Fill(jsonPadded, (byte)' ');
        jsonBytes.CopyTo(jsonPadded, 0);

        var size = 12 + 8 + jsonPadded.Length + 8 + binary.Length;
        var glb = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0), 0x46546C67);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8), (uint)size);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12), (uint)jsonPadded.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16), 0x4E4F534A);
        jsonPadded.CopyTo(glb, 20);
        var tail = 20 + jsonPadded.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(tail), (uint)binary.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(tail + 4), 0x004E4942);
        binary.CopyTo(glb, tail + 8);
        return glb;

        static int Align(int n) => (n + 3) & ~3;
        static byte[] Bytes(float[] values)
        {
            var b = new byte[values.Length * 4];
            Buffer.BlockCopy(values, 0, b, 0, b.Length);
            return b;
        }
    }
}
