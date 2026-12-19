using System.Numerics;

namespace MapGl.Scene;

/// <summary>
/// Accumulates triangles with normals, in metres, x east, y north, z up.
///
/// Faces are wound counter-clockwise seen from outside, because the solid renderer culls back
/// faces — a box wound the other way renders inside-out and looks like a hole.
/// </summary>
public sealed class MeshBuilder
{
    private readonly List<float> _vertices = new();   // interleaved position, normal, ground
    private readonly List<uint> _indices = new();

    /// <summary>
    /// Metres of ground elevation written into every vertex added from now on.
    ///
    /// It is a separate term from the vertex's own z because the two scale differently: the
    /// ground carries the terrain exaggeration and the object's height does not. Holding it per
    /// vertex is what lets one mesh hold a whole district of buildings, each standing on its own
    /// patch of ground.
    /// </summary>
    public float Ground { get; set; }

    /// <summary>Floats per vertex: three of position, three of normal, one of ground height.</summary>
    public const int Stride = 7;

    public int VertexCount => _vertices.Count / Stride;
    public int TriangleCount => _indices.Count / 3;

    public float[] Vertices => _vertices.ToArray();
    public uint[] Indices => _indices.ToArray();

    /// <summary>One flat triangle, with the normal taken from its winding.</summary>
    public void AddTriangle(Vector3 a, Vector3 b, Vector3 c)
    {
        var n = Vector3.Cross(b - a, c - a);
        if (n.LengthSquared() < 1e-20f) return;        // degenerate; nothing to draw
        n = Vector3.Normalize(n);
        var start = (uint)VertexCount;
        Add(a, n); Add(b, n); Add(c, n);
        _indices.Add(start); _indices.Add(start + 1); _indices.Add(start + 2);
    }

