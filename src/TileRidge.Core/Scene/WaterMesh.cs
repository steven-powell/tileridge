using System.Numerics;
using BruTile;
using TileRidge.Terrain;
using TileRidge.Tiles;

namespace TileRidge.Scene;

/// <summary>
/// Turns one vector tile's water polygons into a flat surface at each body's own level.
///
/// <para>Flat per body, not draped per vertex like a road. Water is level by definition, and a
/// surface that followed the heightfield would inherit both its noise - a mirror that wobbles -
/// and the chord sag across the enormous triangles an ocean ring produces. So each body is
/// sampled once, given one height, and drawn as a sheet.</para>
///
/// <para>The sea needs no sample at all: it is at sea level, which is also where the terrain is
/// clamped to, so the two agree along every coast without either knowing about the other.</para>
/// </summary>
public static class WaterMesh
{
    /// <summary>
    /// How far above its own level a sheet of water sits, in metres.
    ///
    /// Water meets land along a shore where the terrain is at the water's level by definition, so
    /// the two surfaces are coplanar there and would fight in the depth buffer along every
    /// coastline. A centimetre settles it and is far below anything a camera can resolve.
    /// </summary>
    public const double LiftMetres = 0.01;

    /// <summary>
    /// Points per axis sampled across a body to find its level. Sixteen in all, which is enough
    /// for a surface that is going to be one number whatever happens.
    /// </summary>
    private const int LevelProbe = 4;

    /// <summary>
    /// Where in the sorted samples a body's level is taken from.
    ///
    /// Low on purpose. A sample can land on the far bank of a narrow river or on an island too
    /// small to be a hole, and the median of a winding river is its banks rather than its water.
    /// Taking the lower quarter costs nothing where the samples agree - a lake bed in this
    /// elevation data is flat at the lake's surface - and keeps the sheet inside its banks where
    /// they do not.
    /// </summary>
    private const double LevelQuantile = 0.25;

    /// <summary>
    /// One band of water for the whole tile, or null when the tile has none worth drawing.
    ///
    /// <paramref name="anyMissing"/> comes back true when a body wanted an elevation sample and
    /// could not have one, which is the caller's signal to build this tile again later.
    /// </summary>
    public static RoadBand[]? Build(
        IReadOnlyList<TileWater> water,
        Extent extent, int tileExtent,
        WaterOptions options,
        Func<double, double, float?>? sample,
        out bool anyMissing)
    {
        anyMissing = false;
        if (tileExtent <= 0 || water.Count == 0) return null;

        var unitsPerMetre = MercatorElevation.UnitsPerMetre(extent.CenterY);
        var mesh = new MeshBuilder
        {
            // Palette index zero, so the colour comes from the instance rather than the building
            // palette, and the variant that tells the fragment shader this is water.
            Style = (float)FacadeVariant.Water * MeshBuilder.VariantScale,
        };

        var scale = extent.Width / tileExtent;      // tile units to map units
        var triangles = 0;

        // How finely the surface is rippled, in ripples per metre, written into the wall channel
        // at build time. It rides there rather than in a uniform because there is no room for one:
        // the Vulkan push block is full at its 128-byte guaranteed limit, and a frame-wide float
        // would have to go in the palette buffer and be plumbed through three backends for a
        // setting that is the same for every sheet on the map anyway.
        //
        // Frequency and steepness together: the shader reads a slope per unit of this coordinate,
        // so scaling the coordinate up makes the ripples both smaller and steeper, which is what
        // choppier water is.
        var ripple = 0.25 + Math.Clamp(options.Chop, 0.0, 1.0);

        foreach (var body in water)
        {
            if (body.Kind == WaterKind.SwimmingPool && !options.SwimmingPools) continue;
            if (body.Outer.Length < 3) continue;

            var level = LevelOf(body, extent, tileExtent, sample, out var missing);
            if (missing) anyMissing = true;
            if (level is not { } metres) continue;

            triangles += Sheet(mesh, body, extent, tileExtent, scale, metres, unitsPerMetre, ripple);
        }

        if (triangles == 0) return null;
        return [new RoadBand(mesh.Vertices, mesh.Indices, options.Colour)];
    }

