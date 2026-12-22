using TileRidge.Tiles;

namespace TileRidge.Terrain;

/// <summary>
/// A decoded elevation tile: heights in metres on a regular grid covering the tile's extent.
/// Kept on the CPU because the camera and picking need to read it, not only the renderer.
/// </summary>
public sealed class HeightTile
{
    public required TileKey Key { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    /// <summary>Heights in metres, row-major, north row first (matching image rows).</summary>
    public required float[] Heights { get; init; }

    public float Min { get; private set; } = float.MaxValue;
    public float Max { get; private set; } = float.MinValue;

    public void ComputeRange()
    {
        float min = float.MaxValue, max = float.MinValue;
        foreach (var h in Heights) { if (h < min) min = h; if (h > max) max = h; }
        Min = min; Max = max;
    }

    /// <summary>
    /// Bilinear sample at normalised tile coordinates, u right and v down from the tile's
    /// north-west corner. Samples at pixel centres, so u=0 lands on the centre of the first
    /// column rather than half a pixel outside it.
    /// </summary>
    public float Sample(double u, double v)
    {
        if (Heights.Length == 0) return 0f;

        var x = Math.Clamp(u * Width - 0.5, 0, Width - 1);
        var y = Math.Clamp(v * Height - 0.5, 0, Height - 1);

        int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
        int x1 = Math.Min(x0 + 1, Width - 1), y1 = Math.Min(y0 + 1, Height - 1);
        double fx = x - x0, fy = y - y0;

        float h00 = Heights[y0 * Width + x0], h10 = Heights[y0 * Width + x1];
        float h01 = Heights[y1 * Width + x0], h11 = Heights[y1 * Width + x1];

        var top = h00 + (h10 - h00) * fx;
        var bottom = h01 + (h11 - h01) * fx;
        return (float)(top + (bottom - top) * fy);
    }
}
