using System.Numerics;

namespace TileRidge.Scene;

/// <summary>
/// Accumulates triangles with normals, in metres, x east, y north, z up.
///
/// Faces are wound counter-clockwise seen from outside, because the solid renderer culls back
/// faces — a box wound the other way renders inside-out and looks like a hole.
/// </summary>
public sealed class MeshBuilder
{
    private readonly List<float> _vertices = new();   // position, normal, ground, style, wall uv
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

    /// <summary>
    /// A style written into every vertex added from now on, the same way as <see cref="Ground"/>.
    ///
    /// Per vertex rather than per instance because a building tile is one mesh drawn once: its
    /// thousands of buildings share an instance, so an instance colour can only say one thing
    /// about all of them. This is the only channel through which a single building in a tile can
    /// differ from its neighbours.
    ///
    /// The low seven bits are a <see cref="BuildingStyle"/>; the eighth is set on a roof. Whole
    /// numbers only — it is compared against integers in the shader.
    /// </summary>
    public float Style { get; set; }

    /// <summary>Added to <see cref="Style"/> to mark a vertex as part of a roof rather than a wall.</summary>
    public const float RoofBit = 128f;

    /// <summary>How many styles fit in the low bits, which is also the palette's size.</summary>
    public const int StyleCount = 8;

    /// <summary>Multiplier for the facade variant, which sits above the style bits.</summary>
    public const float VariantScale = 8f;

    /// <summary>
    /// Where this vertex sits on its own wall: bays across, floors up.
    ///
    /// Whole numbers at the corners and at the eaves, because the mesh builder divides each wall
    /// into a whole number of bays and each storey height into the wall it is on. The shader
    /// takes the fractional part, so a pane starts at every corner and ends at the one opposite
    /// — which the old projection along a global axis could not do, and every building had a
    /// sliced pane at both ends of every wall.
    /// </summary>
    public Vector2 Wall { get; set; }

    /// <summary>
    /// Floats per vertex: three of position, three of normal, one of ground height, one of
    /// style, and two of where it sits on its own wall.
    ///
    /// Shared by every producer and consumer of a scene mesh — the mesh builder, the model
    /// importer, the three backends' attribute setup and the acceleration-structure bake — so
    /// that the layout is stated once rather than spelled out in six places that can drift.
    /// </summary>
    public const int Stride = 10;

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

    /// <summary>
    /// One triangle whose three vertices each stand on their own ground height, overriding
    /// <see cref="Ground"/>.
    ///
    /// A building needs one ground height for the whole of it — it is a solid standing on a spot.
    /// Anything draped over the terrain is the opposite: every vertex sits on different ground,
    /// and the height has to travel per vertex or the exaggeration pulls the surface out from
    /// under it.
    /// </summary>
    public void AddTriangle(Vector3 a, float groundA, Vector3 b, float groundB, Vector3 c, float groundC)
    {
        var n = Vector3.Cross(b - a, c - a);
        if (n.LengthSquared() < 1e-20f) return;
        n = Vector3.Normalize(n);
        var start = (uint)VertexCount;
        var was = Ground;
        Ground = groundA; Add(a, n);
        Ground = groundB; Add(b, n);
        Ground = groundC; Add(c, n);
        Ground = was;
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

        AddWalls(pts, baseZ, top);

        BeginPlanCoords(pts[0]);
        foreach (var (a, b, c) in Triangulate(pts))
            AddTriangle(new(a.X, a.Y, top), new(b.X, b.Y, top), new(c.X, c.Y, top));
        EndPlanCoords();
    }

    /// <summary>Starts giving vertices a coordinate in plan rather than along a wall.</summary>
    private void BeginPlanCoords(Vector2 origin)
    {
        _planCoords = true;
        _planOrigin = origin;
        _planUnits = BayMetres;
    }

    private void EndPlanCoords()
    {
        _planCoords = false;
        Wall = Vector2.Zero;
    }

