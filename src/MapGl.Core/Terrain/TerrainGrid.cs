namespace MapGl.Terrain;

/// <summary>
/// The shared tile mesh: an N x N grid of quads with a one-vertex skirt ring around it.
///
/// Skirt vertices sit at the same horizontal position as the edge they duplicate but are pushed
/// down, forming a wall around each tile. Neighbouring tiles are drawn at different detail levels
/// by design, so their edge vertices do not line up; without the wall, the mismatch shows as a
/// crack straight through to the sky.
///
/// One instance serves every tile: only per-vertex heights differ.
/// </summary>
public sealed class TerrainGrid
{
    public int Resolution { get; }
    /// <summary>Vertices per edge including the skirt ring.</summary>
    public int Span { get; }
    public int VertexCount => Span * Span;

    /// <summary>Interleaved (u, v, isSkirt) per vertex. u runs east, v runs north, both 0..1.</summary>
    public float[] Vertices { get; }
    public ushort[] Indices { get; }

    public TerrainGrid(int resolution)
    {
        Resolution = Math.Clamp(resolution, 2, 128);
        Span = Resolution + 3;                   // interior grid plus one skirt ring each side

        Vertices = new float[Span * Span * 3];
        var indices = new List<ushort>((Span - 1) * (Span - 1) * 6);

        for (int j = 0; j < Span; j++)
        {
            float v = Math.Clamp(j - 1, 0, Resolution) / (float)Resolution;
            for (int i = 0; i < Span; i++)
            {
                float u = Math.Clamp(i - 1, 0, Resolution) / (float)Resolution;
                bool skirt = i == 0 || j == 0 || i == Span - 1 || j == Span - 1;
                int o = (j * Span + i) * 3;
                Vertices[o] = u;
                Vertices[o + 1] = v;
                Vertices[o + 2] = skirt ? 1f : 0f;
            }
        }

        for (int j = 0; j < Span - 1; j++)
            for (int i = 0; i < Span - 1; i++)
            {
                ushort a = (ushort)(j * Span + i);
                ushort b = (ushort)(j * Span + i + 1);
                ushort c = (ushort)((j + 1) * Span + i + 1);
                ushort d = (ushort)((j + 1) * Span + i);
                indices.Add(a); indices.Add(b); indices.Add(c);
                indices.Add(a); indices.Add(c); indices.Add(d);
            }

        Indices = indices.ToArray();
    }

    /// <summary>Floats per vertex in a built buffer: height, then the two slope components.</summary>
    public const int Stride = 3;

