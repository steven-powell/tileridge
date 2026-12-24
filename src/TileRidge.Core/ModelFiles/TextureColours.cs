using System.Numerics;
using SkiaSharp;
using TileRidge.Scene;

namespace TileRidge.ModelFiles;

/// <summary>
/// Takes the colours out of a model's texture and turns them into flat-coloured parts.
///
/// The renderer draws a part in one colour and samples no texture in the scene pass, so a model
/// whose whole appearance lives in an image arrives white. That is most of them: a car exported
/// for the web is routinely one material, one mesh and one atlas, with a base colour factor of
/// plain white and the paint, the tyres and the glass all in the picture.
///
/// So the picture is read here instead, once, at import. Every triangle is sampled at the middle
/// of its three texture coordinates, the colours found are reduced to a handful, and the triangles
/// are dealt out into one part per colour. A red car comes in as a red body, black tyres and grey
/// glass: not the texture, but the shape of the thing in the colours it was painted, which is what
/// the renderer can actually draw.
///
/// It costs draws, not frames: a model becomes a dozen parts instead of one, and each part is
/// still drawn once however many copies of the model are standing on the map.
/// </summary>
internal static class TextureColours
{
    /// <summary>
    /// Splits one primitive into parts by the colours its texture paints on it.
    ///
    /// Returns null when there is nothing to do: no texture coordinates, no readable image, or
    /// too few triangles for a split to mean anything.
    /// </summary>
    public static List<GltfReader.RawPart>? Split(
        IReadOnlyList<Vector3> positions,
        IReadOnlyList<Vector3> normals,
        IReadOnlyList<uint> indices,
        IReadOnlyList<Vector2> texCoords,
        byte[] imageBytes,
        ShapeColour factor,
        string? name,
        bool doubleSided,
        int colours)
    {
        if (colours < 2 || indices.Count < 3 || texCoords.Count == 0) return null;

        using var bitmap = Decode(imageBytes);
        if (bitmap is null) return null;

        var triangles = indices.Count / 3;
        var sampled = new ShapeColour[triangles];
        for (var t = 0; t < triangles; t++)
        {
            uint a = indices[t * 3], b = indices[t * 3 + 1], c = indices[t * 3 + 2];
            var uv = Middle(texCoords, a, b, c);
            var rgb = Sample(bitmap, uv);
            // A base colour texture is sRGB-encoded by the glTF specification, and the renderer
            // draws what it is handed without a transfer function, so these go straight through.
            // The factor beside it is linear and has already been converted; multiplying the two
            // in different spaces is wrong, but the factor is white on every model this is for,
            // and tinting a mid-grey texture by a mid-grey factor is not what anyone wants a
            // model importer to be deciding anyway.
            sampled[t] = new ShapeColour(
                rgb.R * factor.R, rgb.G * factor.G, rgb.B * factor.B, factor.A);
        }

        var assignment = Reduce(sampled, colours, out var palette);
        if (palette.Count < 2) return null;

        var parts = new List<GltfReader.RawPart>(palette.Count);
        for (var p = 0; p < palette.Count; p++)
        {
            var part = Compact(positions, normals, indices, assignment, p, palette[p], name, doubleSided);
            if (part is not null) parts.Add(part);
        }
        return parts.Count >= 2 ? parts : null;
    }

