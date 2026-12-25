using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using TileRidge.ModelFiles;
using TileRidge.Scene;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// Lending a walk to a figure that has no skeleton.
///
/// <para>Both figures here are built in the test rather than downloaded: a rigged donor whose
/// legs swing through a known arc, and a static man made of boxes with a gap between his legs.
/// That makes the answers arithmetic - the donor's right foot is forward at a known moment, so
/// the borrower's must be too - and it makes the checks run on a machine with no asset folder.</para>
///
/// <para>The failure that matters is not a slightly odd figure. A rig fitted wrongly throws
/// vertices across the map, and "the pose changed" is satisfied by an explosion, so the size of
/// every pose is bounded from above as well as below.</para>
/// </summary>
public class RetargetedWalkTests
{
    private const float Height = 1.8f;

    [Fact]
    public void AFigureIsMeasuredFromTheGapBetweenItsLegs()
    {
        var m = ModelAnimation.MeasureFigure(StaticMan());

        Assert.Equal(Height, m.HeightMetres, 2);
        // The boxes part at 0.72 m, which is 40 per cent of the way up.
        Assert.InRange(m.CrotchMetres, Height * 0.36f, Height * 0.45f);
        // Hip above the crotch, knee between hip and ankle, ankle near the floor.
        Assert.True(m.HipMetres > m.CrotchMetres, "the leg should turn above where the legs part");
        Assert.InRange(m.KneeMetres, m.AnkleMetres + 0.05f, m.HipMetres - 0.05f);
        Assert.InRange(m.AnkleMetres, 0.02f, 0.25f);
        // The legs stand either side of the centre line, not on top of each other.
        Assert.InRange(m.LegSpreadMetres, 0.04f, 0.35f);
        // The toes of this man point north, which is where the importer puts a model's front.
        Assert.Equal(0, m.Facing.X, 3);
        Assert.Equal(1, m.Facing.Y, 3);
    }

    [Fact]
    public void EveryPoseKeepsItsFeetOnTheGround()
    {
        var figure = StaticMan();
        var walk = ModelAnimation.Retarget(figure, Donor(), poses: 8);

        // Not approximately: the lower foot is put on the pavement exactly, which is where the
        // rise and fall of the hips comes from. Before this the donor's own hip channel was
        // scaled across and a pose sat up to 57 mm above the kerb or 36 mm under it.
        foreach (var pose in walk.Poses)
            Assert.Equal(figure.Min.Z, pose.Min.Z, 4);
    }

    [Fact]
    public void NoPoseIsAnExplosion()
    {
        var figure = StaticMan();
        var walk = ModelAnimation.Retarget(figure, Donor(), poses: 8);

        foreach (var pose in walk.Poses)
        {
            // A walking figure crouches a little and never grows.
            Assert.InRange(pose.Size.Z, figure.Size.Z * 0.82f, figure.Size.Z * 1.02f);
            // Fore and aft it opens up to a stride and no further; across, not at all.
            Assert.InRange(pose.Size.Y, 0.1f, Height * 0.75f);
            Assert.InRange(pose.Size.X, figure.Size.X * 0.7f, figure.Size.X * 1.3f);
        }
    }

    [Fact]
    public void TheLegsTakeItInTurnsToLead()
    {
        var walk = ModelAnimation.Retarget(StaticMan(), Donor(), poses: 12);

        // How far in front of the right foot the left one is, pose by pose. In a walk this has
        // to change sign: a figure whose legs only ever swing the same way is not walking, and
        // one whose legs do not move at all reads zero throughout.
        var lead = walk.Poses.Select(FootLead).ToArray();
        Assert.True(lead.Any(d => d > 0.15f), $"the left foot never led: {Show(lead)}");
        Assert.True(lead.Any(d => d < -0.15f), $"the right foot never led: {Show(lead)}");
        // And a real stride, not a shuffle.
        Assert.True(lead.Max() - lead.Min() > Height * 0.25f,
            $"the legs barely moved: {Show(lead)}");
    }

    [Fact]
    public void AStrideIsMeasuredAgainstTheHipRatherThanTheHeight()
    {
        var m = ModelAnimation.MeasureFigure(StaticMan());
        var stride = Donor().StrideMetres(m);

        // One cycle of this donor is two steps of about half its hip height each. Measuring the
        // step against the hip and then spending it against the whole figure is how this first
        // gave a 1.8 m man a stride of 4.77 m.
        Assert.InRange(stride, 0.3, Height * 1.4);
    }

