using System.Buffers.Binary;
using System.Text;
using SkiaSharp;
using TileRidge.ModelFiles;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// Taking a model's colours out of its texture.
///
/// The models this exists for are the ones a free library hands out: one material, a white base
/// colour factor, and the paint, the tyres and the glass all in one picture. The renderer samples
/// no texture in its scene pass, so without this they arrive white, and a red car, a blue car and
/// a police car are three identical white cars.
///
/// Checked on a model whose texture is two flat colours and nothing else, so what should come out
/// is not a matter of opinion.
/// </summary>
public class TextureColoursTests
{
    // Two separate triangles. Every corner of the first reads the left half of the texture and
    // every corner of the second reads the right half, so each triangle has exactly one colour
    // and no sampling choice can blur them together.
    private static readonly float[] TwoTriangles =
    [
        0, 0, 0,   1, 0, 0,   0, 0, 1,
        2, 0, 0,   3, 0, 0,   2, 0, 1,
    ];
    private static readonly float[] LeftThenRight =
    [
        0.25f, 0.5f,  0.25f, 0.5f,  0.25f, 0.5f,
        0.75f, 0.5f,  0.75f, 0.5f,  0.75f, 0.5f,
    ];
    private static readonly ushort[] Faces = [0, 1, 2, 3, 4, 5];

