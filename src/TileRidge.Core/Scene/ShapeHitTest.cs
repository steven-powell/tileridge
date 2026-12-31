using Mapsui;
using TileRidge.Terrain;

namespace TileRidge.Scene;

/// <summary>
/// Which shape a point on the ground lands on.
///
/// <para>Geometry, not the depth buffer. A shape is draped on the terrain, so where it is on the
/// ground is exactly where it was put, and a hit test against the ground point under the pointer
/// is the same answer a pixel read would give - without a read-back, and without needing a frame
/// to have been drawn. The two part company only for a shape lifted off the surface by
/// <see cref="MapShape.HeightMetres"/> or stood up by <see cref="MapShape.ExtrudeMetres"/>: those
/// are hit by their footprint, not by the wall you can see.</para>
/// </summary>
public static class ShapeHitTest
{
    /// <summary>
    /// The shape at a ground point, or null. Later shapes win, because they are drawn later and
    /// so are the ones on top.
    /// </summary>
    /// <param name="shapes">The shapes to test, in the order they are drawn.</param>
    /// <param name="ground">Where to test, in world Mercator.</param>
    /// <param name="toleranceUnits">
    /// How close to an outline counts as on it, in map units. A caller working from a pointer
    /// usually wants a few pixels' worth, because a three-pixel line is hard to hit exactly.
    /// </param>
    public static MapShape? At(IReadOnlyList<MapShape> shapes, MPoint ground, double toleranceUnits, double unitScale = 1.0)
    {
        for (var i = shapes.Count - 1; i >= 0; i--)
            if (Hits(shapes[i], ground, toleranceUnits, unitScale)) return shapes[i];
        return null;
    }

    /// <summary>Every shape at a ground point, topmost first.</summary>
    public static IReadOnlyList<MapShape> AllAt(IReadOnlyList<MapShape> shapes, MPoint ground, double toleranceUnits, double unitScale = 1.0)
    {
        List<MapShape>? hits = null;
        for (var i = shapes.Count - 1; i >= 0; i--)
            if (Hits(shapes[i], ground, toleranceUnits, unitScale)) (hits ??= []).Add(shapes[i]);
        return (IReadOnlyList<MapShape>?)hits ?? [];
    }

    /// <summary>Whether one shape is under a ground point.</summary>
    public static bool Hits(MapShape shape, MPoint ground, double toleranceUnits, double unitScale = 1.0)
    {
        if (shape.Points.Count == 0) return false;
        var tolerance = Math.Max(toleranceUnits, 0);

        // A point has no extent of its own, so the tolerance is all it has to be hit by.
        if (shape.Kind == ShapeKind.Point)
            return Distance(shape.Points[0], ground) <= Math.Max(tolerance, 1e-9);

        // A circle with a radius is tested against the radius rather than against the polygon
        // the renderer draws, so the answer does not depend on how many segments that polygon has.
        if (shape.Kind == ShapeKind.Circle && shape.RadiusMetres > 0)
        {
            var radiusUnits = MercatorElevation.UnitsPerMetre(shape.Points[0].Y, unitScale) * shape.RadiusMetres;
            var d = Distance(shape.Points[0], ground);
            if (shape.Fill is not null) return d <= radiusUnits + tolerance;
            return Math.Abs(d - radiusUnits) <= Math.Max(tolerance, StrokeUnits(shape, tolerance, unitScale));
        }

        var outline = shape.OutlinePoints(circleSegments: 64, pointRadiusUnits: tolerance, unitScale: unitScale);
        if (outline.Count == 0) return false;

        var closed = shape.Kind is ShapeKind.Polygon or ShapeKind.Rectangle or ShapeKind.Circle;
        if (closed && shape.Fill is not null && Inside(outline, ground) && !InAnyHole(shape, ground))
            return true;

        if (shape.Stroke is null && shape.Fill is null) return false;
        if (shape.Stroke is null) return false;

        var reach = Math.Max(tolerance, StrokeUnits(shape, tolerance, unitScale));
        for (var i = 0; i + 1 < outline.Count; i++)
            if (SegmentDistance(outline[i], outline[i + 1], ground) <= reach) return true;
        if (closed && outline.Count > 2
            && SegmentDistance(outline[^1], outline[0], ground) <= reach) return true;
        return false;
    }

    /// <summary>Half the drawn width of the outline, in map units.</summary>
    private static double StrokeUnits(MapShape shape, double toleranceUnits, double unitScale = 1.0)
    {
        if (shape.StrokeWidthMetres is { } metres && shape.Points.Count > 0)
            return MercatorElevation.UnitsPerMetre(shape.Points[0].Y, unitScale) * metres * 0.5;
        // A width in pixels needs the zoom, which this does not have; the caller's tolerance is
        // already in pixels' worth of map units, so it stands in for it.
        return toleranceUnits;
    }

    private static bool InAnyHole(MapShape shape, MPoint p)
    {
        foreach (var hole in shape.Holes)
            if (hole.Count > 2 && Inside(hole, p)) return true;
        return false;
    }

    /// <summary>Ray cast to the east, counting crossings.</summary>
    public static bool Inside(IReadOnlyList<MPoint> ring, MPoint p)
    {
        if (ring.Count < 3) return false;
        var inside = false;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            var a = ring[i];
            var b = ring[j];
            if (a.Y > p.Y != b.Y > p.Y
                && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }

    private static double Distance(MPoint a, MPoint b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>Shortest distance from a point to a line segment.</summary>
    public static double SegmentDistance(MPoint a, MPoint b, MPoint p)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len2 = dx * dx + dy * dy;
        if (len2 <= 0) return Distance(a, p);
        var t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0, 1);
        var qx = a.X + t * dx;
        var qy = a.Y + t * dy;
        var ex = p.X - qx;
        var ey = p.Y - qy;
        return Math.Sqrt(ex * ex + ey * ey);
    }
}