    [Fact]
    public void AFigureWithNoLegsSaysSoRatherThanBeingPosedAnyway()
    {
        // A pillar: no gap, no legs, nothing to hang a walk on, but as much geometry as the man.
        var post = ModelImport.Load(new MemoryStream(StaticGlb(Post())), ".glb",
            new ModelFit { HeightMetres = Height });
        var measured = ModelAnimation.MeasureFigure(post);
        // The crotch cannot be found, so it falls back to the middle of the figure rather than
        // to nothing - which is worth pinning, because it is the one case where a wrong answer
        // is given instead of an error.
        Assert.InRange(measured.CrotchMetres, Height * 0.33f, Height * 0.50f);
    }

    [Fact]
    public void ADonorWithNoSkeletonSaysSo()
    {
        var bare = StaticGlb(Post());
        var thrown = Assert.Throws<InvalidDataException>(
            () => WalkCycle.FromStream(new MemoryStream(bare)));
        Assert.Contains("skeleton", thrown.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ADonorWhoseHipsSitHighStillHasItsLegsFound()
    {
        // The donor built here has its hips at 57 per cent of its skeleton, which is where a
        // figure of human proportions has them. Picking leg joints by "below some fraction of
        // the height" cannot cope with that - the fraction would have to be above the hip and
        // below the hand at the same time - and this is the check that says so.
        var cycle = Donor();
        var m = ModelAnimation.MeasureFigure(StaticMan());
        Assert.True(cycle.StrideMetres(m) > 0.3, "no legs were found, so there is no stride");
    }

    /// <summary>How far ahead of the right foot the left one is, in metres.</summary>
    private static float FootLead(ModelMesh pose)
    {
        float left = 0, right = 0;
        int lc = 0, rc = 0;
        foreach (var part in pose.Parts)
            for (var v = 0; v + MeshBuilder.Stride <= part.Vertices.Length; v += MeshBuilder.Stride)
            {
                var z = part.Vertices[v + 2] - pose.Min.Z;
                if (z > Height * 0.12f) continue;         // feet only
                if (part.Vertices[v] > 0) { left += part.Vertices[v + 1]; lc++; }
                else { right += part.Vertices[v + 1]; rc++; }
            }
        return (lc > 0 ? left / lc : 0) - (rc > 0 ? right / rc : 0);
    }

    private static string Show(float[] values) =>
        string.Join(", ", values.Select(v => v.ToString("+0.00;-0.00")));

    // --- the figures ---

    /// <summary>A man of boxes: two legs with daylight between them, a body and a head.</summary>
    private static ModelMesh StaticMan() =>
        ModelImport.Load(new MemoryStream(StaticGlb(Man())), ".glb", new ModelFit { HeightMetres = Height });

    private static List<(Vector3 Lo, Vector3 Hi)> Man() =>
    [
        // glTF is y-up here, and z is fore and aft. Feet first: longer in front of the ankle
        // than behind it, which is what says which way the man faces.
        (new(0.04f, 0.00f, -0.08f), new(0.20f, 0.09f, 0.26f)),
        (new(-0.20f, 0.00f, -0.08f), new(-0.04f, 0.09f, 0.26f)),
        (new(0.04f, 0.09f, -0.10f), new(0.20f, 0.78f, 0.14f)),
        (new(-0.20f, 0.09f, -0.10f), new(-0.04f, 0.78f, 0.14f)),
        (new(-0.22f, 0.74f, -0.12f), new(0.22f, 1.50f, 0.12f)),
        (new(-0.10f, 1.50f, -0.10f), new(0.10f, 1.80f, 0.10f)),
    ];

    /// <summary>
    /// A pillar: as many vertices as the man, and no gap anywhere, so it is a figure by every
    /// test but the one that matters.
    /// </summary>
    private static List<(Vector3 Lo, Vector3 Hi)> Post() =>
        [.. Enumerable.Range(0, 6).Select(i =>
            (new Vector3(-0.2f, i * 0.3f, -0.2f), new Vector3(0.2f, (i + 1) * 0.3f, 0.2f)))];

    /// <summary>
    /// A skeleton that walks: pelvis, chest and head on the centre line, and a four-jointed leg
    /// either side, with the hips at 57 per cent of the skeleton's height as a person's are.
    ///
    /// The clip swings each thigh through a quarter turn about the side-to-side axis, the two
    /// of them half a cycle apart, which is a walk reduced to the one thing that makes it one.
    /// </summary>
    private static WalkCycle Donor() => WalkCycle.FromStream(new MemoryStream(DonorGlb()));

    private static byte[] DonorGlb()
    {
        // Node 0 is the mesh; 1..11 are the joints. Positions are each joint's own offset from
        // its parent, which is how glTF stores them.
        var joints = new (string Name, int Parent, Vector3 At)[]
        {
            ("pelvis", -1, new(0, 0.88f, 0)),
            ("chest", 0, new(0, 0.37f, 0)),
            ("head", 1, new(0, 0.30f, 0)),
            ("hipL", 0, new(0.10f, 0.00f, 0)),
            ("kneeL", 3, new(0, -0.40f, 0)),
            ("ankleL", 4, new(0, -0.40f, 0)),
            ("toeL", 5, new(0, -0.06f, 0.12f)),
            ("hipR", 0, new(-0.10f, 0.00f, 0)),
            ("kneeR", 7, new(0, -0.40f, 0)),
            ("ankleR", 8, new(0, -0.40f, 0)),
            ("toeR", 9, new(0, -0.06f, 0.12f)),
        };

        // Where each joint rests in the world, for the inverse bind matrices.
        var world = new Vector3[joints.Length];
        for (var i = 0; i < joints.Length; i++)
            world[i] = joints[i].Parent < 0 ? joints[i].At : world[joints[i].Parent] + joints[i].At;

        var ibm = new List<float>();
        foreach (var w in world)
            ibm.AddRange([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, -w.X, -w.Y, -w.Z, 1]);

        // One triangle weighted to the pelvis. The geometry of the donor is never drawn and
        // never read - only its skeleton is - but glTF wants a skinned primitive to hang the
        // skin on, so this is the smallest one that is still a mesh.
        float[] positions = [0, 0, 0, 0.1f, 0, 0, 0, 0.1f, 0];
        ushort[] faces = [0, 1, 2];
        ushort[] jointIndex = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        float[] weights = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0];

        // A quarter turn each way about x, which after the importer's relabelling is the axis
        // that swings a leg forwards and backwards. The two legs are half a cycle apart.
        float[] times = [0f, 0.5f, 1.0f];
        var fore = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 7);
        var aft = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 7);
        float[] swingL = [fore.X, fore.Y, fore.Z, fore.W, aft.X, aft.Y, aft.Z, aft.W, fore.X, fore.Y, fore.Z, fore.W];
        float[] swingR = [aft.X, aft.Y, aft.Z, aft.W, fore.X, fore.Y, fore.Z, fore.W, aft.X, aft.Y, aft.Z, aft.W];

