using Mapsui;
using MapGl.Scene;

namespace MapGl.Render;

/// <summary>
/// A flight made of one or more <see cref="CameraPath"/> legs, flown in file order.
///
/// One leg is the ordinary case: a drawn or recorded path, and the tour behaves exactly as the
/// path does. Several legs let one file hold a tour of places too far apart to fly between. A
/// continental hop at a zoom that shows buildings moves several frame widths per frame, so the
/// view strobes, no tile is ever reused and nothing settles; cutting instead is the honest way
/// to show more than one city in a single video.
///
/// Legs get equal time rather than equal distance. A tour file is drawn by hand and its lines
/// end up whatever length they end up; sharing the running time equally means each place is on
/// screen as long as the next, however long its line happens to be.
///
/// A leg's bearing never looks into its neighbour: <see cref="CameraPath.At"/> takes its chord
/// from within one leg and clamps it at that leg's ends, so the heading at a cut comes from the
/// place being left or the place being arrived at, never from the line between them.
/// </summary>
public sealed class CameraTour
{
    private readonly CameraPath[] _legs;

    public CameraTour(IReadOnlyList<CameraPath> legs)
    {
        if (legs.Count == 0) throw new ArgumentException("a tour needs at least one leg");
        _legs = legs.ToArray();
    }

    /// <summary>How many separate lines are flown, with a cut between each.</summary>
    public int LegCount => _legs.Length;

    /// <summary>The distance flown, not counting the jumps between legs.</summary>
    public double Length => _legs.Sum(l => l.Length);

    public int PointCount => _legs.Sum(l => l.PointCount);

    /// <summary>Where the camera is, and which way it is heading, a fraction of the way through.</summary>
    public (MPoint Position, double BearingDegrees) At(double fraction)
    {
        var scaled = Math.Clamp(fraction, 0, 1) * _legs.Length;
        // The last leg keeps its own end: at fraction 1 this would otherwise index past the array.
        var leg = Math.Min((int)scaled, _legs.Length - 1);
        return _legs[leg].At(scaled - leg);
    }

    /// <summary>
    /// The longest line in a set of shapes, as a tour of one leg.
    ///
    /// Longest rather than first: a GPX file often carries waypoints and a route alongside the
    /// track, and the track is the thing worth flying.
    /// </summary>
    public static CameraTour? Longest(IEnumerable<MapShape> shapes)
    {
        var path = CameraPath.FromShapes(shapes);
        return path is null ? null : new CameraTour([path]);
    }

    /// <summary>
    /// Every line in a set of shapes, in the order the file lists them.
    ///
    /// Shapes with no length — a single point, a marker, a line whose points coincide — are not
    /// legs and are skipped, so a tour file may carry pins alongside its lines.
    /// </summary>
    public static CameraTour? AllLines(IEnumerable<MapShape> shapes)
    {
        var legs = new List<CameraPath>();
        foreach (var shape in shapes)
        {
            var points = shape.Kind == ShapeKind.Polyline ? shape.Points : shape.OutlinePoints();
            if (points.Count < 2) continue;
            if (LengthOf(points) <= 0) continue;
            legs.Add(new CameraPath(points));
        }
        return legs.Count == 0 ? null : new CameraTour(legs);
    }

    private static double LengthOf(IReadOnlyList<MPoint> points)
    {
        double total = 0;
        for (var i = 1; i < points.Count; i++)
        {
            var dx = points[i].X - points[i - 1].X;
            var dy = points[i].Y - points[i - 1].Y;
            total += Math.Sqrt(dx * dx + dy * dy);
        }
        return total;
    }
}
