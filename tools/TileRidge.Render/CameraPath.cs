using Mapsui;
using TileRidge.Scene;

namespace TileRidge.Render;

/// <summary>
/// A flight path: where the camera is at each moment, worked out from a drawn or recorded line.
///
/// The camera is placed by arc length rather than by the file's own points. A GPS track has its
/// points wherever the recorder happened to sample — bunched at a traffic light, sparse on a
/// motorway — and flying point to point would make the camera lurch exactly there.
/// </summary>
public sealed class CameraPath
{
    private readonly MPoint[] _points;
    private readonly double[] _cumulative;

    public CameraPath(IReadOnlyList<MPoint> points)
    {
        if (points.Count < 2) throw new ArgumentException("a path needs at least two points");
        _points = points.ToArray();
        _cumulative = new double[_points.Length];
        for (var i = 1; i < _points.Length; i++)
        {
            var dx = _points[i].X - _points[i - 1].X;
            var dy = _points[i].Y - _points[i - 1].Y;
            _cumulative[i] = _cumulative[i - 1] + Math.Sqrt(dx * dx + dy * dy);
        }
        if (Length <= 0) throw new ArgumentException("the path has no length: every point is the same");
    }

    public double Length => _cumulative[^1];
    public int PointCount => _points.Length;

    /// <summary>
    /// Where the camera is, and which way it is heading, a fraction of the way along.
    ///
    /// The bearing comes from a chord a little either side rather than from the segment the
    /// camera is on: on a recorded track the individual segments are short and noisy, and taking
    /// the heading from one of them makes the view jitter from frame to frame.
    /// </summary>
    public (MPoint Position, double BearingDegrees) At(double fraction)
    {
        var want = Math.Clamp(fraction, 0, 1) * Length;
        var here = PointAt(want);
        var look = Math.Max(Length * 0.02, 1e-9);
        var ahead = PointAt(Math.Min(want + look, Length));
        var behind = PointAt(Math.Max(want - look, 0));
        var dx = ahead.X - behind.X;
        var dy = ahead.Y - behind.Y;
        // Compass bearing: clockwise from north, which is what the camera takes.
        var bearing = Math.Atan2(dx, dy) * 180 / Math.PI;
        if (bearing < 0) bearing += 360;
        return (here, bearing);
    }

    private MPoint PointAt(double distance)
    {
        var lo = 1;
        var hi = _cumulative.Length - 1;
        var seg = _cumulative.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >> 1;
            if (_cumulative[mid] >= distance) { seg = mid; hi = mid - 1; }
            else lo = mid + 1;
        }
        var segLength = _cumulative[seg] - _cumulative[seg - 1];
        var t = segLength < 1e-12 ? 0 : (distance - _cumulative[seg - 1]) / segLength;
        var a = _points[seg - 1];
        var b = _points[seg];
        return new MPoint(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
    }

    /// <summary>
    /// The longest line in a set of shapes, which is what a file of one recorded path holds.
    ///
    /// Longest rather than first: a GPX file often carries waypoints and a route alongside the
    /// track, and the track is the thing worth flying.
    /// </summary>
    public static CameraPath? FromShapes(IEnumerable<MapShape> shapes)
    {
        MapShape? best = null;
        double bestLength = 0;
        foreach (var s in shapes)
        {
            var pts = s.Kind == ShapeKind.Polyline ? s.Points : s.OutlinePoints();
            if (pts.Count < 2) continue;
            double length = 0;
            for (var i = 1; i < pts.Count; i++)
            {
                var dx = pts[i].X - pts[i - 1].X;
                var dy = pts[i].Y - pts[i - 1].Y;
                length += Math.Sqrt(dx * dx + dy * dy);
            }
            if (length > bestLength) { bestLength = length; best = s; }
        }
        if (best is null || bestLength <= 0) return null;
        var chosen = best.Kind == ShapeKind.Polyline ? best.Points : best.OutlinePoints();
        return new CameraPath(chosen);
    }
}