    /// <summary>
    /// The same walls, with a pitched roof on top instead of a flat cap.
    ///
    /// The roof is the footprint pulled inwards by <paramref name="inset"/> and lifted by
    /// <paramref name="roofHeight"/>, with the gap between the two rings closed by sloping
    /// quads. On a long rectangle the inset ring collapses towards a line and the result is a
    /// gable; on a square it stays a small rectangle and the result is hipped. Both come out of
    /// the same few lines, and — the reason for doing it this way rather than building a roof on
    /// a bounding box — the eaves are the real footprint, so the roof meets the walls exactly
    /// however irregular the outline is.
    ///
    /// <para>The height is the whole building, as the tiles publish it: the walls stop
    /// <paramref name="roofHeight"/> short so the ridge lands where the flat cap used to be.
    /// A roofed building is exactly as tall as an unroofed one.</para>
    ///
    /// <para>Roof vertices carry <see cref="RoofBit"/> on top of the current
    /// <see cref="Style"/>, because a 30-degree slope still has a normal pointing most of the
    /// way up and the shaders decide roof from wall by how far up a face points. Without it a
    /// pitched roof gets a share of the window pattern and the lit windows after dark.</para>
    /// </summary>
    /// <returns>
    /// True where a roof was built, false where the outline would not take one and a flat top
    /// was used instead.
    ///
    /// Returned rather than assumed, because the fallback is silent by design and counting the
    /// rule's yeses instead reported 1,738 roofs on a Toronto suburb where the vertices say at
    /// most about a thousand were built.
    /// </returns>
    public bool AddExtrudedPolygonWithRoof(
        IReadOnlyList<Vector2> ring, float baseZ, float height, float roofHeight, float inset)
    {
        if (ring.Count < 3 || height <= 0) return false;
        if (roofHeight <= 0 || inset <= 0 || roofHeight >= height)
        {
            AddExtrudedPolygon(ring, baseZ, height);
            return false;
        }

        var pts = new List<Vector2>(ring);
        if (pts.Count > 1 && Vector2.Distance(pts[0], pts[^1]) < 1e-6f) pts.RemoveAt(pts.Count - 1);
        if (pts.Count < 3) return false;
        if (SignedArea(pts) < 0) pts.Reverse();

        // Smaller insets before giving up. The asked-for one comes from the whole footprint's
        // narrow half-width, and an L-shaped house has an arm much narrower than that: the
        // offset folds there and the whole building fell back to flat. A shallower roof on the
        // same outline is a far better answer than no roof.
        List<Vector2>? capped = null;
        var used = inset;
        foreach (var scale in RoofInsetAttempts)
        {
            used = inset * scale;
            if (used <= 0.05f) break;
            capped = Inset(pts, used);
            if (capped is not null) break;
        }
        if (capped is null)
        {
            AddExtrudedPolygon(ring, baseZ, height);
            return false;
        }
        // The roof keeps its pitch as the inset shrinks, so a narrow arm gets a shallower roof
        // rather than the same ridge balanced on a smaller base.
        roofHeight *= used / inset;
        if (roofHeight <= 0.01f)
        {
            AddExtrudedPolygon(ring, baseZ, height);
            return false;
        }

        var eave = baseZ + height - roofHeight;
        var ridge = baseZ + height;

        AddWalls(pts, baseZ, eave);

        var styleWas = Style;
        Style = styleWas + RoofBit;
        BeginPlanCoords(pts[0]);
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            var q = pts[(i + 1) % pts.Count];
            var pi = capped[i];
            var qi = capped[(i + 1) % capped.Count];
            // One quad from each eave edge up to the matching inset edge. Where the inset ring
            // has collapsed two vertices onto each other this is a triangle, which AddQuad
            // handles by its two triangles, one of them degenerate and drawn as nothing.
            AddQuad(new(p.X, p.Y, eave), new(q.X, q.Y, eave), new(qi.X, qi.Y, ridge), new(pi.X, pi.Y, ridge));
        }
        foreach (var (a, b, c) in Triangulate(capped))
            AddTriangle(new(a.X, a.Y, ridge), new(b.X, b.Y, ridge), new(c.X, c.Y, ridge));
        EndPlanCoords();
        Style = styleWas;
        return true;
    }

    /// <summary>
    /// The walls of an outline, each divided into a whole number of bays and storeys.
    ///
    /// The division is done here rather than in the shader because only here is the length of
    /// the wall known. A shader given a position can work out where along the wall it is only by
    /// projecting onto a global axis, and that puts the first pane's edge wherever the model
    /// origin happens to fall — a cut pane at both ends of every wall, which is what this used
    /// to look like.
    /// </summary>
    private void AddWalls(List<Vector2> pts, float baseZ, float top)
    {
        // Units per metre is not known here: this works in whatever units it is given, and the
        // caller sets BayMetres and StoreyMetres in those units.
        var height = MathF.Max(top - baseZ, 1e-4f);
        var storeys = MathF.Max(MathF.Round(height / MathF.Max(StoreyMetres, 1e-4f)), 1f);

        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            var q = pts[(i + 1) % pts.Count];
            var run = Vector2.Distance(p, q);
            // At least one bay, so a short wall gets a single whole pane rather than a sliver.
            var bays = MathF.Max(MathF.Round(run / MathF.Max(BayMetres, 1e-4f)), 1f);

            var wallWas = Wall;
            // Outward-facing because the ring is counter-clockwise seen from above.
            Wall = new Vector2(0, 0);      AddTriangleCorner(new(p.X, p.Y, baseZ));
            Wall = new Vector2(bays, 0);   AddTriangleCorner(new(q.X, q.Y, baseZ));
            Wall = new Vector2(bays, storeys); AddTriangleCorner(new(q.X, q.Y, top));
            Wall = new Vector2(0, storeys);    AddTriangleCorner(new(p.X, p.Y, top));
            EmitQuadCorners();
            Wall = wallWas;
        }
    }

    /// <summary>Metres of wall one window bay covers, in the units the rings are given in.</summary>
    public float BayMetres { get; set; } = 3f;

    /// <summary>Metres of wall one storey covers, in the same units.</summary>
    public float StoreyMetres { get; set; } = 3.4f;

    private readonly List<(Vector3 P, Vector2 W)> _corners = new(4);

    private void AddTriangleCorner(Vector3 p) => _corners.Add((p, Wall));

    private void EmitQuadCorners()
    {
        if (_corners.Count != 4) { _corners.Clear(); return; }
        EmitTriangleCorners(0, 1, 2);
        EmitTriangleCorners(0, 2, 3);
        _corners.Clear();
    }

    private void EmitTriangleCorners(int i0, int i1, int i2)
    {
        var a = _corners[i0]; var b = _corners[i1]; var c = _corners[i2];
        var n = Vector3.Cross(b.P - a.P, c.P - a.P);
        if (n.LengthSquared() < 1e-20f) return;
        n = Vector3.Normalize(n);
        var start = (uint)VertexCount;
        var wallWas = Wall;
        Wall = a.W; Add(a.P, n);
        Wall = b.W; Add(b.P, n);
        Wall = c.W; Add(c.P, n);
        Wall = wallWas;
        _indices.Add(start); _indices.Add(start + 1); _indices.Add(start + 2);
    }

    /// <summary>Fractions of the asked-for inset to try, in order, before settling for a flat top.</summary>
    private static readonly float[] RoofInsetAttempts = [1f, 0.6f, 0.35f, 0.2f];

    /// <summary>
    /// The ring pulled inwards by the same distance everywhere, or null where it cannot be.
    ///
    /// Each edge is moved along its inward normal and the new vertex is where the two moved
    /// edges meet. That is a straight skeleton offset for the convex case, which is all this is
    /// used for: a roof goes on a simple outline or it does not go on at all.
    /// </summary>
    private static List<Vector2>? Inset(List<Vector2> pts, float inset)
    {
        var result = new List<Vector2>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            var prev = pts[(i - 1 + pts.Count) % pts.Count];
            var cur = pts[i];
            var next = pts[(i + 1) % pts.Count];

            var d1 = Vector2.Normalize(cur - prev);
            var d2 = Vector2.Normalize(next - cur);
            if (!float.IsFinite(d1.X) || !float.IsFinite(d2.X)) return null;

            // Inward is to the left of travel for a counter-clockwise ring.
            var n1 = new Vector2(-d1.Y, d1.X);
            var n2 = new Vector2(-d2.Y, d2.X);

            var bisector = n1 + n2;
            var len = bisector.Length();
            if (len < 1e-5f) return null;                 // a spike; no sensible offset
            bisector /= len;
            // How far along the bisector to travel so that both edges move in by `inset`.
            var cos = Vector2.Dot(bisector, n1);
            if (cos < 0.2f) return null;                  // a very sharp corner runs away
            result.Add(cur + bisector * (inset / cos));
        }

        // The offset is only valid while the ring keeps its shape. Area alone is not enough —
        // a bow tie can have a positive area — so every edge has to still run the way it did.
        // An edge that has reversed means its two neighbours crossed over it.
        for (int i = 0; i < pts.Count; i++)
        {
            var before = pts[(i + 1) % pts.Count] - pts[i];
            var after = result[(i + 1) % result.Count] - result[i];
            if (Vector2.Dot(before, after) <= 0) return null;
        }
        var area = SignedArea(result);
        if (area <= 0 || area > SignedArea(pts)) return null;
        return result;
    }

    /// <summary>
    /// The length of a closed ring, in whatever units its points are in. Used with the area to
    /// tell a plain outline from a sliver: the two together give compactness, which is what
    /// separates a tower's shaft from its glazed fins.
    /// </summary>
    public static float Perimeter(IReadOnlyList<Vector2> ring)
    {
        if (ring.Count < 2) return 0f;
        double total = 0;
        for (int i = 0; i < ring.Count; i++)
        {
            var a = ring[i];
            var b = ring[(i + 1) % ring.Count];
            total += Math.Sqrt((double)(b.X - a.X) * (b.X - a.X) + (double)(b.Y - a.Y) * (b.Y - a.Y));
        }
        return (float)total;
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

    /// <summary>
    /// Cuts every hole into the outer ring, so the ear clipper above — which knows nothing about
    /// holes — can triangulate the result.
    ///
    /// The method is the classic one: for each hole, take its rightmost vertex, find a visible
    /// vertex on the outer ring, and walk the hole into the ring and back out along the same
    /// bridge. The two bridge edges lie on top of each other, which is degenerate but harmless:
    /// ear clipping skips zero-area triangles and the seam is invisible.
    ///
    /// Holes are processed rightmost first. Done in the other order, a bridge laid for one hole
    /// can sit between a later hole and the ring, and the later hole has nothing to reach.
    /// </summary>
    public static List<Vector2> BridgeHoles(IReadOnlyList<Vector2> outer, IReadOnlyList<IReadOnlyList<Vector2>> holes)
    {
        var ring = new List<Vector2>(outer);
        if (SignedArea(ring) < 0) ring.Reverse();                 // counter-clockwise

        var pending = new List<List<Vector2>>();
        foreach (var h in holes)
        {
            var hole = new List<Vector2>(h);
            if (hole.Count > 1 && Vector2.Distance(hole[0], hole[^1]) < 1e-9f) hole.RemoveAt(hole.Count - 1);
            if (hole.Count < 3) continue;
            if (SignedArea(hole) > 0) hole.Reverse();             // clockwise, the other way round
            pending.Add(hole);
        }
        pending.Sort((a, b) => Rightmost(b).X.CompareTo(Rightmost(a).X));

        foreach (var hole in pending)
        {
            var start = IndexOfRightmost(hole);
            var m = hole[start];

            // The nearest ring vertex to the right of the hole's rightmost point. Nearest is not
            // always visible, but on the polygons this draws — map shapes, not adversarial test
            // cases — it is, and a bad bridge shows as a missing triangle rather than a crash.
            var best = -1;
            var bestDistance = double.MaxValue;
            for (var i = 0; i < ring.Count; i++)
            {
                if (ring[i].X < m.X) continue;
                var d = Vector2.DistanceSquared(ring[i], m);
                if (d < bestDistance) { bestDistance = d; best = i; }
            }
            if (best < 0)
            {
                for (var i = 0; i < ring.Count; i++)
                {
                    var d = Vector2.DistanceSquared(ring[i], m);
                    if (d < bestDistance) { bestDistance = d; best = i; }
                }
            }
            if (best < 0) continue;

            var bridged = new List<Vector2>(ring.Count + hole.Count + 2);
            for (var i = 0; i <= best; i++) bridged.Add(ring[i]);
            for (var i = 0; i < hole.Count; i++) bridged.Add(hole[(start + i) % hole.Count]);
            bridged.Add(hole[start]);
            bridged.Add(ring[best]);
            for (var i = best + 1; i < ring.Count; i++) bridged.Add(ring[i]);
            ring = bridged;
        }
        return ring;

        static Vector2 Rightmost(List<Vector2> p) => p[IndexOfRightmost(p)];
    }

    private static int IndexOfRightmost(IReadOnlyList<Vector2> p)
    {
        var best = 0;
        for (var i = 1; i < p.Count; i++)
            if (p[i].X > p[best].X || (p[i].X == p[best].X && p[i].Y < p[best].Y)) best = i;
        return best;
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

    // Set while a roof is being emitted. A roof has no wall to run along, so its vertices take
    // a coordinate in plan instead — which is what gives a block of flat roofs its mottle, and
    // what makes the shader's roof exemption load-bearing rather than dead code. Measured from
    // the building's own first corner, so the numbers stay small: a coordinate measured from
    // the map origin is in the millions and floor() of it has no fraction left to use.
    private bool _planCoords;
    private Vector2 _planOrigin;
    private float _planUnits = 1f;

    private void Add(Vector3 p, Vector3 n)
    {
        if (_planCoords)
            Wall = (new Vector2(p.X, p.Y) - _planOrigin) / MathF.Max(_planUnits, 1e-4f);
        _vertices.Add(p.X); _vertices.Add(p.Y); _vertices.Add(p.Z);
        _vertices.Add(n.X); _vertices.Add(n.Y); _vertices.Add(n.Z);
        _vertices.Add(Ground);
        _vertices.Add(Style);
        _vertices.Add(Wall.X); _vertices.Add(Wall.Y);
    }
}