    private static SKBitmap? Decode(byte[] bytes)
    {
        try
        {
            var bitmap = SKBitmap.Decode(bytes);
            if (bitmap is null) return null;
            // Atlases run to 2048 square and every triangle reads one texel of it. Shrinking
            // first is both faster and better: a point sample off a full-size atlas lands on
            // whatever speck of noise is at that spot, where the same sample off a reduced one
            // has the neighbourhood averaged into it already.
            const int most = 256;
            if (bitmap.Width <= most && bitmap.Height <= most) return bitmap;
            var scale = (float)most / Math.Max(bitmap.Width, bitmap.Height);
            var info = new SKImageInfo(
                Math.Max(1, (int)(bitmap.Width * scale)),
                Math.Max(1, (int)(bitmap.Height * scale)),
                SKColorType.Rgba8888, SKAlphaType.Unpremul);
            var small = bitmap.Resize(info, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            bitmap.Dispose();
            return small;
        }
        catch (Exception) { return null; }       // a picture this cannot read is not a failure to import
    }

    private static Vector2 Middle(IReadOnlyList<Vector2> uv, uint a, uint b, uint c)
    {
        var count = uv.Count;
        var ua = a < count ? uv[(int)a] : Vector2.Zero;
        var ub = b < count ? uv[(int)b] : Vector2.Zero;
        var uc = c < count ? uv[(int)c] : Vector2.Zero;
        return (ua + ub + uc) / 3f;
    }

    private static ShapeColour Sample(SKBitmap bitmap, Vector2 uv)
    {
        // Wrapped, which is glTF's default: a coordinate outside the square repeats.
        var u = uv.X - MathF.Floor(uv.X);
        var v = uv.Y - MathF.Floor(uv.Y);
        var x = Math.Clamp((int)(u * bitmap.Width), 0, bitmap.Width - 1);
        var y = Math.Clamp((int)(v * bitmap.Height), 0, bitmap.Height - 1);
        var c = bitmap.GetPixel(x, y);
        return new ShapeColour(c.Red / 255f, c.Green / 255f, c.Blue / 255f);
    }

    /// <summary>
    /// Reduces the colours found to at most <paramref name="colours"/> of them, and says which
    /// each triangle belongs to.
    ///
    /// Deterministic rather than clever: the colours are dropped into a coarse grid, the fullest
    /// buckets win, and everything else joins the nearest winner. k-means would pick better
    /// clusters and would pick different ones on different runs, which is a poor trade for an
    /// importer whose output a render check compares against a stored picture.
    /// </summary>
    private static int[] Reduce(ShapeColour[] sampled, int colours, out List<ShapeColour> palette)
    {
        const int levels = 6;                     // 216 buckets, which is plenty to choose from
        var counts = new Dictionary<int, int>();
        var totals = new Dictionary<int, (double R, double G, double B)>();
        var bucketOf = new int[sampled.Length];
        for (var i = 0; i < sampled.Length; i++)
        {
            var c = sampled[i];
            var key = Bucket(c.R) * levels * levels + Bucket(c.G) * levels + Bucket(c.B);
            bucketOf[i] = key;
            counts[key] = counts.GetValueOrDefault(key) + 1;
            var sum = totals.GetValueOrDefault(key);
            totals[key] = (sum.R + c.R, sum.G + c.G, sum.B + c.B);
        }

        // The fullest buckets, then by colour so a tie never depends on dictionary order.
        var kept = counts
            .OrderByDescending(e => e.Value).ThenBy(e => e.Key)
            .Take(colours)
            .Select(e => e.Key)
            .ToList();

        palette = [];
        var keptIndex = new Dictionary<int, int>();
        foreach (var key in kept)
        {
            var n = counts[key];
            var sum = totals[key];
            keptIndex[key] = palette.Count;
            palette.Add(new ShapeColour((float)(sum.R / n), (float)(sum.G / n), (float)(sum.B / n)));
        }

        var nearest = new Dictionary<int, int>();
        var assignment = new int[sampled.Length];
        for (var i = 0; i < sampled.Length; i++)
        {
            var key = bucketOf[i];
            if (keptIndex.TryGetValue(key, out var direct)) { assignment[i] = direct; continue; }
            if (!nearest.TryGetValue(key, out var found))
            {
                var c = sampled[i];
                var best = 0; var bestDistance = double.MaxValue;
                for (var p = 0; p < palette.Count; p++)
                {
                    var d = Distance(c, palette[p]);
                    if (d < bestDistance) { bestDistance = d; best = p; }
                }
                nearest[key] = found = best;
            }
            assignment[i] = found;
        }
        return assignment;

        static int Bucket(float v) => Math.Clamp((int)(v * levels), 0, levels - 1);
        static double Distance(ShapeColour a, ShapeColour b)
        {
            double dr = a.R - b.R, dg = a.G - b.G, db = a.B - b.B;
            return dr * dr + dg * dg + db * db;
        }
    }

    /// <summary>
    /// Builds one part out of the triangles assigned to a colour, carrying only the vertices
    /// those triangles use.
    ///
    /// Sharing the whole vertex array between a dozen parts would be simpler and would multiply
    /// the model by twelve: a car of nineteen thousand triangles would arrive with seven hundred
    /// thousand vertices, most of them never referenced.
    /// </summary>
    private static GltfReader.RawPart? Compact(
        IReadOnlyList<Vector3> positions, IReadOnlyList<Vector3> normals, IReadOnlyList<uint> indices,
        int[] assignment, int wanted, ShapeColour colour, string? name, bool doubleSided)
    {
        var remap = new Dictionary<uint, uint>();
        var keptPositions = new List<Vector3>();
        var keptNormals = normals.Count > 0 ? new List<Vector3>() : null;
        var keptIndices = new List<uint>();

        for (var t = 0; t < assignment.Length; t++)
        {
            if (assignment[t] != wanted) continue;
            for (var k = 0; k < 3; k++)
            {
                var original = indices[t * 3 + k];
                if (!remap.TryGetValue(original, out var moved))
                {
                    moved = (uint)keptPositions.Count;
                    remap[original] = moved;
                    keptPositions.Add(original < positions.Count ? positions[(int)original] : Vector3.Zero);
                    keptNormals?.Add(original < normals.Count ? normals[(int)original] : Vector3.UnitZ);
                }
                keptIndices.Add(moved);
            }
        }
        if (keptIndices.Count == 0) return null;
        return new GltfReader.RawPart(
            keptPositions, keptNormals ?? [], keptIndices, colour, name, doubleSided);
    }
}