    /// <summary>Triangulates one body, holes and all, and returns how many triangles it added.</summary>
    private static int Sheet(
        MeshBuilder mesh, in TileWater body, in Extent extent, int tileExtent,
        double scale, float metres, double unitsPerMetre, double ripple)
    {
        // Tile coordinates run north to south and map coordinates run south to north, so a ring
        // wound one way in the tile is wound the other on the map. Convert first and let the
        // triangulator see what the shader will see, or every sheet is lit from underneath.
        static Vector2[] ToLocal(Vector2[] ring, in Extent extent, int tileExtent, double scale)
        {
            var result = new Vector2[ring.Length];
            for (var i = 0; i < ring.Length; i++)
                result[i] = new Vector2(
                    (float)(ring[i].X * scale),
                    (float)((tileExtent - ring[i].Y) * scale));
            return result;
        }

        // Clipped to the tile before anything else. A vector tile carries a buffer past its own
        // edge - measured at 64 units of 4096 on every side of every tile tried - so a bay that
        // crosses a tile boundary is published in both, overlapping by a strip 3% of a tile wide.
        // Opaque surfaces do not care, which is why the roads and the buildings never showed
        // this; water is translucent and does not write depth, so the strip is drawn twice and
        // blended twice, and the seam appears as a darker band lying across the water.
        var clippedOuter = ClipToTile(body.Outer, tileExtent);
        if (clippedOuter.Count < 3) return 0;

        var outer = ToLocal([.. clippedOuter], extent, tileExtent, scale);
        var holes = new List<IReadOnlyList<Vector2>>(body.Holes.Length);
        foreach (var h in body.Holes)
        {
            var clipped = ClipToTile(h, tileExtent);
            if (clipped.Count >= 3) holes.Add(ToLocal([.. clipped], extent, tileExtent, scale));
        }

        var ring = holes.Count > 0 ? MeshBuilder.BridgeHoles(outer, holes) : [.. outer];
        if (MeshBuilder.SignedArea(ring) < 0) ring.Reverse();         // counter-clockwise: normal up

        var z = (float)(LiftMetres * unitsPerMetre);
        var added = 0;
        var longest = MaxEdge * unitsPerMetre;
        foreach (var (a0, b0, c0) in MeshBuilder.Triangulate(ring))
        foreach (var (a, b, c) in Subdivide(a0, b0, c0, longest))
        {
            // Where the vertex sits on the water, in metres, for the ripple pattern. Anchored to
            // the tile rather than to the world so it is the same whole number every frame, and
            // in metres so a ripple is the same size everywhere rather than stretching with
            // latitude. The scene's own wall channel, which a flat surface has no other use for.
            mesh.Wall = new Vector2(
                (float)(a.X / unitsPerMetre * ripple), (float)(a.Y / unitsPerMetre * ripple));
            mesh.AddTriangle(
                new Vector3(a.X, a.Y, z), metres,
                new Vector3(b.X, b.Y, z), metres,
                new Vector3(c.X, c.Y, z), metres);
            added++;
        }
        return added;
    }

    /// <summary>
    /// One ring cut down to the tile's own square, by Sutherland-Hodgman against each of its
    /// four edges in turn.
    ///
    /// Convex clip region, so the algorithm is exact here and needs no general polygon
    /// intersection: a ring that leaves and re-enters comes back joined along the boundary,
    /// which is what a sheet of water wants anyway.
    /// </summary>
    private static List<Vector2> ClipToTile(Vector2[] ring, int tileExtent)
    {
        List<Vector2> current = [.. ring];
        float limit = tileExtent;

        // Each edge as (inside test, intersection along it). Order does not matter.
        for (var side = 0; side < 4 && current.Count > 0; side++)
        {
            var next = new List<Vector2>(current.Count + 4);
            for (var i = 0; i < current.Count; i++)
            {
                var a = current[i];
                var b = current[(i + 1) % current.Count];
                var da = Distance(a, side, limit);
                var db = Distance(b, side, limit);

                if (da >= 0) next.Add(a);
                // Crossing: add where it meets the edge. Both directions, so a ring that leaves
                // and comes back gets both of its crossings.
                if (da >= 0 != db >= 0)
                {
                    var t = da / (da - db);
                    next.Add(a + (b - a) * t);
                }
            }
            current = next;
        }
        return current;

        // Signed distance inside the given edge: positive in, negative out.
        static float Distance(Vector2 p, int side, float limit) => side switch
        {
            0 => p.X,
            1 => limit - p.X,
            2 => p.Y,
            _ => limit - p.Y,
        };
    }