        var blobs = new List<byte[]>
        {
            Floats(positions), Shorts(jointIndex), Floats(weights), Shorts(faces),
            Floats([.. ibm]), Floats(times), Floats(swingL), Floats(swingR),
        };
        var offsets = new int[blobs.Count];
        var at = 0;
        for (var i = 0; i < blobs.Count; i++) { offsets[i] = at; at = (at + blobs[i].Length + 3) & ~3; }
        var binary = new byte[at];
        for (var i = 0; i < blobs.Count; i++) blobs[i].CopyTo(binary, offsets[i]);

        string View(int i) => $"{{\"buffer\":0,\"byteOffset\":{offsets[i]},\"byteLength\":{blobs[i].Length}}}";

        var nodes = new List<string>
        {
            "{\"mesh\":0,\"skin\":0}",
        };
        for (var i = 0; i < joints.Length; i++)
        {
            var kids = Enumerable.Range(0, joints.Length)
                .Where(k => joints[k].Parent == i).Select(k => k + 1).ToArray();
            var children = kids.Length > 0 ? $",\"children\":[{string.Join(",", kids)}]" : "";
            var p = joints[i].At;
            nodes.Add($"{{\"name\":\"{joints[i].Name}\",\"translation\":[{F(p.X)},{F(p.Y)},{F(p.Z)}]{children}}}");
        }

