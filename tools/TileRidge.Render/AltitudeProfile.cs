namespace TileRidge.Render;

/// <summary>
/// What height the camera looks at, over a whole flight, worked out before the flight is recorded.
///
/// A camera placed on the ground rides every hollow and hummock it passes over. Climbing towards
/// a summit it goes up, then down a little into a bowl, then up again — and because the eye sits
/// a fixed distance behind and above the point it is looking at, the whole view pumps. Nothing
/// that actually flies does that. A drone climbing a mountain rises steadily and clears the
/// ridge; it does not dip into the dimples on the way.
///
/// So the camera is given a line rather than the ground. The line is the ground's upper envelope:
/// the lowest curve that stays above everything the camera must clear and never rises or falls
/// faster than a stated gradient. Formally it is a cone dilation — take the ground, drag a cone
/// of that gradient along it, and keep the top — followed by a smoothing pass with enough
/// headroom added first that the smoothing cannot bring it back down through the ground.
///
/// Two things fall out of it. The flight stops pumping, which is what it is for. And the camera
/// stops flying into hillsides: the ground is measured under the eye as well as under the point
/// it looks at, which is a different place entirely on a tilted view, and which is what used to
/// put a leg inside a cliff at its far end.
///
/// Every leg has its own envelope. A tour cuts between places thousands of kilometres apart, and
/// a line dragged across a cut would have one place's mountains dictating the height over the
/// next one's.
/// </summary>
public sealed class AltitudeProfile
{
    private readonly double[][] _legs;
    private readonly double[] _legStartSeconds;
    private readonly double[] _legSeconds;
    private readonly double _totalSeconds;

    private AltitudeProfile(double[][] legs, double[] legStartSeconds, double[] legSeconds, double totalSeconds)
    {
        _legs = legs;
        _legStartSeconds = legStartSeconds;
        _legSeconds = legSeconds;
        _totalSeconds = totalSeconds;
    }

    /// <summary>How many points each leg's envelope is held at.</summary>
    public int SamplesPerLeg => _legs.Length == 0 ? 0 : _legs[0].Length;

    public int LegCount => _legs.Length;

    /// <summary>The height to look at, in metres, a fraction of the way through the flight.</summary>
    public double At(double fraction)
    {
        if (_legs.Length == 0) return 0;
        var elapsed = Math.Clamp(fraction, 0, 1) * _totalSeconds;

        var index = _legs.Length - 1;
        for (var i = 0; i < _legs.Length; i++)
            if (elapsed < _legStartSeconds[i] + _legSeconds[i]) { index = i; break; }

        var leg = _legs[index];
        if (leg.Length == 1) return leg[0];
        var u = _legSeconds[index] <= 0
            ? 0
            : Math.Clamp((elapsed - _legStartSeconds[index]) / _legSeconds[index], 0, 1);

        // Read between the samples rather than snapping to the nearest: the envelope is a line
        // the camera flies along, and a staircase in it is exactly the pumping this removes.
        var position = u * (leg.Length - 1);
        var low = (int)position;
        if (low >= leg.Length - 1) return leg[^1];
        return leg[low] + (leg[low + 1] - leg[low]) * (position - low);
    }

    /// <summary>What the ground asks of the camera at one point of a leg.</summary>
    /// <param name="LookAtMetres">The terrain under the point the camera is looking at.</param>
    /// <param name="EyeMetres">The terrain under the eye, which on a tilted view is somewhere else.</param>
    /// <param name="EyeAboveLookAtMetres">How far above its target the eye sits.</param>
    public readonly record struct Demand(
        double LookAtMetres, double EyeMetres, double EyeAboveLookAtMetres);

    /// <summary>
    /// The lowest height the camera may look at, at one point, if the eye is to clear the ground
    /// under it by <paramref name="clearanceMetres"/>.
    /// </summary>
    public static double Lowest(Demand demand, double clearanceMetres) =>
        Math.Max(demand.LookAtMetres,
                 demand.EyeMetres + clearanceMetres - demand.EyeAboveLookAtMetres);

