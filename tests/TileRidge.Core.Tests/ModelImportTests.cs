using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using TileRidge.ModelFiles;
using TileRidge.Scene;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// Reading a model file and making it the right size, the right way up and the right way round.
///
/// The files are built here rather than kept as fixtures. A checked-in binary is a thing nobody
/// can read in a diff, and the point of these is to pin what the reader does with a known shape:
/// a square pyramid two units tall, nose up the file's own up-axis.
/// </summary>
public class ModelImportTests
{
    // A pyramid with a 2x2 base and an apex 2 up, in a Y-up file: apex at (0, 2, 0).
    private static readonly float[] PyramidYUp =
    [
        -1, 0, -1,    1, 0, -1,    1, 0, 1,    -1, 0, 1,    0, 2, 0,
    ];

    private static readonly ushort[] PyramidFaces =
    [
        0, 2, 1,  0, 3, 2,          // base
        0, 1, 4,  1, 2, 4,  2, 3, 4,  3, 0, 4,
    ];

    [Fact]
    public void A_model_is_scaled_to_the_size_the_real_thing_is()
    {
        // Nothing in a model file says how big the thing it depicts is. The Great Pyramid is
        // 138.5 m tall today; the file is two units tall and means nothing by it.
        var glb = Glb(PyramidYUp, PyramidFaces, [0.80f, 0.72f, 0.55f, 1f], "sandstone");
        var model = ModelImport.Load(new MemoryStream(glb), "glb",
                                     new ModelFit { HeightMetres = 138.5 });

        Assert.Equal(138.5, model.Size.Z, 2);
        Assert.Equal(138.5, model.Size.X, 2);      // a 2x2x2 pyramid stays square
        Assert.Equal(69.25, model.AppliedScale, 2);
    }

    [Fact]
    public void Up_in_the_file_becomes_up_on_the_map()
    {
        // glTF is Y-up and the map is Z-up. Read without the relabelling, a pyramid lies on its
        // side and nothing about the picture says why.
        var glb = Glb(PyramidYUp, PyramidFaces, [1f, 1f, 1f, 1f], null);
        var model = ModelImport.Load(new MemoryStream(glb), "glb", new ModelFit { Scale = 1 });

        Assert.Equal(2, model.Size.Z, 4);          // the apex is up
        Assert.Equal(2, model.Size.X, 4);
        Assert.Equal(2, model.Size.Y, 4);

        // And it is not mirrored: relabelling axes can quietly flip the handedness.
        var apex = Highest(model);
        Assert.Equal(0, apex.X, 4);
        Assert.Equal(0, apex.Y, 4);
    }

    [Fact]
    public void It_comes_out_standing_on_the_ground_with_its_feet_centred()
    {
        var glb = Glb(Moved(PyramidYUp, 17, 5, -31), PyramidFaces, [1f, 1f, 1f, 1f], null);
        var model = ModelImport.Load(new MemoryStream(glb), "glb", new ModelFit { Scale = 1 });

        // Wherever the file put it, an instance's position is where the model stands.
        Assert.Equal(0, model.Min.Z, 4);
        Assert.Equal(0, (model.Min.X + model.Max.X) / 2, 4);
        Assert.Equal(0, (model.Min.Y + model.Max.Y) / 2, 4);
    }

    [Fact]
    public void Where_the_file_put_it_is_kept_when_asked()
    {
        var glb = Glb(Moved(PyramidYUp, 17, 5, 0), PyramidFaces, [1f, 1f, 1f, 1f], null);
        var model = ModelImport.Load(new MemoryStream(glb), "glb",
            new ModelFit { Scale = 1, RestOnGround = false, CentreOnOrigin = false });

        // Kept, but turned with the model. The file put it 17 to the asset's left, and the
        // asset is relabelled to face north, whose left is west: so it lands 17 west, not east.
        // Height is untouched, because the file's up is the map's up either way.
        Assert.Equal(-17, (model.Min.X + model.Max.X) / 2, 4);
        Assert.Equal(5, model.Min.Z, 4);
    }

