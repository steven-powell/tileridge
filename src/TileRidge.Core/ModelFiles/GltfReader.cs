using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using TileRidge.Scene;

namespace TileRidge.ModelFiles;

/// <summary>
/// Reads glTF 2.0, binary (.glb) or JSON (.gltf).
///
/// Written here rather than taken from a library because this assembly is compiled to
/// WebAssembly as well as to the desktop, so it may have no native dependency, and because what
/// is wanted of a model is a narrow slice of the format: triangles, normals and a base colour
/// per material. Animation, skins, cameras, lights, morph targets and the texture images are all
/// read past.
///
/// What it will not do, it says so rather than drawing something wrong:
/// compressed geometry (Draco, meshopt) and sparse accessors are both refused by name.
/// </summary>
public static class GltfReader
{
    private const uint Magic = 0x46546C67;      // "glTF"
    private const uint JsonChunk = 0x4E4F534A;  // "JSON"
    private const uint BinaryChunk = 0x004E4942; // "BIN\0"

    /// <summary>Extensions that change how the geometry itself is stored.</summary>
    private static readonly string[] GeometryExtensions =
        ["KHR_draco_mesh_compression", "EXT_meshopt_compression", "KHR_mesh_quantization"];

    /// <summary>One primitive's triangles, still in the file's own axes and units.</summary>
    /// <param name="DoubleSided">
    /// What the material's <c>doubleSided</c> said. A flat sheet of a thing — a palm frond, a
    /// blade of grass, a leaf card — is modelled as one layer of triangles and marked this way,
    /// meaning it is to be drawn from either side. This renderer culls back faces, so such a
    /// part has to be given triangles facing both ways or it half disappears.
    /// </param>
    public sealed record RawPart(
        List<Vector3> Positions, List<Vector3> Normals, List<uint> Indices,
        ShapeColour Colour, string? MaterialName, bool DoubleSided = false);

    /// <summary>
    /// One primitive of a skinned mesh, kept in bind space.
    ///
    /// Deliberately not transformed by the node it hangs from: "A skinned mesh primitive does not
    /// use the global transform of the node that instantiates the mesh. Instead, the
    /// transformation matrix is computed separately for each vertex." Baking that transform in,
    /// as the unskinned path does, would apply it twice over - once here and again through the
    /// joints, which already carry it.
    /// </summary>
    public sealed record SkinnedPrimitive(
        List<Vector3> Positions, List<Vector3> Normals, List<uint> Indices,
        ushort[] Joints, float[] Weights, int Skin,
        ShapeColour Colour, string? MaterialName, bool DoubleSided,
        List<Vector2> TexCoords, byte[]? BaseColourImage);

    /// <summary>Everything a model with a skeleton in it is made of.</summary>
    public sealed class Rigged
    {
        public required GltfRig Rig { get; init; }
        public required List<SkinnedPrimitive> Skinned { get; init; }
        /// <summary>Parts with no skin, already in world space as the ordinary path reads them.</summary>
        public required List<RawPart> Static { get; init; }
        public string? Copyright { get; init; }
    }

    /// <summary>
    /// Reads every triangle in the file's default scene.
    /// </summary>
    /// <param name="stream">The .glb or .gltf.</param>
    /// <param name="resolveUri">
    /// Opens a buffer the file points at by relative path. Null refuses external buffers, which
    /// is what you want when the only thing you have is the one file.
    /// </param>
    public static IReadOnlyList<RawPart> Read(Stream stream, Func<string, byte[]>? resolveUri = null) =>
        Read(stream, out _, resolveUri);

    /// <summary>
    /// Reads a glTF file and hands back what its <c>asset.copyright</c> says, which is where a
    /// model that wants crediting normally says so. Worth carrying: a map that draws a thousand
    /// of somebody's trees and names nobody is the thing their licence asks you not to do.
    /// </summary>
    public static IReadOnlyList<RawPart> Read(
        Stream stream, out string? copyright, Func<string, byte[]>? resolveUri = null,
        int textureColours = 0)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var bytes = memory.ToArray();