    /// <summary>
    /// Builds the envelope.
    /// </summary>
    /// <param name="tour">The flight, for its legs and their lengths.</param>
    /// <param name="legMetres">How long each leg is on the ground, in metres. Zero for a hold.</param>
    /// <param name="sample">What the ground asks, given a leg and how far through it we are.</param>
    /// <param name="samplesPerLeg">How finely each leg is measured.</param>
    /// <param name="climbGradient">The most the camera may rise or fall, per metre travelled.</param>
    /// <param name="smoothingMetres">How far the smoothing pass reaches, on the ground.</param>
    /// <param name="clearanceMetres">How far above the ground the eye must stay.</param>
    public static AltitudeProfile Build(
        CameraTour tour,
        IReadOnlyList<double> legMetres,
        Func<int, double, Demand> sample,
        int samplesPerLeg = 160,
        double climbGradient = 0.2,
        double smoothingMetres = 1200,
        double clearanceMetres = 60)
    {
        ArgumentNullException.ThrowIfNull(tour);
        ArgumentNullException.ThrowIfNull(sample);
        samplesPerLeg = Math.Max(2, samplesPerLeg);

        var legs = new double[tour.LegCount][];
        var starts = new double[tour.LegCount];
        var seconds = new double[tour.LegCount];
        double running = 0;

        for (var i = 0; i < tour.LegCount; i++)
        {
            starts[i] = running;
            seconds[i] = tour.Legs[i].Seconds;
            running += seconds[i];

            var demand = new double[samplesPerLeg];
            for (var s = 0; s < samplesPerLeg; s++)
                demand[s] = Lowest(sample(i, s / (double)(samplesPerLeg - 1)), clearanceMetres);

            var metres = i < legMetres.Count ? legMetres[i] : 0;
            var spacing = metres / (samplesPerLeg - 1);
            // A leg that holds in one place travels nowhere, so nothing may change along it: the
            // whole envelope is the one height that clears everything the camera turns to face.
            var risePerSample = spacing * climbGradient;
            var window = spacing <= 0 ? 0 : (int)Math.Round(smoothingMetres / spacing);

            legs[i] = Envelope(demand, risePerSample, window);
        }

        return new AltitudeProfile(legs, starts, seconds, running);
    }

    /// <summary>
    /// The envelope of one leg: never below <paramref name="demand"/>, never changing faster than
    /// <paramref name="risePerSample"/>, and smoothed.
    /// </summary>
    public static double[] Envelope(IReadOnlyList<double> demand, double risePerSample, int window)
    {
        ArgumentNullException.ThrowIfNull(demand);
        if (demand.Count == 0) return [];
        if (risePerSample <= 0) return Enumerable.Repeat(demand.Max(), demand.Count).ToArray();

        window = Math.Max(0, Math.Min(window, demand.Count));

        // Smoothing can only pull a line down by so much, and how much is known: a line that
        // changes by at most r a step cannot differ from its own average over w steps by more
        // than r*w/2. Lift the dilation by exactly that before smoothing and the result is still
        // above the ground afterwards — a guarantee, not a margin picked by eye.
        var headroom = risePerSample * window / 2.0;
        var lifted = new double[demand.Count];
        for (var i = 0; i < demand.Count; i++) lifted[i] = demand[i] + headroom;

        var smoothed = Smooth(Dilate(lifted, risePerSample), window);

        // Then give back whatever the headroom turned out not to need.
        //
        // The lift is sized for the worst the ground could do; over ground that is nearly level
        // the smoothing has nothing to flatten and the whole lift survives, leaving the camera a
        // hundred metres higher than it asked to be for no reason at all. Measured here: a leg
        // over Vancouver came out at 122-148 m above a sea-level city. Dropping the line by the
        // smallest gap it has anywhere keeps it above the ground everywhere — that gap is, by
        // definition, spare at every point — and takes the rest away.
        var spare = double.MaxValue;
        for (var i = 0; i < demand.Count; i++) spare = Math.Min(spare, smoothed[i] - demand[i]);
        if (spare > 0)
            for (var i = 0; i < smoothed.Length; i++) smoothed[i] -= spare;

        return smoothed;
    }

    /// <summary>
    /// Drags a cone of gradient <paramref name="risePerSample"/> along the values and keeps the
    /// top: the lowest line through them that never changes faster than that.
    /// </summary>
    public static double[] Dilate(IReadOnlyList<double> values, double risePerSample)
    {
        ArgumentNullException.ThrowIfNull(values);
        var n = values.Count;
        var result = new double[n];
        for (var i = 0; i < n; i++) result[i] = values[i];

        // Two sweeps rather than comparing every point with every other: each one carries the
        // highest demand seen so far, decayed by the gradient, which is the same answer in
        // linear time.
        for (var i = 1; i < n; i++)
            result[i] = Math.Max(result[i], result[i - 1] - risePerSample);
        for (var i = n - 2; i >= 0; i--)
            result[i] = Math.Max(result[i], result[i + 1] - risePerSample);
        return result;
    }

    /// <summary>A running average over <paramref name="window"/> samples, clamped at the ends.</summary>
    public static double[] Smooth(IReadOnlyList<double> values, int window)
    {
        ArgumentNullException.ThrowIfNull(values);
        var n = values.Count;
        if (window <= 1 || n == 0) return values.ToArray();

        var half = window / 2;
        var result = new double[n];
        for (var i = 0; i < n; i++)
        {
            double total = 0;
            var count = 0;
            for (var j = i - half; j <= i + half; j++)
            {
                total += values[Math.Clamp(j, 0, n - 1)];
                count++;
            }
            result[i] = total / count;
        }
        return result;
    }
}