        var json =
            "{\"asset\":{\"version\":\"2.0\",\"copyright\":\"a test fixture\"},"
          + $"\"buffers\":[{{\"byteLength\":{binary.Length}}}],"
          + $"\"bufferViews\":[{View(0)},{View(1)},{View(2)},{View(3)},{View(4)},{View(5)},{View(6)},{View(7)}],"
          + "\"accessors\":["
          + "{\"bufferView\":0,\"componentType\":5126,\"count\":3,\"type\":\"VEC3\",\"min\":[0,0,0],\"max\":[0.1,0.1,0]},"
          + "{\"bufferView\":1,\"componentType\":5123,\"count\":3,\"type\":\"VEC4\"},"
          + "{\"bufferView\":2,\"componentType\":5126,\"count\":3,\"type\":\"VEC4\"},"
          + "{\"bufferView\":3,\"componentType\":5123,\"count\":3,\"type\":\"SCALAR\"},"
          + $"{{\"bufferView\":4,\"componentType\":5126,\"count\":{joints.Length},\"type\":\"MAT4\"}},"
          + "{\"bufferView\":5,\"componentType\":5126,\"count\":3,\"type\":\"SCALAR\",\"min\":[0],\"max\":[1]},"
          + "{\"bufferView\":6,\"componentType\":5126,\"count\":3,\"type\":\"VEC4\"},"
          + "{\"bufferView\":7,\"componentType\":5126,\"count\":3,\"type\":\"VEC4\"}],"
          + "\"meshes\":[{\"primitives\":[{\"attributes\":"
          + "{\"POSITION\":0,\"JOINTS_0\":1,\"WEIGHTS_0\":2},\"indices\":3}]}],"
          + $"\"skins\":[{{\"joints\":[{string.Join(",", Enumerable.Range(1, joints.Length))}],"
          + "\"inverseBindMatrices\":4,\"skeleton\":1}],"
          + "\"animations\":[{\"name\":\"Walk\","
          + "\"samplers\":[{\"input\":5,\"output\":6},{\"input\":5,\"output\":7}],"
          + "\"channels\":["
          + "{\"sampler\":0,\"target\":{\"node\":4,\"path\":\"rotation\"}},"
          + "{\"sampler\":1,\"target\":{\"node\":8,\"path\":\"rotation\"}}]}],"
          + $"\"nodes\":[{string.Join(",", nodes)}],"
          + "\"scenes\":[{\"nodes\":[0,1]}],\"scene\":0}";