    [Fact]
    public void Given_two_dimensions_it_fits_inside_both()
    {
        // 100 m wide would need a scale of 50; 10 m tall needs 5. Taking the larger would leave
        // a model ten times too tall for the box it was asked to fit in.
        var glb = Glb(PyramidYUp, PyramidFaces, [1f, 1f, 1f, 1f], null);
        var model = ModelImport.Load(new MemoryStream(glb), "glb",
            new ModelFit { WidthMetres = 100, HeightMetres = 10 });

        Assert.Equal(5, model.AppliedScale, 4);
        Assert.Equal(10, model.Size.Z, 3);
        Assert.Equal(10, model.Size.X, 3);
    }

    [Fact]
    public void A_material_keeps_its_name_and_is_brought_out_of_linear()
    {
        // glTF says baseColorFactor is linear and this renderer applies no transfer function of
        // its own, so the reader has to do it. Taken raw a mid green reads as almost black.
        var glb = Glb(PyramidYUp, PyramidFaces, [0.80f, 0.72f, 0.55f, 1f], "sandstone");
        var model = ModelImport.Load(new MemoryStream(glb), "glb", new ModelFit { Scale = 1 });

        var part = Assert.Single(model.Parts);
        Assert.Equal("sandstone", part.MaterialName);
        Assert.Equal(0.9063f, part.Colour.R, 3);
        Assert.Equal(0.8650f, part.Colour.G, 3);
        Assert.Equal(0.7674f, part.Colour.B, 3);
        Assert.Equal(1f, part.Colour.A, 3);
    }

    [Fact]
    public void A_double_sided_material_is_given_triangles_facing_both_ways()
    {
        // A palm frond, a blade of grass, a leaf card: one layer of triangles marked
        // doubleSided, meaning it should be seen from either side. This renderer culls back
        // faces, so without a second copy such a part half disappears — which is exactly how a
        // pack's palms came out as bare poles with no fronds on them.
        var oneSided = ModelImport.Load(
            new MemoryStream(Glb(PyramidYUp, PyramidFaces, [1f, 1f, 1f, 1f], "leaf")),
            "glb", new ModelFit { Scale = 1 });
        var bothSides = ModelImport.Load(
            new MemoryStream(Glb(PyramidYUp, PyramidFaces, [1f, 1f, 1f, 1f], "leaf", doubleSided: true)),
            "glb", new ModelFit { Scale = 1 });

        var one = Assert.Single(oneSided.Parts);
        var both = Assert.Single(bothSides.Parts);
        Assert.Equal(one.TriangleCount * 2, both.TriangleCount);
        Assert.Equal(one.VertexCount * 2, both.VertexCount);

        // Same shape, not a bigger one: the copy sits exactly on the original.
        Assert.Equal(oneSided.Min.X, bothSides.Min.X, 4);
        Assert.Equal(oneSided.Max.Z, bothSides.Max.Z, 4);

        // The copy's first triangle is the original's, wound the other way round.
        var n = (uint)one.VertexCount;
        Assert.Equal(one.Indices[0] + n, both.Indices[one.Indices.Length]);
        Assert.Equal(one.Indices[2] + n, both.Indices[one.Indices.Length + 1]);
        Assert.Equal(one.Indices[1] + n, both.Indices[one.Indices.Length + 2]);

        // And its normals point the opposite way, or the back of a frond lights as if it were
        // the front and the two sides read identically.
        for (var i = 0; i < one.VertexCount; i++)
        {
            var at = i * MeshBuilder.Stride;
            var mirrored = (one.VertexCount + i) * MeshBuilder.Stride;
            for (var axis = 3; axis <= 5; axis++)
                Assert.Equal(-one.Vertices[at + axis], both.Vertices[mirrored + axis], 4);
        }
    }

    [Fact]
    public void A_one_sided_material_is_left_exactly_as_it_was()
    {
        // The common case must not pay for the rare one: a solid model is the overwhelming
        // majority of what gets loaded, and doubling it would double the triangles for nothing.
        var model = ModelImport.Load(
            new MemoryStream(Glb(PyramidYUp, PyramidFaces, [1f, 1f, 1f, 1f], "stone")),
            "glb", new ModelFit { Scale = 1 });
        var part = Assert.Single(model.Parts);
        Assert.Equal(PyramidFaces.Length / 3, part.TriangleCount);
    }