    private static byte[] Texture(params SKColor[] columns)
    {
        using var bitmap = new SKBitmap(columns.Length, 1, SKColorType.Rgba8888, SKAlphaType.Opaque);
        for (var x = 0; x < columns.Length; x++) bitmap.SetPixel(x, 0, columns[x]);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static ModelMesh Load(byte[] glb, int colours) =>
        ModelImport.Load(new MemoryStream(glb), ".glb", new ModelFit
        {
            HeightMetres = 1,
            TextureColours = colours,
        });

    private static string Hex(TileRidge.Scene.ShapeColour c) =>
        $"#{(int)Math.Round(c.R * 255):X2}{(int)Math.Round(c.G * 255):X2}{(int)Math.Round(c.B * 255):X2}";

    [Fact]
    public void AModelPaintedByItsTextureArrivesInThoseColours()
    {
        var glb = TexturedGlb(TwoTriangles, LeftThenRight, Faces,
            Texture(SKColors.Red, SKColors.Blue));

        var mesh = Load(glb, colours: 12);

        Assert.Equal(2, mesh.Parts.Count);
        var hexes = mesh.Parts.Select(p => Hex(p.Colour)).OrderBy(h => h).ToArray();
        Assert.Equal(["#0000FF", "#FF0000"], hexes);
        // Every triangle is still there, in one part or the other.
        Assert.Equal(2, mesh.Parts.Sum(p => p.TriangleCount));
    }

    /// <summary>
    /// Without asking, nothing changes: the same file is one part in the material's own colour,
    /// which for these models is the white that made this worth doing.
    /// </summary>
    [Fact]
    public void WithoutAskingTheTextureIsIgnored()
    {
        var glb = TexturedGlb(TwoTriangles, LeftThenRight, Faces,
            Texture(SKColors.Red, SKColors.Blue));

        var mesh = Load(glb, colours: 0);

        Assert.Single(mesh.Parts);
        Assert.Equal("#FFFFFF", Hex(mesh.Parts[0].Colour));
    }

    /// <summary>
    /// A base colour texture is sRGB-encoded by the glTF specification and the renderer draws
    /// what it is handed, so a texel goes through untouched. The factor beside it is linear and
    /// is converted. Getting these the same way round would wash every imported model out or
    /// darken it, and the mistake looks like a lighting problem rather than an import one.
    /// </summary>
    [Fact]
    public void TexelsAreNotPutThroughTheLinearConversion()
    {
        // Mid grey. Read as linear and converted it would come out near #BC; left alone it stays.
        var grey = new SKColor(128, 128, 128);
        var glb = TexturedGlb(TwoTriangles, LeftThenRight, Faces, Texture(grey, SKColors.Red));

        var mesh = Load(glb, colours: 12);

        var greyPart = mesh.Parts.Single(p => p.Colour.R > 0.4f && p.Colour.R < 0.6f
                                           && Math.Abs(p.Colour.R - p.Colour.B) < 0.02f);
        Assert.InRange(greyPart.Colour.R, 0.49f, 0.515f);
        // And the conversion it dodged really would have moved it, so this is not vacuous.
        Assert.True(GltfReader.ToDisplay(0.5f) > 0.7f);
    }

    /// <summary>
    /// Each part carries only the vertices its own triangles use. Sharing the whole array would
    /// multiply a nineteen-thousand-triangle car by twelve, nearly all of it unreferenced.
    /// </summary>
    [Fact]
    public void EachPartCarriesOnlyItsOwnVertices()
    {
        var glb = TexturedGlb(TwoTriangles, LeftThenRight, Faces,
            Texture(SKColors.Red, SKColors.Blue));

        var mesh = Load(glb, colours: 12);

        Assert.All(mesh.Parts, p => Assert.Equal(3, p.VertexCount));
        Assert.Equal(6, mesh.Parts.Sum(p => p.VertexCount));
    }

    /// <summary>
    /// The same file imports the same way twice, parts in the same order and the same colours.
    /// A render check compares a frame against a stored picture, and clustering that started
    /// from a random seed would move a car's colours about between runs.
    /// </summary>
    [Fact]
    public void TheSameFileImportsTheSameWayTwice()
    {
        var glb = TexturedGlb(TwoTriangles, LeftThenRight, Faces,
            Texture(SKColors.Red, SKColors.Blue));

        var first = Load(glb, colours: 12);
        var second = Load(glb, colours: 12);

        Assert.Equal(
            first.Parts.Select(p => Hex(p.Colour)),
            second.Parts.Select(p => Hex(p.Colour)));
    }

    /// <summary>A model with no picture to read is left exactly as it was.</summary>
    [Fact]
    public void AModelWithoutATextureIsUntouched()
    {
        var glb = TexturedGlb(TwoTriangles, LeftThenRight, Faces, image: null);

        var mesh = Load(glb, colours: 12);

        Assert.Single(mesh.Parts);
    }

    /// <summary>
    /// Asking for more colours than the picture holds gives the colours it holds, not empty
    /// parts padding it out to the number asked for.
    /// </summary>
    [Fact]
    public void AskingForMoreColoursThanThereAreGivesWhatThereIs()
    {
        var glb = TexturedGlb(TwoTriangles, LeftThenRight, Faces,
            Texture(SKColors.Red, SKColors.Blue));

        Assert.Equal(2, Load(glb, colours: 64).Parts.Count);
    }

    // ---- a glTF binary with a texture in it ------------------------------------------------

    private static byte[] TexturedGlb(float[] positions, float[] uv, ushort[] indices, byte[]? image)
    {
        var positionBytes = new byte[positions.Length * 4];
        Buffer.BlockCopy(positions, 0, positionBytes, 0, positionBytes.Length);
        var uvBytes = new byte[uv.Length * 4];
        Buffer.BlockCopy(uv, 0, uvBytes, 0, uvBytes.Length);
        var indexBytes = new byte[indices.Length * 2];
        Buffer.BlockCopy(indices, 0, indexBytes, 0, indexBytes.Length);

        var uvAt = Align(positionBytes.Length);
        var indexAt = Align(uvAt + uvBytes.Length);
        var imageAt = Align(indexAt + indexBytes.Length);
        var total = Align(imageAt + (image?.Length ?? 0));

        var binary = new byte[total];
        positionBytes.CopyTo(binary, 0);
        uvBytes.CopyTo(binary, uvAt);
        indexBytes.CopyTo(binary, indexAt);
        image?.CopyTo(binary, imageAt);

        float minX = positions[0], minY = positions[1], minZ = positions[2];
        float maxX = minX, maxY = minY, maxZ = minZ;
        for (var i = 3; i + 2 < positions.Length; i += 3)
        {
            minX = Math.Min(minX, positions[i]); maxX = Math.Max(maxX, positions[i]);
            minY = Math.Min(minY, positions[i + 1]); maxY = Math.Max(maxY, positions[i + 1]);
            minZ = Math.Min(minZ, positions[i + 2]); maxZ = Math.Max(maxZ, positions[i + 2]);
        }

        var textureBits = image is null ? "" : $$"""
            ,"images":[{"bufferView":3,"mimeType":"image/png"}],
             "samplers":[{}],
             "textures":[{"sampler":0,"source":0}]
            """;
        var baseColourTexture = image is null ? "" : ""","baseColorTexture":{"index":0}""";
        var imageView = image is null ? ""
            : $$""",{"buffer":0,"byteOffset":{{imageAt}},"byteLength":{{image.Length}}}""";

        var json = $$"""
            {"asset":{"version":"2.0"},
             "buffers":[{"byteLength":{{binary.Length}}}],
             "bufferViews":[
               {"buffer":0,"byteOffset":0,"byteLength":{{positionBytes.Length}}},
               {"buffer":0,"byteOffset":{{uvAt}},"byteLength":{{uvBytes.Length}}},
               {"buffer":0,"byteOffset":{{indexAt}},"byteLength":{{indexBytes.Length}}}{{imageView}}],
             "accessors":[
               {"bufferView":0,"componentType":5126,"count":{{positions.Length / 3}},"type":"VEC3",
                "min":[{{F(minX)}},{{F(minY)}},{{F(minZ)}}],"max":[{{F(maxX)}},{{F(maxY)}},{{F(maxZ)}}]},
               {"bufferView":1,"componentType":5126,"count":{{uv.Length / 2}},"type":"VEC2"},
               {"bufferView":2,"componentType":5123,"count":{{indices.Length}},"type":"SCALAR"}],
             "materials":[{"pbrMetallicRoughness":{"baseColorFactor":[1,1,1,1]{{baseColourTexture}} } }],
             "meshes":[{"primitives":[
               {"attributes":{"POSITION":0,"TEXCOORD_0":1},"indices":2,"material":0}]}],
             "nodes":[{"mesh":0}],"scenes":[{"nodes":[0]}],"scene":0{{textureBits}}}
            """;

        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var jsonPadded = new byte[Align(jsonBytes.Length)];
        Array.Fill(jsonPadded, (byte)' ');
        jsonBytes.CopyTo(jsonPadded, 0);

        var size = 12 + 8 + jsonPadded.Length + 8 + binary.Length;
        var glb = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0), 0x46546C67);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8), (uint)size);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12), (uint)jsonPadded.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16), 0x4E4F534A);
        jsonPadded.CopyTo(glb, 20);
        var at = 20 + jsonPadded.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(at), (uint)binary.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(at + 4), 0x004E4942);
        binary.CopyTo(glb, at + 8);
        return glb;

        static int Align(int n) => (n + 3) & ~3;
    }

    private static string F(float v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
