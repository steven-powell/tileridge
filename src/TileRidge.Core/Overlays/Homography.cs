using SkiaSharp;

namespace TileRidge.Overlays;

/// <summary>
/// The 3x3 transform that takes four points to four other points.
///
/// <para>Skia's matrix is already perspective-capable - it has the two projective terms - but
/// nothing in SkiaSharp builds one from a pair of quadrilaterals, and a picture pinned to the
/// ground by four arbitrary corners needs exactly that. Eight unknowns, eight equations, solved
/// by elimination.</para>
/// </summary>
internal static class Homography
{
    /// <summary>
    /// The transform taking <paramref name="src"/> to <paramref name="dst"/>, corner for corner.
    /// False when the four points are degenerate - all on a line, or two in the same place -
    /// which has no transform rather than a bad one.
    /// </summary>
    public static bool TryBuild(SKPoint[] src, SKPoint[] dst, out SKMatrix matrix)
    {
        matrix = SKMatrix.Identity;
        if (src.Length != 4 || dst.Length != 4) return false;

        // For each corner, x' = (ax + by + c) / (gx + hy + 1) and likewise for y', which
        // rearranges into two linear equations in the eight unknowns a..h.
        var a = new double[8, 9];
        for (var i = 0; i < 4; i++)
        {
            double x = src[i].X, y = src[i].Y, u = dst[i].X, v = dst[i].Y;
            a[i * 2, 0] = x; a[i * 2, 1] = y; a[i * 2, 2] = 1;
            a[i * 2, 6] = -x * u; a[i * 2, 7] = -y * u; a[i * 2, 8] = u;

            a[i * 2 + 1, 3] = x; a[i * 2 + 1, 4] = y; a[i * 2 + 1, 5] = 1;
            a[i * 2 + 1, 6] = -x * v; a[i * 2 + 1, 7] = -y * v; a[i * 2 + 1, 8] = v;
        }

        // Gauss-Jordan with partial pivoting.
        for (var col = 0; col < 8; col++)
        {
            var pivot = col;
            for (var r = col + 1; r < 8; r++)
                if (Math.Abs(a[r, col]) > Math.Abs(a[pivot, col])) pivot = r;
            if (Math.Abs(a[pivot, col]) < 1e-12) return false;

            if (pivot != col)
                for (var c = col; c < 9; c++) (a[col, c], a[pivot, c]) = (a[pivot, c], a[col, c]);

            var d = a[col, col];
            for (var c = col; c < 9; c++) a[col, c] /= d;

            for (var r = 0; r < 8; r++)
            {
                if (r == col) continue;
                var f = a[r, col];
                if (f == 0) continue;
                for (var c = col; c < 9; c++) a[r, c] -= f * a[col, c];
            }
        }

        for (var i = 0; i < 8; i++)
            if (double.IsNaN(a[i, 8]) || double.IsInfinity(a[i, 8])) return false;

        matrix = new SKMatrix(
            (float)a[0, 8], (float)a[1, 8], (float)a[2, 8],
            (float)a[3, 8], (float)a[4, 8], (float)a[5, 8],
            (float)a[6, 8], (float)a[7, 8], 1f);
        return true;
    }
}