    [Theory]
    // The two ends and the join between the linear toe and the curve, which is the one place an
    // off-by-one in the branch would hide.
    [InlineData(0f, 0f)]
    [InlineData(1f, 1f)]
    [InlineData(0.0031308f, 0.040450f)]
    [InlineData(0.002f, 0.025840f)]
    [InlineData(0.162029f, 0.439215f)]
    public void Linear_colour_becomes_the_value_the_renderer_draws(float linear, float display)
    {
        Assert.Equal(display, GltfReader.ToDisplay(linear), 4);
    }

    [Fact]
    public void A_file_with_no_normals_still_comes_out_lit()
    {
        // Plenty of models leave them out. Without this the renderer shades every face by a zero
        // normal, which is a silhouette with no shape inside it.
        var glb = Glb(PyramidYUp, PyramidFaces, [1f, 1f, 1f, 1f], null);
        var model = ModelImport.Load(new MemoryStream(glb), "glb", new ModelFit { Scale = 1 });

        var part = Assert.Single(model.Parts);
        for (var i = 0; i < part.VertexCount; i++)
        {
            var at = i * MeshBuilder.Stride;
            var n = new Vector3(part.Vertices[at + 3], part.Vertices[at + 4], part.Vertices[at + 5]);
            Assert.True(n.LengthSquared() > 0.9f, $"vertex {i} has no normal");
        }
    }

    [Fact]
    public void Compressed_geometry_is_refused_by_name_rather_than_drawn_wrong()
    {
        // Draco rewrites the buffers entirely. Read as if it were not there, the accessors point
        // at compressed bytes and the model comes out as noise.
        var glb = Glb(PyramidYUp, PyramidFaces, [1f, 1f, 1f, 1f], null,
                      required: "KHR_draco_mesh_compression");
        var thrown = Assert.Throws<NotSupportedException>(() =>
            ModelImport.Load(new MemoryStream(glb), "glb", new ModelFit()));

        Assert.Contains("KHR_draco_mesh_compression", thrown.Message);
    }

    [Fact]
    public void A_yaw_on_import_turns_the_model_clockwise_from_north()
    {
        // The same direction the scene shader turns an instance, so a model turned on import and
        // one turned at draw time end up pointing the same way.
        var ridge = new float[] { 0, 0, 0,  0, 0, -10,  1, 1, 0 };   // Y-up: runs north
        var faces = new ushort[] { 0, 1, 2 };
        var glb = Glb(ridge, faces, [1f, 1f, 1f, 1f], null);

        var north = ModelImport.Load(new MemoryStream(glb), "glb",
            new ModelFit { Scale = 1, CentreOnOrigin = false, RestOnGround = false });
        var east = ModelImport.Load(new MemoryStream(glb), "glb",
            new ModelFit { Scale = 1, CentreOnOrigin = false, RestOnGround = false, YawDegrees = 90 });

        // Ten metres north becomes ten metres east.
        Assert.Equal(10, north.Size.Y, 3);
        Assert.Equal(10, east.Size.X, 3);
        Assert.True(east.Size.Y < 2, $"after a quarter turn it still runs {east.Size.Y:F1} m north");
    }

    [Fact]
    public void An_OBJ_is_read_with_the_colours_of_its_material_file()
    {
        var obj = """
            mtllib bricks.mtl
            v -1 0 -1
            v  1 0 -1
            v  1 0  1
            v  0 4  0
            usemtl brick
            f 1 2 3
            f 1 2 4
            """;
        var mtl = """
            newmtl brick
            Kd 0.70 0.30 0.20
            """;
        var model = ModelImport.Load(
            new MemoryStream(Encoding.UTF8.GetBytes(obj)), "obj", new ModelFit { Scale = 1 });
        Assert.Equal(2, model.Parts[0].TriangleCount);

        // Without the material file everything is white, which is the honest default.
        Assert.Equal(1f, model.Parts[0].Colour.R, 3);

        var withMaterials = ObjReader.Read(
            new MemoryStream(Encoding.UTF8.GetBytes(obj)),
            _ => new MemoryStream(Encoding.UTF8.GetBytes(mtl)));
        var part = Assert.Single(withMaterials);
        Assert.Equal(0.70f, part.Colour.R, 3);
        Assert.Equal(0.30f, part.Colour.G, 3);
        Assert.Equal(0.20f, part.Colour.B, 3);
    }