    /// <summary>
    /// Per-vertex height in metres and surface slope for one tile, sampled from its elevation
    /// source. Skirt vertices take the values of the edge they duplicate; the shader lowers them.
    ///
    /// Layout is (height, dh/du, dh/dv) per vertex, where u runs east and v north across the
    /// *tile*, both 0..1. Keeping the slope in those units rather than baking a finished normal
    /// is what lets exaggeration stay a draw-time uniform: the shader scales both the height and
    /// the slope by the same factor, so moving the exaggeration slider re-lights the terrain
    /// without rebuilding a single mesh.
    /// </summary>
    public float[] BuildHeights(in HeightSource source)
    {
        var data = new float[VertexCount * Stride];
        var tile = source.Tile;
        var clamp = source.Clamp;        // copied out: `in` parameters cannot be captured
        var scale = source.Scale;
        var near = source.Neighbours;

        // Sampling is bilinear about pixel centres, so these are the limits where Sample still
        // moves. Differencing beyond them would divide by a span that was never covered. Where a
        // neighbour is resident the difference may cross the edge instead, so the limit opens up
        // on that side.
        // One DEM pixel. Anything smaller just measures the slope of a bilinear facet, which past
        // imagery level 18 — where mesh vertices are closer together than DEM pixels — shades the
        // interpolation grid rather than the ground.
        double stepU = tile.Width > 0 ? 1.0 / tile.Width : 0;
        double stepV = tile.Height > 0 ? 1.0 / tile.Height : 0;

        double texU = tile.Width > 0 ? 0.5 / tile.Width : 0;
        double texV = tile.Height > 0 ? 0.5 / tile.Height : 0;

        // Where a neighbour is resident the difference may cross the edge, and it must be allowed
        // to cross by a *full* step. Opening by only half a pixel — the neighbour's first pixel
        // centre — leaves the two sides of the boundary reading different spans: one averages two
        // of its own pixels against one of the neighbour's, the other does the reverse. Wherever
        // the ground curves, those disagree, which is the seam this is meant to remove.
        double loU = source.Neighbours.West is null ? texU : -stepU;
        double hiU = source.Neighbours.East is null ? 1.0 - texU : 1.0 + stepU;
        double loV = source.Neighbours.North is null ? texV : -stepV;
        double hiV = source.Neighbours.South is null ? 1.0 - texV : 1.0 + stepV;

        // One elevation pixel, fetched by index and crossing into a neighbouring tile when the
        // index runs off the edge. Only one axis ever leaves at a time for the slope difference;
        // at a tile's corner vertex both can, and the diagonal neighbour is not tracked, so that
        // single vertex falls back to clamping.
        // Hoisted out of the hot path below: these are read about twenty times per grid vertex,
        // and the nullable clamp was being unwrapped on every one of those.
        var tileHeights = tile.Heights;
        var tileW = tile.Width;
        var tileH = tile.Height;
        var hasClamp = clamp.HasValue;
        var clampValue = clamp ?? 0f;

        float At(int px, int py)
        {
            // The overwhelming majority of samples land inside the tile, where none of the
            // neighbour logic below applies. One unsigned compare per axis settles it.
            if ((uint)px < (uint)tileW && (uint)py < (uint)tileH)
            {
                // Written as the slow path writes it: an empty heights array reads as zero and
                // is then clamped, which is not the same as returning the clamp, once the clamp
                // is allowed to be below sea level.
                var hi = tileHeights.Length == 0 ? 0f : tileHeights[py * tileW + px];
                return hasClamp && hi < clampValue ? clampValue : hi;
            }

            var from = tile;
            if (px < 0) { if (near.West is { } w) { from = w; px += w.Width; } else px = 0; }
            else if (px >= from.Width) { if (near.East is { } e) { px -= from.Width; from = e; } else px = from.Width - 1; }

            if (py < 0) { if (near.North is { } n && ReferenceEquals(from, tile)) { from = n; py += n.Height; } else py = 0; }
            else if (py >= from.Height) { if (near.South is { } so && ReferenceEquals(from, tile)) { py -= from.Height; from = so; } else py = from.Height - 1; }

            px = Math.Clamp(px, 0, from.Width - 1);
            py = Math.Clamp(py, 0, from.Height - 1);
            var h = from.Heights.Length == 0 ? 0f : from.Heights[py * from.Width + px];
            // Clamp first: otherwise the flat sea gets shaded by the bathymetry underneath it.
            if (clamp is { } floorValue && h < floorValue) h = floorValue;
            return h;
        }

        // Bilinear sampling that is continuous across an elevation tile boundary.
        //
        // Clamping at the edge instead is what cracks the ground there: the tile on each side
        // reads its own outermost pixel centre, and those are a whole pixel apart, so the two
        // surfaces meet at different heights. At level 12 that is about 38 m of ground, which on
        // a steep slope is a step of ten metres or more — small, but the skirt covering it draws
        // a thin line down every elevation tile boundary once the ground is lit.
        float SampleClamped(double su, double sv)
        {
            double x = su * tile.Width - 0.5, y = sv * tile.Height - 0.5;
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
            double fx = x - x0, fy = y - y0;

            float h00 = At(x0, y0), h10 = At(x0 + 1, y0);
            float h01 = At(x0, y0 + 1), h11 = At(x0 + 1, y0 + 1);
            var top = h00 + (h10 - h00) * fx;
            var bottom = h01 + (h11 - h01) * fx;
            return (float)(top + (bottom - top) * fy);
        }

        for (int j = 0; j < Span; j++)
        {
            float v = Math.Clamp(j - 1, 0, Resolution) / (float)Resolution;
            for (int i = 0; i < Span; i++)
            {
                float u = Math.Clamp(i - 1, 0, Resolution) / (float)Resolution;
                // Grid v runs north; image rows run south, hence the flip.
                double su = source.U0 + u * source.Scale;
                double sv = source.V0 + (1.0 - v) * source.Scale;

                var h = SampleClamped(su, sv);

                // Difference in elevation space, over a stencil that is *slid* back inside the
                // tile at its edges rather than truncated. Truncating gives a one-pixel one-sided
                // difference against a two-pixel central one everywhere else; the two carry
                // different amounts of sampling noise, and the mismatch draws a straight line
                // along every elevation tile boundary. Sliding keeps the width constant, so the
                // edge gradient is the one a pixel inside — slightly displaced, but continuous.
                double ua = Math.Clamp(su - stepU, loU, hiU), ub = Math.Clamp(su + stepU, loU, hiU);
                double va = Math.Clamp(sv - stepV, loV, hiV), vb = Math.Clamp(sv + stepV, loV, hiV);

                double spanU = ub - ua, spanV = vb - va;
                double dhdu = spanU > 1e-12
                    ? (SampleClamped(ub, sv) - SampleClamped(ua, sv)) / spanU * scale
                    : 0.0;
                // Image v grows southward while grid v grows north, so this one is negated.
                double dhdv = spanV > 1e-12
                    ? -(SampleClamped(su, vb) - SampleClamped(su, va)) / spanV * scale
                    : 0.0;

                int o = (j * Span + i) * Stride;
                data[o] = h;
                data[o + 1] = (float)dhdu;
                data[o + 2] = (float)dhdv;
            }
        }
        return data;
    }

    /// <summary>Flat heights and zero slope, for tiles with no elevation yet or when terrain is off.</summary>
    public float[] BuildFlat() => new float[VertexCount * Stride];

    /// <summary>
    /// Height range of a built buffer, used to size the tile's skirt. Reads only the height
    /// component: letting the slope components in would size skirts by gradient.
    /// </summary>
    public static (float Min, float Max) Range(float[] data)
    {
        if (data.Length == 0) return (0, 0);
        float min = float.MaxValue, max = float.MinValue;
        for (int i = 0; i < data.Length; i += Stride)
        {
            var h = data[i];
            if (h < min) min = h;
            if (h > max) max = h;
        }
        return (min, max);
    }
}
