namespace TileRidge.Sample.Miami;

/// <summary>
/// How fast a car can be going at each point of the route, worked out once from the shape of the
/// road and the limits of a car.
///
/// <para>A car driven at one speed round a loop of city streets looks like a train. What makes it
/// look driven is that it is slow through the corners and quick down the straights, and that it
/// spends real time getting between the two. All three come out of the same table: the corner
/// speed is what the turn allows, the braking is what the next corner demands of the straight
/// before it, and the acceleration is what the engine can add to the corner behind.</para>
///
/// <para>A function of position, not of time, and shared by every car on the route. That is what
/// keeps the police the same number of seconds behind whatever the road is doing: they brake
/// where the car in front braked, because it is the corner that decides, not the car.</para>
/// </summary>
internal sealed class SpeedProfile
{
    /// <summary>How much sideways a passenger will put up with, in metres per second squared.</summary>
    private const double Lateral = 3.6;

    /// <summary>Getting up to speed, in metres per second squared. A road car, not a sports start.</summary>
    public const double Accelerate = 2.6;

    /// <summary>Ordinary braking, in metres per second squared. Hard braking is twice this.</summary>
    public const double Brake = 4.2;

    /// <summary>How far apart the table's entries are, in metres.</summary>
    private const double Step = 1.0;

    /// <summary>
    /// How far either side of a point the turn is measured over, in metres.
    ///
    /// <para>A route is a polyline, so its corners are infinitely sharp and the radius at a
    /// vertex is zero: measured point to point, every corner would stop the car dead. Measured
    /// across a car's length of road, a right-angle turn comes out at the radius a car really
    /// takes it at.</para>
    /// </summary>
    private const double Window = 11.0;

    private readonly double[] _limit;
    private readonly double _length;

    public double TopSpeed { get; }

    /// <summary>The speed the road allows at a distance along it.</summary>
    public double At(double along)
    {
        if (_limit.Length == 0) return TopSpeed;
        var s = (along % _length + _length) % _length;
        return _limit[Math.Clamp((int)(s / Step), 0, _limit.Length - 1)];
    }

    /// <summary>The slowest the road ever gets, for reporting.</summary>
    public double Slowest => _limit.Length == 0 ? TopSpeed : _limit.Min();

    public SpeedProfile(Func<double, (double X, double Y)> at, double length,
                        double metresPerUnit, double topSpeed)
    {
        TopSpeed = topSpeed;
        _length = length;
        var n = Math.Max(1, (int)Math.Ceiling(length / Step));
        _limit = new double[n];

        // What the turn allows, point by point.
        for (var i = 0; i < n; i++)
        {
            var s = i * Step;
            var radius = Radius(at(Wrap(s - Window, length)), at(s), at(Wrap(s + Window, length)), metresPerUnit);
            _limit[i] = Math.Min(topSpeed, Math.Sqrt(Lateral * radius));
        }

        // Then what the car can do about it. Backwards first: no point may be faster than the
        // speed from which the point after it can still be reached. Forwards second: nor faster
        // than the speed the point before it can accelerate to. Twice round, because the route
        // is a loop and the first pass has to meet itself.
        for (var lap = 0; lap < 2; lap++)
        {
            for (var k = n - 1; k >= 0; k--)
            {
                var next = _limit[(k + 1) % n];
                _limit[k] = Math.Min(_limit[k], Math.Sqrt(next * next + 2 * Brake * Step));
            }
            for (var k = 0; k < n; k++)
            {
                var prev = _limit[(k - 1 + n) % n];
                _limit[k] = Math.Min(_limit[k], Math.Sqrt(prev * prev + 2 * Accelerate * Step));
            }
        }
    }

    private static double Wrap(double s, double length) => (s % length + length) % length;

    /// <summary>
    /// The radius of the circle through three points, which is the turn they describe.
    ///
    /// Straight ahead gives no circle at all, so a degenerate triangle reports a radius big
    /// enough to mean "no limit" rather than dividing by nothing.
    /// </summary>
    private static double Radius((double X, double Y) a, (double X, double Y) b, (double X, double Y) c,
                                 double metresPerUnit)
    {
        double ax = a.X * metresPerUnit, ay = a.Y * metresPerUnit;
        double bx = b.X * metresPerUnit, by = b.Y * metresPerUnit;
        double cx = c.X * metresPerUnit, cy = c.Y * metresPerUnit;
        var ab = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        var bc = Math.Sqrt((cx - bx) * (cx - bx) + (cy - by) * (cy - by));
        var ca = Math.Sqrt((ax - cx) * (ax - cx) + (ay - cy) * (ay - cy));
        var twiceArea = Math.Abs((bx - ax) * (cy - ay) - (cx - ax) * (by - ay));
        if (twiceArea < 1e-6) return 1e6;
        return ab * bc * ca / (2 * twiceArea);
    }
}
