using System.Globalization;
using System.Numerics;
using TileRidge.Scene;

namespace TileRidge.ModelFiles;

/// <summary>
/// Reads Wavefront OBJ, with its material file if one can be found.
///
/// OBJ is here because it is the one format everything can export and anyone can read: it is
/// plain text, there is nothing to decompress, and a model that will not load any other way can
/// usually be saved as one. What it lacks is a convention about size or which way is up, so both
/// are the caller's to state.
///
/// Faces with more than three corners are fanned into triangles, which is correct for the convex
/// faces OBJ exporters write and wrong only for concave ones — where it shows as a face that is
/// filled in across its own notch.
/// </summary>
public static class ObjReader
{
    /// <summary>
    /// Reads the triangles of an OBJ.
    /// </summary>
    /// <param name="stream">The .obj itself.</param>
    /// <param name="openMaterials">
    /// Opens the .mtl the file names, by its relative path. Null means no materials, so
    /// everything comes out white.
    /// </param>
    public static IReadOnlyList<GltfReader.RawPart> Read(
        Stream stream, Func<string, Stream?>? openMaterials = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var groups = new Dictionary<string, (List<Vector3> P, List<Vector3> N, List<uint> I)>();
        var materials = new Dictionary<string, ShapeColour>(StringComparer.OrdinalIgnoreCase);
        var current = "";
        Group(current);

        using var reader = new StreamReader(stream, leaveOpen: true);
        while (reader.ReadLine() is { } line)
        {
            var text = line.AsSpan().Trim();
            if (text.IsEmpty || text[0] == '#') continue;
            var space = text.IndexOf(' ');
            if (space <= 0) continue;
            var keyword = text[..space];
            var rest = text[(space + 1)..].Trim();

            if (keyword.SequenceEqual("v")) positions.Add(Vec3(rest));
            else if (keyword.SequenceEqual("vn")) normals.Add(Vec3(rest));
            else if (keyword.SequenceEqual("usemtl")) { current = rest.ToString(); Group(current); }
            else if (keyword.SequenceEqual("mtllib") && openMaterials is not null)
            {
                foreach (var name in rest.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    using var mtl = openMaterials(name);
                    if (mtl is not null) ReadMaterials(mtl, materials);
                }
            }
            else if (keyword.SequenceEqual("f")) Face(rest);
        }

        var parts = new List<GltfReader.RawPart>();
        foreach (var (name, group) in groups)
        {
            if (group.I.Count == 0) continue;
            var colour = materials.TryGetValue(name, out var c) ? c : new ShapeColour(1f, 1f, 1f);
            parts.Add(new GltfReader.RawPart(
                group.P, group.N.Count == group.P.Count ? group.N : [], group.I,
                colour, string.IsNullOrEmpty(name) ? null : name));
        }
        return parts;

        void Group(string name)
        {
            if (!groups.ContainsKey(name)) groups[name] = ([], [], []);
        }

        void Face(ReadOnlySpan<char> rest)
        {
            // Corners are gathered first, then fanned: a face may have any number of them.
            Span<int> position = stackalloc int[64];
            Span<int> normal = stackalloc int[64];
            var corners = 0;
            foreach (var corner in rest.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (corners >= 64) break;
                var bits = corner.Split('/');
                if (!int.TryParse(bits[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p))
                    continue;
                // OBJ counts from one, and from the end when negative.
                position[corners] = p > 0 ? p - 1 : positions.Count + p;
                normal[corners] = bits.Length >= 3 && int.TryParse(
                    bits[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                    ? (n > 0 ? n - 1 : normals.Count + n) : -1;
                corners++;
            }
            if (corners < 3) return;

            var group = groups[current];
            for (var i = 1; i + 1 < corners; i++)
                foreach (var at in (int[])[0, i, i + 1])
                {
                    var p = position[at];
                    if (p < 0 || p >= positions.Count) return;
                    group.I.Add((uint)group.P.Count);
                    group.P.Add(positions[p]);
                    var n = normal[at];
                    group.N.Add(n >= 0 && n < normals.Count ? normals[n] : Vector3.Zero);
                }
        }

        static Vector3 Vec3(ReadOnlySpan<char> text)
        {
            Span<float> v = [0, 0, 0];
            var at = 0;
            foreach (var piece in text.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (at >= 3) break;
                if (float.TryParse(piece, NumberStyles.Float, CultureInfo.InvariantCulture, out var f))
                    v[at++] = f;
            }
            return new Vector3(v[0], v[1], v[2]);
        }
    }

    private static void ReadMaterials(Stream stream, Dictionary<string, ShapeColour> into)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        var name = "";
        float r = 1, g = 1, b = 1, a = 1;
        while (reader.ReadLine() is { } line)
        {
            var text = line.Trim();
            if (text.Length == 0 || text[0] == '#') continue;
            var bits = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            switch (bits[0].ToLowerInvariant())
            {
                case "newmtl":
                    Flush();
                    name = bits.Length > 1 ? bits[1] : "";
                    r = g = b = a = 1;
                    break;
                case "kd" when bits.Length >= 4:
                    r = Float(bits[1]); g = Float(bits[2]); b = Float(bits[3]);
                    break;
                case "d" when bits.Length >= 2: a = Float(bits[1]); break;
                // Tr is the other way round from d, and exporters disagree about which they write.
                case "tr" when bits.Length >= 2: a = 1 - Float(bits[1]); break;
            }
        }
        Flush();

        void Flush()
        {
            if (!string.IsNullOrEmpty(name)) into[name] = new ShapeColour(r, g, b, a);
        }

        static float Float(string text) =>
            float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 1f;
    }
}