    /// <summary>
    /// The longest edge a water triangle may have, in metres.
    ///
    /// An ocean ring triangulates into a handful of enormous slivers, and several things the
    /// scene shader does are worked out per vertex and interpolated across the triangle between
    /// them - the distance fade most visibly. Across a triangle the size of a bay that linear
    /// interpolation is nothing like the real radial distance, and the sea comes out in hard
    /// straight-edged wedges radiating from wherever the ear-clipper happened to start. Dividing
    /// to this makes about 250 triangles out of a tile of open sea, which is nothing.
    /// </summary>
    private const double MaxEdge = 400.0;

    /// <summary>
    /// One triangle divided until no edge is longer than <paramref name="longest"/>, by halving
    /// the longest edge each time. Four-way subdivision would be tidier and would also divide
    /// triangles that did not need it; this stops as soon as the shape is small enough.
    /// </summary>
    private static List<(Vector2 A, Vector2 B, Vector2 C)> Subdivide(
        Vector2 a, Vector2 b, Vector2 c, double longest)
    {
        var done = new List<(Vector2, Vector2, Vector2)>();
        var queue = new Stack<(Vector2 A, Vector2 B, Vector2 C)>();
        queue.Push((a, b, c));

        // A ceiling as well as a test, because this runs on a decode thread over whatever the
        // tile happens to contain: 20,000 triangles out of one body is already far past the
        // point where it was worth dividing, and is a cheaper answer than a tile that never
        // finishes.
        while (queue.Count > 0 && done.Count < 20_000)
        {
            var (p, q, r) = queue.Pop();
            var pq = Vector2.DistanceSquared(p, q);
            var qr = Vector2.DistanceSquared(q, r);
            var rp = Vector2.DistanceSquared(r, p);
            var worst = Math.Max(pq, Math.Max(qr, rp));
            if (worst <= longest * longest) { done.Add((p, q, r)); continue; }

            // Split the longest edge, keeping the winding: the normal comes from it.
            if (worst == pq) { var m = (p + q) * 0.5f; queue.Push((p, m, r)); queue.Push((m, q, r)); }
            else if (worst == qr) { var m = (q + r) * 0.5f; queue.Push((p, q, m)); queue.Push((p, m, r)); }
            else { var m = (r + p) * 0.5f; queue.Push((p, q, m)); queue.Push((m, q, r)); }
        }
        while (queue.Count > 0) done.Add(queue.Pop());
        return done;
    }

    /// <summary>
    /// The level a body of water sits at, in metres, or null when it cannot be told yet.
    ///
    /// The sea is answered without asking: it is at sea level. Everything else is sampled across
    /// its own area, which is why the answer is one number for the whole body rather than one per
    /// vertex - a lake is level, and a lake drawn down the slope its banks sit on is not a lake.
    /// </summary>
    private static float? LevelOf(
        in TileWater body, in Extent extent, int tileExtent,
        Func<double, double, float?>? sample, out bool missing)
    {
        missing = false;
        if (body.Kind == WaterKind.Ocean) return 0f;
        if (sample is null) return 0f;

        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (var p in body.Outer)
        {
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }

        var scale = extent.Width / tileExtent;
        var heights = new List<float>(LevelProbe * LevelProbe);
        for (var iy = 0; iy < LevelProbe; iy++)
            for (var ix = 0; ix < LevelProbe; ix++)
            {
                var tx = minX + (maxX - minX) * (ix + 0.5f) / LevelProbe;
                var ty = minY + (maxY - minY) * (iy + 0.5f) / LevelProbe;
                var worldX = extent.MinX + tx * scale;
                var worldY = extent.MinY + (tileExtent - ty) * scale;
                var h = sample(worldX, worldY);
                if (h is null) { missing = true; continue; }
                heights.Add(h.Value);
            }

        if (heights.Count == 0) return null;
        heights.Sort();
        var at = (int)Math.Clamp(Math.Round(LevelQuantile * (heights.Count - 1)), 0, heights.Count - 1);
        return heights[at];
    }
}
