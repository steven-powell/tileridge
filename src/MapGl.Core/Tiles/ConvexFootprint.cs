using Mapsui;

namespace MapGl.Tiles;

/// <summary>
/// The visible ground polygon, with an overlap test against tile rectangles.
/// A bounding-box test alone would pull in the big empty corners either side of a tilted
/// trapezoid, which at 45 degrees is a large share of the tiles fetched for nothing.
/// </summary>
internal readonly struct ConvexFootprint
{
    private readonly double[] _xs;
    private readonly double[] _ys;
    private readonly double _minX, _minY, _maxX, _maxY;

    public ConvexFootprint(IReadOnlyList<MPoint> points)
    {
        // The caller may hand us several overlapping quads (one per relief plane) in no particular
        // order, so take the hull rather than assuming an ordered convex ring. The separating-axis
        // test below is only valid on a convex polygon wound consistently.
        var hull = ConvexHull(points);
        _xs = new double[hull.Count];
        _ys = new double[hull.Count];
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i < hull.Count; i++)
        {
            _xs[i] = hull[i].X; _ys[i] = hull[i].Y;
            minX = Math.Min(minX, _xs[i]); maxX = Math.Max(maxX, _xs[i]);
            minY = Math.Min(minY, _ys[i]); maxY = Math.Max(maxY, _ys[i]);
        }
        _minX = minX; _minY = minY; _maxX = maxX; _maxY = maxY;
    }

    /// <summary>Monotone-chain convex hull, counter-clockwise.</summary>
    private static List<MPoint> ConvexHull(IReadOnlyList<MPoint> input)
    {
        if (input.Count < 4) return input.ToList();

        var pts = input.OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        static double Cross(MPoint o, MPoint a, MPoint b)
            => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        var hull = new List<MPoint>(pts.Count * 2);
        foreach (var p in pts)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], p) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }
        int lower = hull.Count + 1;
        for (int i = pts.Count - 2; i >= 0; i--)
        {
            var p = pts[i];
            while (hull.Count >= lower && Cross(hull[^2], hull[^1], p) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }
        hull.RemoveAt(hull.Count - 1);
        return hull.Count >= 3 ? hull : pts;
    }

    public bool IntersectsRect(double rMinX, double rMinY, double rMaxX, double rMaxY)
    {
        // Cheap reject on bounds first.
        if (rMaxX <= _minX || rMinX >= _maxX || rMaxY <= _minY || rMinY >= _maxY) return false;
        if (_xs.Length < 3) return true;

        // Separating-axis test on the polygon's edge normals; the rect's own axes are the bounds
        // check above. Both shapes are convex, so a single separating axis proves no overlap.
        for (int i = 0; i < _xs.Length; i++)
        {
            int j = (i + 1) % _xs.Length;
            double ex = _xs[j] - _xs[i], ey = _ys[j] - _ys[i];
            double nx = -ey, ny = ex;                      // edge normal
            if (nx == 0 && ny == 0) continue;

            double polyMin = double.MaxValue, polyMax = double.MinValue;
            for (int k = 0; k < _xs.Length; k++)
            {
                double p = _xs[k] * nx + _ys[k] * ny;
                polyMin = Math.Min(polyMin, p); polyMax = Math.Max(polyMax, p);
            }

            double rectMin = double.MaxValue, rectMax = double.MinValue;
            for (int c = 0; c < 4; c++)
            {
                double cx = (c == 0 || c == 3) ? rMinX : rMaxX;
                double cy = (c < 2) ? rMinY : rMaxY;
                double p = cx * nx + cy * ny;
                rectMin = Math.Min(rectMin, p); rectMax = Math.Max(rectMax, p);
            }

            if (rectMax < polyMin || rectMin > polyMax) return false;
        }
        return true;
    }
}