    [Fact]
    public void A_file_that_points_outside_its_own_folder_is_refused()
    {
        // A model is something downloaded from the internet, and the path to its buffer is
        // written in it.
        var folder = Path.Combine(Path.GetTempPath(), "tileridge-model-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var json = Encoding.UTF8.GetBytes("""
                {"asset":{"version":"2.0"},
                 "buffers":[{"uri":"../../secrets.bin","byteLength":4}],
                 "bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":4}],
                 "accessors":[{"bufferView":0,"componentType":5126,"count":1,"type":"SCALAR"}],
                 "meshes":[{"primitives":[{"attributes":{"POSITION":0}}]}],
                 "nodes":[{"mesh":0}],"scenes":[{"nodes":[0]}],"scene":0}
                """);
            var path = Path.Combine(folder, "model.gltf");
            File.WriteAllBytes(path, json);

            Assert.Throws<UnauthorizedAccessException>(
                () => ModelImport.Load(path, new ModelFit()));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // ---- building a glTF binary, so the reader is tested against a real one ----------------

    private static float[] Moved(float[] positions, float x, float y, float z)
    {
        var moved = (float[])positions.Clone();
        for (var i = 0; i + 2 < moved.Length; i += 3)
        {
            moved[i] += x; moved[i + 1] += y; moved[i + 2] += z;
        }
        return moved;
    }

    private static Vector3 Highest(ModelMesh model)
    {
        var best = new Vector3(0, 0, float.MinValue);
        foreach (var part in model.Parts)
            for (var i = 0; i < part.VertexCount; i++)
            {
                var at = i * MeshBuilder.Stride;
                var p = new Vector3(part.Vertices[at], part.Vertices[at + 1], part.Vertices[at + 2]);
                if (p.Z > best.Z) best = p;
            }
        return best;
    }

    /// <summary>
    /// A model arrives facing north, which is what a yaw of zero has to mean.
    ///
    /// The glTF specification settles which end is the front: "glTF defines +Y as up; the front
    /// side of a glTF asset faces +Z, and the left side faces +X." The map is +Z up, +Y north
    /// and +X east, and a placement's yaw is clockwise from north.
    ///
    /// Checked with a wedge that is obviously not symmetrical: a point out along the asset's
    /// front, and a base behind it. The relabelling used to send the front south, so every
    /// correctly-authored car, aeroplane and figure imported back to front, and nothing here
    /// noticed because the only model in the tests was a pyramid, which looks the same whichever
    /// way round it is.
    /// </summary>
    [Fact]
    public void AModelsFrontEndsUpFacingNorth()
    {
        // A nose at +Z (the asset's front), a tail at -Z, and the left wing at +X.
        float[] arrow =
        [
             0, 0,  3,      // nose, out along the front
             0, 0, -1,      // tail
             2, 0, -1,      // the asset's left
            -2, 0, -1,      // and its right
             0, 1, -1,      // and something up, so the height is not zero
        ];
        ushort[] faces = [0, 1, 2, 0, 3, 1, 0, 2, 4, 0, 4, 3];

        var mesh = ModelImport.Load(
            new MemoryStream(Glb(arrow, faces, [1f, 1f, 1f, 1f], null)), ".glb",
            // Left where the file put it, so the test reads the axes and not the centring.
            new ModelFit { Scale = 1, CentreOnOrigin = false, RestOnGround = false });

        var points = Vertices(mesh).ToList();
        var nose = points.MaxBy(p => p.Y);
        var tail = points.MinBy(p => p.Y);

        // North is +Y, so the nose has to be the northernmost point and well clear of the tail.
        Assert.True(nose.Y > tail.Y + 3, $"nose at Y={nose.Y}, tail at Y={tail.Y}");
        Assert.Equal(3f, nose.Y, 3);
        // The asset's up (+Y in the file) became the map's up.
        Assert.Equal(1f, points.Max(p => p.Z), 3);
        // And its left (+X in the file) became west, which is the left of something facing north.
        var left = points.MinBy(p => p.X);
        Assert.Equal(-2f, left.X, 3);
    }

    /// <summary>Every position in the mesh, as the renderer will see it.</summary>
    private static IEnumerable<System.Numerics.Vector3> Vertices(ModelMesh mesh)
    {
        foreach (var part in mesh.Parts)
            for (var i = 0; i + MeshBuilder.Stride <= part.Vertices.Length; i += MeshBuilder.Stride)
                yield return new System.Numerics.Vector3(
                    part.Vertices[i], part.Vertices[i + 1], part.Vertices[i + 2]);
    }

    private static byte[] Glb(
        float[] positions, ushort[] indices, float[] baseColour, string? materialName,
        string? required = null, bool doubleSided = false)
    {
        var positionBytes = new byte[positions.Length * 4];
        Buffer.BlockCopy(positions, 0, positionBytes, 0, positionBytes.Length);
        var indexBytes = new byte[indices.Length * 2];
        Buffer.BlockCopy(indices, 0, indexBytes, 0, indexBytes.Length);
        var indexOffset = (positionBytes.Length + 3) & ~3;

        var binary = new byte[(indexOffset + indexBytes.Length + 3) & ~3];
        positionBytes.CopyTo(binary, 0);
        indexBytes.CopyTo(binary, indexOffset);

        float minX = positions[0], minY = positions[1], minZ = positions[2];
        float maxX = minX, maxY = minY, maxZ = minZ;
        for (var i = 3; i + 2 < positions.Length; i += 3)
        {
            minX = Math.Min(minX, positions[i]); maxX = Math.Max(maxX, positions[i]);
            minY = Math.Min(minY, positions[i + 1]); maxY = Math.Max(maxY, positions[i + 1]);
            minZ = Math.Min(minZ, positions[i + 2]); maxZ = Math.Max(maxZ, positions[i + 2]);
        }

        var colour = string.Join(",", baseColour.Select(c => c.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var name = materialName is null ? "" : $"\"name\":\"{materialName}\",";
        var extensions = required is null ? "" : $"\"extensionsRequired\":[\"{required}\"],";
        var sided = doubleSided ? "\"doubleSided\":true," : "";
        var json = $$"""
            {"asset":{"version":"2.0"},{{extensions}}
             "buffers":[{"byteLength":{{binary.Length}}}],
             "bufferViews":[
               {"buffer":0,"byteOffset":0,"byteLength":{{positionBytes.Length}}},
               {"buffer":0,"byteOffset":{{indexOffset}},"byteLength":{{indexBytes.Length}}}],
             "accessors":[
               {"bufferView":0,"componentType":5126,"count":{{positions.Length / 3}},"type":"VEC3",
                "min":[{{F(minX)}},{{F(minY)}},{{F(minZ)}}],"max":[{{F(maxX)}},{{F(maxY)}},{{F(maxZ)}}]},
               {"bufferView":1,"componentType":5123,"count":{{indices.Length}},"type":"SCALAR"}],
             "materials":[{ {{name}}{{sided}}"pbrMetallicRoughness":{"baseColorFactor":[{{colour}}]} }],
             "meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1,"material":0}]}],
             "nodes":[{"mesh":0}],"scenes":[{"nodes":[0]}],"scene":0}
            """;

        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var jsonPadded = new byte[(jsonBytes.Length + 3) & ~3];
        Array.Fill(jsonPadded, (byte)' ');
        jsonBytes.CopyTo(jsonPadded, 0);

        var total = 12 + 8 + jsonPadded.Length + 8 + binary.Length;
        var glb = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0), 0x46546C67);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8), (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12), (uint)jsonPadded.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16), 0x4E4F534A);
        jsonPadded.CopyTo(glb, 20);
        var at = 20 + jsonPadded.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(at), (uint)binary.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(at + 4), 0x004E4942);
        binary.CopyTo(glb, at + 8);
        return glb;

        static string F(float v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