        byte[]? binary = null;
        JsonDocument document;

        if (bytes.Length >= 12 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == Magic)
        {
            var version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
            if (version != 2)
                throw new NotSupportedException($"glTF version {version}: only version 2 is read.");
            (document, binary) = ReadChunks(bytes);
        }
        else
        {
            document = JsonDocument.Parse(bytes);
        }

        using (document)
        {
            var root = document.RootElement;
            Refuse(root);
            copyright = root.TryGetProperty("asset", out var asset)
                     && asset.TryGetProperty("copyright", out var line)
                     && line.ValueKind == JsonValueKind.String
                        ? line.GetString() : null;
            if (string.IsNullOrWhiteSpace(copyright)) copyright = null;
            var buffers = ReadBuffers(root, binary, resolveUri);
            return ReadScene(root, buffers, textureColours, resolveUri);
        }
    }

    private static (JsonDocument Json, byte[]? Binary) ReadChunks(byte[] bytes)
    {
        JsonDocument? json = null;
        byte[]? binary = null;
        var offset = 12;
        while (offset + 8 <= bytes.Length)
        {
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
            var kind = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4));
            offset += 8;
            if (offset + length > bytes.Length)
                throw new InvalidDataException("the file ends in the middle of a chunk.");
            if (kind == JsonChunk) json = JsonDocument.Parse(bytes.AsMemory(offset, length));
            else if (kind == BinaryChunk) binary = bytes.AsSpan(offset, length).ToArray();
            offset += length;
            // Chunks are padded to four bytes.
            offset = (offset + 3) & ~3;
        }
        return json is null
            ? throw new InvalidDataException("the file has no JSON chunk.")
            : (json, binary);
    }

    private static void Refuse(JsonElement root)
    {
        if (!root.TryGetProperty("extensionsRequired", out var required)) return;
        foreach (var extension in required.EnumerateArray())
        {
            var name = extension.GetString();
            if (name is null) continue;
            if (GeometryExtensions.Contains(name))
                throw new NotSupportedException(
                    $"the model needs {name}, which compresses or repacks the geometry. "
                  + "Re-export it without compression, or convert it first.");
        }
    }

    private static List<byte[]> ReadBuffers(JsonElement root, byte[]? binary, Func<string, byte[]>? resolveUri)
    {
        var buffers = new List<byte[]>();
        if (!root.TryGetProperty("buffers", out var array)) return buffers;
        foreach (var buffer in array.EnumerateArray())
        {
            if (!buffer.TryGetProperty("uri", out var uri) || uri.ValueKind != JsonValueKind.String)
            {
                // No uri means the binary chunk of a .glb.
                buffers.Add(binary ?? throw new InvalidDataException(
                    "a buffer has no uri and the file has no binary chunk."));
                continue;
            }
            var text = uri.GetString()!;
            const string marker = "base64,";
            var at = text.IndexOf(marker, StringComparison.Ordinal);
            if (text.StartsWith("data:", StringComparison.Ordinal) && at > 0)
            {
                buffers.Add(Convert.FromBase64String(text[(at + marker.Length)..]));
                continue;
            }
            buffers.Add(resolveUri is not null
                ? resolveUri(Uri.UnescapeDataString(text))
                : throw new NotSupportedException(
                    $"the model keeps its geometry in a separate file ({text}). "
                  + "Use the .glb, which holds everything in one file."));
        }
        return buffers;
    }

    /// <summary>
    /// Reads a file that has a skeleton in it: the hierarchy, the skins, the clips, and the
    /// meshes left in bind space for posing.
    /// </summary>
    public static Rigged ReadRigged(Stream stream, Func<string, byte[]>? resolveUri = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var bytes = memory.ToArray();

        byte[]? binary = null;
        JsonDocument document;
        if (bytes.Length >= 12 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == Magic)
        {
            var version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4));
            if (version != 2)
                throw new NotSupportedException($"glTF version {version}: only version 2 is read.");
            (document, binary) = ReadChunks(bytes);
        }
        else
        {
            document = JsonDocument.Parse(bytes);
        }

        using (document)
        {
            var root = document.RootElement;
            Refuse(root);
            var copyright = root.TryGetProperty("asset", out var asset)
                         && asset.TryGetProperty("copyright", out var line)
                         && line.ValueKind == JsonValueKind.String ? line.GetString() : null;
            var buffers = ReadBuffers(root, binary, resolveUri);
            var nodes = Array(root, "nodes");
            var rig = GltfRig.Read(root, nodes, (accessor, components) =>
                ReadFloats(root, buffers, accessor, components));

            var skinned = new List<SkinnedPrimitive>();
            var statics = ReadScene(root, buffers, textureColours: 0, resolveUri, skinned);
            return new Rigged
            {
                Rig = rig,
                Skinned = skinned,
                Static = statics,
                Copyright = string.IsNullOrWhiteSpace(copyright) ? null : copyright,
            };
        }
    }

    private static List<RawPart> ReadScene(
        JsonElement root, List<byte[]> buffers, int textureColours, Func<string, byte[]>? resolveUri,
        List<SkinnedPrimitive>? skinned = null)
    {
        var parts = new List<RawPart>();
        var nodes = Array(root, "nodes");
        var meshes = Array(root, "meshes");
        var materials = Array(root, "materials");

        // The default scene, or every node if the file names none.
        var roots = new List<int>();
        var scenes = Array(root, "scenes");
        var sceneIndex = root.TryGetProperty("scene", out var s) && s.ValueKind == JsonValueKind.Number
            ? s.GetInt32() : 0;
        if (sceneIndex >= 0 && sceneIndex < scenes.Count
            && scenes[sceneIndex].TryGetProperty("nodes", out var sceneNodes))
            foreach (var n in sceneNodes.EnumerateArray()) roots.Add(n.GetInt32());
        else
            for (var i = 0; i < nodes.Count; i++) roots.Add(i);

        var visited = new HashSet<int>();
        foreach (var index in roots) Walk(index, Matrix4x4.Identity);
        return parts;

        void Walk(int index, Matrix4x4 parent)
        {
            if (index < 0 || index >= nodes.Count) return;
            // A cycle is not legal glTF, but a file is a file.
            if (!visited.Add(index)) return;
            var node = nodes[index];
            var local = LocalTransform(node);
            var world = local * parent;

            if (node.TryGetProperty("mesh", out var meshRef) && meshRef.ValueKind == JsonValueKind.Number)
            {
                var mesh = meshRef.GetInt32();
                var skin = node.TryGetProperty("skin", out var skinRef)
                        && skinRef.ValueKind == JsonValueKind.Number ? skinRef.GetInt32() : -1;
                if (mesh >= 0 && mesh < meshes.Count)
                    ReadMesh(meshes[mesh], world, skin);
            }
            if (node.TryGetProperty("children", out var children))
                foreach (var child in children.EnumerateArray()) Walk(child.GetInt32(), world);
            visited.Remove(index);
        }

        void ReadMesh(JsonElement mesh, Matrix4x4 world, int skin = -1)
        {
            if (!mesh.TryGetProperty("primitives", out var primitives)) return;
            // Normals must be rotated, not translated, and must survive a non-uniform scale.
            Matrix4x4.Invert(world, out var inverse);
            var normalMatrix = Matrix4x4.Transpose(inverse);

            foreach (var primitive in primitives.EnumerateArray())
            {
                // 4 is TRIANGLES. Strips, fans, lines and points are not what a building is.
                var mode = primitive.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.Number
                    ? m.GetInt32() : 4;
                if (mode != 4) continue;
                if (!primitive.TryGetProperty("attributes", out var attributes)) continue;
                if (!attributes.TryGetProperty("POSITION", out var positionRef)) continue;

                var positions = ReadVec3(root, buffers, positionRef.GetInt32());
                if (positions.Count == 0) continue;

                List<Vector3>? normals = null;
                if (attributes.TryGetProperty("NORMAL", out var normalRef))
                    normals = ReadVec3(root, buffers, normalRef.GetInt32());

                var indices = primitive.TryGetProperty("indices", out var indexRef)
                    ? ReadIndices(root, buffers, indexRef.GetInt32())
                    : [.. Enumerable.Range(0, positions.Count).Select(i => (uint)i)];

                for (var i = 0; i < positions.Count; i++)
                    positions[i] = Vector3.Transform(positions[i], world);
                if (normals is not null)
                    for (var i = 0; i < normals.Count; i++)
                    {
                        var n = Vector3.TransformNormal(normals[i], normalMatrix);
                        normals[i] = n.LengthSquared() > 1e-20f ? Vector3.Normalize(n) : Vector3.UnitZ;
                    }

                var (colour, name, doubleSided) = Material(materials, primitive);

                // A skinned primitive is kept exactly as the file holds it. The joints carry the
                // transform that the unskinned path bakes in here, so baking it would apply it
                // twice and send the figure off into the distance.
                if (skin >= 0 && skinned is not null
                    && attributes.TryGetProperty("JOINTS_0", out var jointRef)
                    && attributes.TryGetProperty("WEIGHTS_0", out var weightRef))
                {
                    if (attributes.TryGetProperty("JOINTS_1", out _))
                        throw new NotSupportedException(
                            "JOINTS_1: this reads four joints a vertex, not eight.");

                    var bind = ReadVec3(root, buffers, positionRef.GetInt32());
                    var bindNormals = attributes.TryGetProperty("NORMAL", out var nr)
                        ? ReadVec3(root, buffers, nr.GetInt32()) : [];
                    var jointFloats = ReadFloats(root, buffers, jointRef.GetInt32(), 4);
                    var weightFloats = ReadFloats(root, buffers, weightRef.GetInt32(), 4);
                    var jointIndices = new ushort[jointFloats.Length];
                    for (var i = 0; i < jointFloats.Length; i++)
                        jointIndices[i] = (ushort)Math.Clamp((int)jointFloats[i], 0, ushort.MaxValue);

                    // Weights are meant to sum to one and routinely do not, by enough to shrink a
                    // limb visibly. Normalised here, once, rather than every pose.
                    for (var v = 0; v + 3 < weightFloats.Length; v += 4)
                    {
                        var sum = weightFloats[v] + weightFloats[v + 1]
                                + weightFloats[v + 2] + weightFloats[v + 3];
                        if (sum > 1e-6f)
                            for (var k = 0; k < 4; k++) weightFloats[v + k] /= sum;
                        else
                            weightFloats[v] = 1f;      // a vertex nothing claims follows its first joint
                    }

                    var uv = new List<Vector2>();
                    byte[]? image = null;
                    var set = BaseColourTexCoordSet(materials, primitive);
                    if (set >= 0 && attributes.TryGetProperty($"TEXCOORD_{set}", out var uvRef))
                    {
                        var flat = ReadFloats(root, buffers, uvRef.GetInt32(), 2);
                        for (var i = 0; i + 1 < flat.Length; i += 2) uv.Add(new Vector2(flat[i], flat[i + 1]));
                        image = BaseColourImage(root, buffers, resolveUri, materials, primitive);
                    }

                    skinned.Add(new SkinnedPrimitive(
                        bind, bindNormals, indices, jointIndices, weightFloats, skin,
                        colour, name, doubleSided, uv, image));
                    continue;
                }

                // Most models that matter here are one material with a white factor and all
                // their colour in a picture, which arrives as a white model. Asked to, read the
                // picture and deal the triangles out by what it paints on them.
                if (textureColours >= 2)
                {
                    var split = SplitByTexture(
                        root, buffers, resolveUri, materials, primitive, attributes,
                        positions, normals ?? [], indices, colour, name, doubleSided, textureColours);
                    if (split is not null) { parts.AddRange(split); continue; }
                }

                parts.Add(new RawPart(positions, normals ?? [], indices, colour, name, doubleSided));
            }
        }
    }

    /// <summary>
    /// Finds a primitive's base colour picture and its texture coordinates, and splits the
    /// triangles by what the picture paints. Null whenever any part of that is missing.
    /// </summary>
    private static List<RawPart>? SplitByTexture(
        JsonElement root, List<byte[]> buffers, Func<string, byte[]>? resolveUri,
        IReadOnlyList<JsonElement> materials, JsonElement primitive, JsonElement attributes,
        List<Vector3> positions, List<Vector3> normals, List<uint> indices,
        ShapeColour factor, string? name, bool doubleSided, int colours)
    {
        if (!primitive.TryGetProperty("material", out var reference)
            || reference.ValueKind != JsonValueKind.Number) return null;
        var materialIndex = reference.GetInt32();
        if (materialIndex < 0 || materialIndex >= materials.Count) return null;
        if (!materials[materialIndex].TryGetProperty("pbrMetallicRoughness", out var pbr)) return null;
        if (!pbr.TryGetProperty("baseColorTexture", out var baseColour)) return null;
        if (!baseColour.TryGetProperty("index", out var textureRef)
            || textureRef.ValueKind != JsonValueKind.Number) return null;

        // Which of the model's sets of texture coordinates this material reads. Almost always
        // the first, but a model with a second set and a material pointing at it would otherwise
        // be sampled through coordinates meant for something else.
        var set = baseColour.TryGetProperty("texCoord", out var which)
               && which.ValueKind == JsonValueKind.Number ? which.GetInt32() : 0;
        if (!attributes.TryGetProperty($"TEXCOORD_{set}", out var uvRef)) return null;

        var textures = Array(root, "textures");
        var index = textureRef.GetInt32();
        if (index < 0 || index >= textures.Count) return null;
        if (!textures[index].TryGetProperty("source", out var sourceRef)
            || sourceRef.ValueKind != JsonValueKind.Number) return null;

        var bytes = ImageBytes(root, buffers, resolveUri, sourceRef.GetInt32());
        if (bytes is null) return null;

        var uvFloats = ReadFloats(root, buffers, uvRef.GetInt32(), components: 2);
        var uv = new List<Vector2>(uvFloats.Length / 2);
        for (var i = 0; i + 1 < uvFloats.Length; i += 2) uv.Add(new Vector2(uvFloats[i], uvFloats[i + 1]));

        return TextureColours.Split(
            positions, normals, indices, uv, bytes, factor, name, doubleSided, colours);
    }

    /// <summary>
    /// Which set of texture coordinates a material's base colour picture reads, or -1 if it has
    /// no picture. Almost always the first, but a model with two sets and a material pointing at
    /// the second would otherwise be sampled through coordinates meant for something else.
    /// </summary>
    private static int BaseColourTexCoordSet(IReadOnlyList<JsonElement> materials, JsonElement primitive)
    {
        if (!primitive.TryGetProperty("material", out var reference)
            || reference.ValueKind != JsonValueKind.Number) return -1;
        var index = reference.GetInt32();
        if (index < 0 || index >= materials.Count) return -1;
        if (!materials[index].TryGetProperty("pbrMetallicRoughness", out var pbr)) return -1;
        if (!pbr.TryGetProperty("baseColorTexture", out var baseColour)) return -1;
        return baseColour.TryGetProperty("texCoord", out var which)
            && which.ValueKind == JsonValueKind.Number ? which.GetInt32() : 0;
    }

    /// <summary>The bytes of a material's base colour picture, or null.</summary>
    private static byte[]? BaseColourImage(
        JsonElement root, List<byte[]> buffers, Func<string, byte[]>? resolveUri,
        IReadOnlyList<JsonElement> materials, JsonElement primitive)
    {
        if (!primitive.TryGetProperty("material", out var reference)
            || reference.ValueKind != JsonValueKind.Number) return null;
        var index = reference.GetInt32();
        if (index < 0 || index >= materials.Count) return null;
        if (!materials[index].TryGetProperty("pbrMetallicRoughness", out var pbr)) return null;
        if (!pbr.TryGetProperty("baseColorTexture", out var baseColour)) return null;
        if (!baseColour.TryGetProperty("index", out var textureRef)
            || textureRef.ValueKind != JsonValueKind.Number) return null;
        var textures = Array(root, "textures");
        var t = textureRef.GetInt32();
        if (t < 0 || t >= textures.Count) return null;
        if (!textures[t].TryGetProperty("source", out var sourceRef)
            || sourceRef.ValueKind != JsonValueKind.Number) return null;
        return ImageBytes(root, buffers, resolveUri, sourceRef.GetInt32());
    }

    /// <summary>The bytes of one of the file's images, from the binary chunk or from beside it.</summary>
    private static byte[]? ImageBytes(
        JsonElement root, List<byte[]> buffers, Func<string, byte[]>? resolveUri, int imageIndex)
    {
        var images = Array(root, "images");
        if (imageIndex < 0 || imageIndex >= images.Count) return null;
        var image = images[imageIndex];

        if (image.TryGetProperty("bufferView", out var viewRef) && viewRef.ValueKind == JsonValueKind.Number)
        {
            var views = Array(root, "bufferViews");
            var v = viewRef.GetInt32();
            if (v < 0 || v >= views.Count) return null;
            var view = views[v];
            var buffer = view.TryGetProperty("buffer", out var b) ? b.GetInt32() : 0;
            if (buffer < 0 || buffer >= buffers.Count) return null;
            var start = Offset(view, "byteOffset");
            var length = view.GetProperty("byteLength").GetInt32();
            var source = buffers[buffer];
            if (start < 0 || length < 0 || start + length > source.Length) return null;
            return source.AsSpan(start, length).ToArray();
        }

        if (image.TryGetProperty("uri", out var uriRef) && uriRef.ValueKind == JsonValueKind.String)
        {
            var uri = uriRef.GetString();
            if (string.IsNullOrEmpty(uri)) return null;
            const string dataPrefix = "data:";
            if (uri.StartsWith(dataPrefix, StringComparison.Ordinal))
            {
                var comma = uri.IndexOf(',');
                if (comma < 0 || !uri.AsSpan(0, comma).Contains("base64", StringComparison.Ordinal)) return null;
                try { return Convert.FromBase64String(uri[(comma + 1)..]); }
                catch (FormatException) { return null; }
            }
            if (resolveUri is null) return null;
            try { return resolveUri(Uri.UnescapeDataString(uri)); }
            catch (Exception) { return null; }     // a missing picture is not a failure to import
        }
        return null;
    }

    private static (ShapeColour Colour, string? Name, bool DoubleSided) Material(
        IReadOnlyList<JsonElement> materials, JsonElement primitive)
    {
        if (!primitive.TryGetProperty("material", out var reference)
            || reference.ValueKind != JsonValueKind.Number) return (Default, null, false);
        var index = reference.GetInt32();
        if (index < 0 || index >= materials.Count) return (Default, null, false);
        var material = materials[index];
        var name = material.TryGetProperty("name", out var n) ? n.GetString() : null;
        var doubleSided = material.TryGetProperty("doubleSided", out var both)
                       && both.ValueKind == JsonValueKind.True;

        if (material.TryGetProperty("pbrMetallicRoughness", out var pbr)
            && pbr.TryGetProperty("baseColorFactor", out var factor)
            && factor.ValueKind == JsonValueKind.Array)
        {
            var values = factor.EnumerateArray().Select(v => (float)v.GetDouble()).ToArray();
            if (values.Length >= 3)
                return (new ShapeColour(ToDisplay(values[0]), ToDisplay(values[1]), ToDisplay(values[2]),
                                        values.Length > 3 ? values[3] : 1f), name, doubleSided);
        }
        return (Default, name, doubleSided);
    }

    /// <summary>
    /// Turns one of glTF's linear colour components into the sRGB-ish value this renderer draws.
    ///
    /// glTF states that <c>baseColorFactor</c> is linear, while nothing in this engine's
    /// pipeline applies a transfer function: a colour handed to the scene shader is used as it
    /// is, and the framebuffer is not sRGB. Passing the linear number straight through therefore
    /// draws every imported model far too dark — a mid green of 0.162 arrives as 0.162 rather
    /// than the 0.44 it stands for, which is why untouched foliage reads as almost black.
    /// </summary>
    public static float ToDisplay(float linear) =>
        linear <= 0.0031308f
            ? 12.92f * linear
            : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;

    /// <summary>glTF's own default when a primitive names no material: white.</summary>
    private static ShapeColour Default => new(1f, 1f, 1f);

    private static IReadOnlyList<JsonElement> Array(JsonElement root, string name) =>
        root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().ToArray() : [];

    private static Matrix4x4 LocalTransform(JsonElement node)
    {
        if (node.TryGetProperty("matrix", out var matrix) && matrix.ValueKind == JsonValueKind.Array)
        {
            var m = matrix.EnumerateArray().Select(v => (float)v.GetDouble()).ToArray();
            if (m.Length == 16)
                // glTF writes column-major; System.Numerics is row-major, so it transposes.
                return new Matrix4x4(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7],
                                     m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
        }

        var scale = Vector3.One;
        if (node.TryGetProperty("scale", out var s) && s.ValueKind == JsonValueKind.Array)
        {
            var v = s.EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
            if (v.Length == 3) scale = new Vector3(v[0], v[1], v[2]);
        }
        var rotation = Quaternion.Identity;
        if (node.TryGetProperty("rotation", out var r) && r.ValueKind == JsonValueKind.Array)
        {
            var v = r.EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
            if (v.Length == 4) rotation = new Quaternion(v[0], v[1], v[2], v[3]);
        }
        var translation = Vector3.Zero;
        if (node.TryGetProperty("translation", out var t) && t.ValueKind == JsonValueKind.Array)
        {
            var v = t.EnumerateArray().Select(x => (float)x.GetDouble()).ToArray();
            if (v.Length == 3) translation = new Vector3(v[0], v[1], v[2]);
        }
        return Matrix4x4.CreateScale(scale)
             * Matrix4x4.CreateFromQuaternion(rotation)
             * Matrix4x4.CreateTranslation(translation);
    }

    // ---- accessors ---------------------------------------------------------------------

    private static List<Vector3> ReadVec3(JsonElement root, List<byte[]> buffers, int accessorIndex)
    {
        var values = ReadFloats(root, buffers, accessorIndex, components: 3);
        var list = new List<Vector3>(values.Length / 3);
        for (var i = 0; i + 2 < values.Length; i += 3)
            list.Add(new Vector3(values[i], values[i + 1], values[i + 2]));
        return list;
    }

    private static List<uint> ReadIndices(JsonElement root, List<byte[]> buffers, int accessorIndex)
    {
        var (accessor, view, buffer) = Resolve(root, buffers, accessorIndex);
        var count = accessor.GetProperty("count").GetInt32();
        var componentType = accessor.GetProperty("componentType").GetInt32();
        var size = ComponentSize(componentType);
        var stride = Stride(view, size);
        var start = Offset(accessor) + Offset(view, "byteOffset");

        var list = new List<uint>(count);
        for (var i = 0; i < count; i++)
        {
            var at = start + i * stride;
            if (at + size > buffer.Length)
                throw new InvalidDataException("an index runs past the end of its buffer.");
            list.Add(componentType switch
            {
                5121 => buffer[at],
                5123 => BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(at)),
                5125 => BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(at)),
                _ => throw new NotSupportedException($"index component type {componentType}."),
            });
        }
        return list;
    }

    private static float[] ReadFloats(JsonElement root, List<byte[]> buffers, int accessorIndex, int components)
    {
        var (accessor, view, buffer) = Resolve(root, buffers, accessorIndex);
        var count = accessor.GetProperty("count").GetInt32();
        var componentType = accessor.GetProperty("componentType").GetInt32();
        var normalized = accessor.TryGetProperty("normalized", out var n) && n.ValueKind == JsonValueKind.True;
        var size = ComponentSize(componentType);
        var elementSize = size * components;
        var stride = Stride(view, elementSize);
        var start = Offset(accessor) + Offset(view, "byteOffset");

        var values = new float[count * components];
        for (var i = 0; i < count; i++)
        {
            var at = start + i * stride;
            for (var c = 0; c < components; c++)
            {
                var o = at + c * size;
                if (o + size > buffer.Length)
                    throw new InvalidDataException("an accessor runs past the end of its buffer.");
                values[i * components + c] = componentType switch
                {
                    5126 => BitConverter.ToSingle(buffer, o),
                    5120 => normalized ? Math.Max((sbyte)buffer[o] / 127f, -1f) : (sbyte)buffer[o],
                    5121 => normalized ? buffer[o] / 255f : buffer[o],
                    5122 => Narrow(BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(o)), normalized, 32767f),
                    5123 => Narrow(BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(o)), normalized, 65535f),
                    _ => throw new NotSupportedException($"component type {componentType}."),
                };
            }
        }
        return values;

        static float Narrow(float raw, bool normalized, float scale) =>
            normalized ? Math.Max(raw / scale, -1f) : raw;
    }

    private static (JsonElement Accessor, JsonElement View, byte[] Buffer) Resolve(
        JsonElement root, List<byte[]> buffers, int accessorIndex)
    {
        var accessors = Array(root, "accessors");
        if (accessorIndex < 0 || accessorIndex >= accessors.Count)
            throw new InvalidDataException($"accessor {accessorIndex} does not exist.");
        var accessor = accessors[accessorIndex];
        if (accessor.TryGetProperty("sparse", out _))
            throw new NotSupportedException(
                "the model uses a sparse accessor. Re-export it without one.");
        if (!accessor.TryGetProperty("bufferView", out var viewRef))
            throw new NotSupportedException("an accessor with no bufferView is not read.");

        var views = Array(root, "bufferViews");
        var viewIndex = viewRef.GetInt32();
        if (viewIndex < 0 || viewIndex >= views.Count)
            throw new InvalidDataException($"bufferView {viewIndex} does not exist.");
        var view = views[viewIndex];

        var bufferIndex = view.GetProperty("buffer").GetInt32();
        if (bufferIndex < 0 || bufferIndex >= buffers.Count)
            throw new InvalidDataException($"buffer {bufferIndex} does not exist.");
        return (accessor, view, buffers[bufferIndex]);
    }

    private static int ComponentSize(int componentType) => componentType switch
    {
        5120 or 5121 => 1,
        5122 or 5123 => 2,
        5125 or 5126 => 4,
        _ => throw new NotSupportedException($"component type {componentType}."),
    };

    private static int Stride(JsonElement view, int tight) =>
        view.TryGetProperty("byteStride", out var s) && s.ValueKind == JsonValueKind.Number
            ? s.GetInt32() : tight;

    private static int Offset(JsonElement element, string name = "byteOffset") =>
        element.TryGetProperty(name, out var o) && o.ValueKind == JsonValueKind.Number
            ? o.GetInt32() : 0;
}