    /// <summary>A flat quad, wound a→b→c→d.</summary>
    public void AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        AddTriangle(a, b, c);
        AddTriangle(a, c, d);
    }

    /// <summary>An axis-aligned box given its centre on the ground and its size.</summary>
    public void AddBox(Vector3 centreOfBase, float sizeX, float sizeY, float sizeZ)
    {
        float hx = sizeX * 0.5f, hy = sizeY * 0.5f;
        float z0 = centreOfBase.Z, z1 = centreOfBase.Z + sizeZ;
        float x0 = centreOfBase.X - hx, x1 = centreOfBase.X + hx;
        float y0 = centreOfBase.Y - hy, y1 = centreOfBase.Y + hy;

        AddQuad(new(x0, y0, z1), new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1));   // top
        AddQuad(new(x0, y1, z0), new(x1, y1, z0), new(x1, y0, z0), new(x0, y0, z0));   // bottom
        AddQuad(new(x0, y0, z0), new(x1, y0, z0), new(x1, y0, z1), new(x0, y0, z1));   // south
        AddQuad(new(x1, y1, z0), new(x0, y1, z0), new(x0, y1, z1), new(x1, y1, z1));   // north
        AddQuad(new(x1, y0, z0), new(x1, y1, z0), new(x1, y1, z1), new(x1, y0, z1));   // east
        AddQuad(new(x0, y1, z0), new(x0, y0, z0), new(x0, y0, z1), new(x0, y1, z1));   // west
    }

    /// <summary>
    /// Extrudes a closed footprint into walls and a flat roof.
    ///
    /// The ring may be wound either way — OpenStreetMap does not promise one — so the winding is
    /// measured and flipped if needed, otherwise half the buildings in a district would be
    /// inside-out.
    /// </summary>
    public void AddExtrudedPolygon(IReadOnlyList<Vector2> ring, float baseZ, float height)
    {
        if (ring.Count < 3 || height <= 0) return;

        var pts = new List<Vector2>(ring);
        if (pts.Count > 1 && Vector2.Distance(pts[0], pts[^1]) < 1e-6f) pts.RemoveAt(pts.Count - 1);
        if (pts.Count < 3) return;
        if (SignedArea(pts) < 0) pts.Reverse();        // make it counter-clockwise

        float top = baseZ + height;

        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            var q = pts[(i + 1) % pts.Count];
            // Outward-facing because the ring is counter-clockwise seen from above.
            AddQuad(new(p.X, p.Y, baseZ), new(q.X, q.Y, baseZ), new(q.X, q.Y, top), new(p.X, p.Y, top));
        }

        foreach (var (a, b, c) in Triangulate(pts))
            AddTriangle(new(a.X, a.Y, top), new(b.X, b.Y, top), new(c.X, c.Y, top));
    }

    /// <summary>
    /// A surface of revolution about the z axis, from a profile of (radius, height) points.
    ///
    /// This is what lets a marker pin need no billboard shader: a shape that is symmetric about
    /// its vertical axis presents the same silhouette from every bearing, so the camera can turn
    /// around it and it still reads as a pin, while still being a real solid that the depth buffer
    /// occludes behind terrain and buildings.
    ///
    /// A profile point with radius 0 is treated as a pole and fanned, so a pin can come to a point
    /// at the bottom and close over at the top without degenerate quads.
    /// </summary>
    public void AddRevolution(IReadOnlyList<(float Radius, float Z)> profile, int segments = 12)
    {
        if (profile.Count < 2 || segments < 3) return;

        var cos = new float[segments + 1];
        var sin = new float[segments + 1];
        for (int i = 0; i <= segments; i++)
        {
            var a = i / (float)segments * MathF.PI * 2f;
            cos[i] = MathF.Cos(a); sin[i] = MathF.Sin(a);
        }

        Vector3 At(int ring, int seg) =>
            new(profile[ring].Radius * cos[seg], profile[ring].Radius * sin[seg], profile[ring].Z);

        for (int r = 0; r < profile.Count - 1; r++)
        {
            bool lowerPole = profile[r].Radius <= 1e-6f;
            bool upperPole = profile[r + 1].Radius <= 1e-6f;
            if (lowerPole && upperPole) continue;                      // zero-width band

            for (int sgi = 0; sgi < segments; sgi++)
            {
                var a = At(r, sgi); var b = At(r, sgi + 1);
                var c = At(r + 1, sgi + 1); var d = At(r + 1, sgi);
                // Wound so the outside faces out, which the solid renderer's back-face culling needs.
                if (lowerPole) AddTriangle(a, c, d);
                else if (upperPole) AddTriangle(a, b, c);
                else AddQuad(a, b, c, d);
            }
        }
    }

    public static float SignedArea(IReadOnlyList<Vector2> p)
    {
        double sum = 0;
        for (int i = 0; i < p.Count; i++)
        {
            var a = p[i];
            var b = p[(i + 1) % p.Count];
            sum += (double)a.X * b.Y - (double)b.X * a.Y;
        }
        return (float)(sum * 0.5);
    }

    /// <summary>
    /// Ear clipping. Footprints are small and simple, so the simplest correct algorithm is the
    /// right one; it assumes a counter-clockwise ring with no holes.
    /// </summary>
    public static List<(Vector2 A, Vector2 B, Vector2 C)> Triangulate(IReadOnlyList<Vector2> ccwRing)
    {
        var result = new List<(Vector2, Vector2, Vector2)>();
        var idx = Enumerable.Range(0, ccwRing.Count).ToList();
        int guard = 0;

        while (idx.Count > 3 && guard++ < ccwRing.Count * ccwRing.Count + 16)
        {
            bool clipped = false;
            for (int i = 0; i < idx.Count; i++)
            {
                var a = ccwRing[idx[(i + idx.Count - 1) % idx.Count]];
                var b = ccwRing[idx[i]];
                var c = ccwRing[idx[(i + 1) % idx.Count]];

                if (Cross(a, b, c) <= 0) continue;                       // reflex, not an ear
                bool contains = false;
                foreach (var j in idx)
                {
                    var p = ccwRing[j];
                    if (p == a || p == b || p == c) continue;
                    if (InTriangle(p, a, b, c)) { contains = true; break; }
                }
                if (contains) continue;

                result.Add((a, b, c));
                idx.RemoveAt(i);
                clipped = true;
                break;
            }
            if (!clipped) break;      // self-intersecting or otherwise unclippable; keep what we have
        }

        if (idx.Count == 3)
            result.Add((ccwRing[idx[0]], ccwRing[idx[1]], ccwRing[idx[2]]));
        return result;
    }

    private static float Cross(Vector2 a, Vector2 b, Vector2 c)
        => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static bool InTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
    {
        var d1 = Cross(a, b, p);
        var d2 = Cross(b, c, p);
        var d3 = Cross(c, a, p);
        bool neg = d1 < 0 || d2 < 0 || d3 < 0;
        bool pos = d1 > 0 || d2 > 0 || d3 > 0;
        return !(neg && pos);
    }

    private void Add(Vector3 p, Vector3 n)
    {
        _vertices.Add(p.X); _vertices.Add(p.Y); _vertices.Add(p.Z);
        _vertices.Add(n.X); _vertices.Add(n.Y); _vertices.Add(n.Z);
        _vertices.Add(Ground);
    }
}