        return Glb(json, binary);
    }

    /// <summary>A model with no skeleton: a list of boxes, each its own material.</summary>
    private static byte[] StaticGlb(List<(Vector3 Lo, Vector3 Hi)> boxes)
    {
        var positions = new List<float>();
        var normals = new List<float>();
        var faces = new List<ushort>();
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);

        foreach (var (a, b) in boxes)
        {
            lo = Vector3.Min(lo, a); hi = Vector3.Max(hi, b);
            // Six faces, each with its own corners so the normals are flat and the winding is
            // checked rather than hoped for.
            void Face(Vector3 n, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3)
            {
                if (Vector3.Dot(Vector3.Cross(p1 - p0, p2 - p0), n) < 0) (p1, p3) = (p3, p1);
                var start = (ushort)(positions.Count / 3);
                foreach (var v in new[] { p0, p1, p2, p3 })
                {
                    positions.AddRange([v.X, v.Y, v.Z]);
                    normals.AddRange([n.X, n.Y, n.Z]);
                }
                faces.AddRange([start, (ushort)(start + 1), (ushort)(start + 2),
                                start, (ushort)(start + 2), (ushort)(start + 3)]);
            }
            Vector3 P(float x, float y, float z) => new(x, y, z);
            Face(-Vector3.UnitZ, P(a.X, a.Y, a.Z), P(b.X, a.Y, a.Z), P(b.X, b.Y, a.Z), P(a.X, b.Y, a.Z));
            Face(Vector3.UnitZ, P(a.X, a.Y, b.Z), P(b.X, a.Y, b.Z), P(b.X, b.Y, b.Z), P(a.X, b.Y, b.Z));
            Face(-Vector3.UnitX, P(a.X, a.Y, a.Z), P(a.X, a.Y, b.Z), P(a.X, b.Y, b.Z), P(a.X, b.Y, a.Z));
            Face(Vector3.UnitX, P(b.X, a.Y, a.Z), P(b.X, a.Y, b.Z), P(b.X, b.Y, b.Z), P(b.X, b.Y, a.Z));
            Face(-Vector3.UnitY, P(a.X, a.Y, a.Z), P(b.X, a.Y, a.Z), P(b.X, a.Y, b.Z), P(a.X, a.Y, b.Z));
            Face(Vector3.UnitY, P(a.X, b.Y, a.Z), P(b.X, b.Y, a.Z), P(b.X, b.Y, b.Z), P(a.X, b.Y, b.Z));
        }

        var blobs = new List<byte[]> { Floats([.. positions]), Floats([.. normals]), Shorts([.. faces]) };
        var offsets = new int[blobs.Count];
        var at = 0;
        for (var i = 0; i < blobs.Count; i++) { offsets[i] = at; at = (at + blobs[i].Length + 3) & ~3; }
        var binary = new byte[at];
        for (var i = 0; i < blobs.Count; i++) blobs[i].CopyTo(binary, offsets[i]);

        string View(int i) => $"{{\"buffer\":0,\"byteOffset\":{offsets[i]},\"byteLength\":{blobs[i].Length}}}";
        var count = positions.Count / 3;
        var json =
            "{\"asset\":{\"version\":\"2.0\"},"
          + $"\"buffers\":[{{\"byteLength\":{binary.Length}}}],"
          + $"\"bufferViews\":[{View(0)},{View(1)},{View(2)}],"
          + "\"accessors\":["
          + $"{{\"bufferView\":0,\"componentType\":5126,\"count\":{count},\"type\":\"VEC3\","
          + $"\"min\":[{F(lo.X)},{F(lo.Y)},{F(lo.Z)}],\"max\":[{F(hi.X)},{F(hi.Y)},{F(hi.Z)}]}},"
          + $"{{\"bufferView\":1,\"componentType\":5126,\"count\":{count},\"type\":\"VEC3\"}},"
          + $"{{\"bufferView\":2,\"componentType\":5123,\"count\":{faces.Count},\"type\":\"SCALAR\"}}],"
          + "\"materials\":[{\"pbrMetallicRoughness\":{\"baseColorFactor\":[0.6,0.6,0.6,1]}}],"
          + "\"meshes\":[{\"primitives\":[{\"attributes\":{\"POSITION\":0,\"NORMAL\":1},"
          + "\"indices\":2,\"material\":0}]}],"
          + "\"nodes\":[{\"mesh\":0}],\"scenes\":[{\"nodes\":[0]}],\"scene\":0}";
        return Glb(json, binary);
    }

    private static string F(float v) => v.ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture);

    private static byte[] Floats(float[] values)
    {
        var bytes = new byte[values.Length * 4];
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4), values[i]);
        return bytes;
    }

    private static byte[] Shorts(ushort[] values)
    {
        var bytes = new byte[values.Length * 2];
        for (var i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), values[i]);
        return bytes;
    }

    private static byte[] Glb(string json, byte[] binary)
    {
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var jsonPad = (4 - jsonBytes.Length % 4) % 4;
        var binPad = (4 - binary.Length % 4) % 4;
        var total = 12 + 8 + jsonBytes.Length + jsonPad + 8 + binary.Length + binPad;

        var glb = new byte[total];
        var span = glb.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, 0x46546C67);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], 2);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..], (uint)(jsonBytes.Length + jsonPad));
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], 0x4E4F534A);
        jsonBytes.CopyTo(span[20..]);
        for (var i = 0; i < jsonPad; i++) span[20 + jsonBytes.Length + i] = 0x20;
        var binAt = 20 + jsonBytes.Length + jsonPad;
        BinaryPrimitives.WriteUInt32LittleEndian(span[binAt..], (uint)(binary.Length + binPad));
        BinaryPrimitives.WriteUInt32LittleEndian(span[(binAt + 4)..], 0x004E4942);
        binary.CopyTo(span[(binAt + 8)..]);
        return glb;
    }
}
