using Mapsui;
using TileRidge.Scene;
using TileRidge.Terrain;

namespace TileRidge.Render;

/// <summary>Everything the camera is doing on one frame of a tour.</summary>
/// <param name="Position">Where the camera is centred, in Mercator units.</param>
/// <param name="BearingDegrees">Which way it faces, clockwise from north.</param>
/// <param name="PitchDegrees">The tilt the leg asked for, or null to leave it alone.</param>
/// <param name="ResolutionUnits">The scale the leg asked for, or null to leave it alone.</param>
/// <param name="LegIndex">Which leg of the tour this is.</param>
/// <param name="SecondsIntoLeg">How far into that leg, in seconds of video.</param>
/// <param name="Title">Words for the middle of the frame, or null.</param>
/// <param name="TitleOpacity">How solid they are, 0 to 1, from the fade.</param>
/// <param name="TitleSize">How big they are, as a multiple of the usual size.</param>
public readonly record struct TourState(
    MPoint Position,
    double BearingDegrees,
    double? PitchDegrees,
    double? ResolutionUnits,
    int LegIndex,
    double SecondsIntoLeg,
    string? Title,
    double TitleOpacity,
    double TitleSize);

/// <summary>One leg of a tour: a line to fly, or a place to hold over.</summary>
public sealed class TourLeg
{
    /// <summary>The line being flown; null for a leg that holds over one place.</summary>
    public CameraPath? Path { get; init; }

    /// <summary>Where a holding leg sits. Ignored when there is a path.</summary>
    public MPoint Anchor { get; init; } = new(0, 0);

    public LegDirections Directions { get; init; } = LegDirections.None;

    /// <summary>A name for the log, so a mistyped property shows up as a missing number.</summary>
    public string? Label { get; init; }

    /// <summary>Filled in by the tour once it knows how the running time is shared out.</summary>
    public double Seconds { get; internal set; }

    public MPoint Start => Path?.At(0).Position ?? Anchor;
}

/// <summary>
/// A flight made of one or more legs, flown in file order.
///
/// One leg is the ordinary case: a drawn or recorded path, and the tour behaves exactly as the
/// path does. Several legs let one file hold a tour of places too far apart to fly between. A
/// continental hop at a zoom that shows buildings moves several frame widths per frame, so the
/// view strobes, no tile is ever reused and nothing settles; cutting instead is the honest way
/// to show more than one city in a single video.
///
/// Legs get equal time unless the file says otherwise. A tour file is drawn by hand and its
/// lines end up whatever length they end up; sharing the running time equally means each place
/// is on screen as long as the next, however long its line happens to be.
///
/// A leg's bearing never looks into its neighbour: <see cref="CameraPath.At"/> takes its chord
/// from within one leg and clamps it at that leg's ends, so the heading at a cut comes from the
/// place being left or the place being arrived at, never from the line between them.
///
/// Everything here is a function of one number — how far through the video we are — and never of
/// what the frame before left behind. Both loops that move the camera, the warm-up and the
/// recording, ask the same question and get the same answer, which is the only reason a tour that
/// changes tilt or scale loads the right ground before it is recorded.
/// </summary>
public sealed class CameraTour
{
    private readonly TourLeg[] _legs;
    private readonly double[] _startSeconds;

    /// <param name="legs">The legs, in the order they are flown.</param>
    /// <param name="secondsWanted">
    /// What --seconds asked for, shared out among the legs that gave none of their own. Zero for
    /// no preference, which gives every such leg one second — the tour is then still paced
    /// exactly as equal shares would pace it, since what a leg gets is its share of the whole.
    /// </param>
    /// <param name="defaultPitch">The tilt to interpolate from when a leg only gives an end.</param>
    /// <param name="defaultResolutionUnits">The scale to interpolate from, in Mercator units.</param>
    /// <param name="defaultBearing">A heading to use instead of the line's own direction, if any.</param>
    public CameraTour(
        IReadOnlyList<TourLeg> legs,
        double secondsWanted = 0,
        double defaultPitch = 55,
        double defaultResolutionUnits = 0,
        double? defaultBearing = null)
    {
        if (legs.Count == 0) throw new ArgumentException("a tour needs at least one leg");
        _legs = legs.ToArray();
        DefaultPitch = defaultPitch;
        DefaultResolutionUnits = defaultResolutionUnits;
        DefaultBearing = defaultBearing;

        // How the running time is shared out.
        //
        // A leg that names its own length gets it. What is left of --seconds is split equally
        // among the rest, which is what every leg got before any of this existed — so a file
        // that names no lengths is paced exactly as it was.
        var declared = _legs.Where(l => l.Directions.Seconds is not null).Sum(l => l.Directions.Seconds!.Value);
        var silent = _legs.Count(l => l.Directions.Seconds is null);
        if (secondsWanted <= 0) secondsWanted = declared + silent;
        if (silent == 0)
        {
            foreach (var leg in _legs) leg.Seconds = leg.Directions.Seconds!.Value;
        }
        else
        {
            var left = secondsWanted - declared;
            if (left <= 0)
                throw new ArgumentException(
                    $"the legs that name their own length add up to {declared:F1}s, which leaves nothing "
                  + $"of the {secondsWanted:F1}s asked for for the {silent} that do not. Raise --seconds, "
                  + "or give every leg a seconds of its own.");
            var share = left / silent;
            foreach (var leg in _legs) leg.Seconds = leg.Directions.Seconds ?? share;
        }

        _startSeconds = new double[_legs.Length];
        double running = 0;
        for (var i = 0; i < _legs.Length; i++) { _startSeconds[i] = running; running += _legs[i].Seconds; }
        TotalSeconds = running;
    }

    public double DefaultPitch { get; }
    public double DefaultResolutionUnits { get; }
    public double? DefaultBearing { get; }

    /// <summary>How long the whole tour runs for, in seconds of video.</summary>
    public double TotalSeconds { get; }

    /// <summary>How many separate legs are flown, with a cut between each.</summary>
    public int LegCount => _legs.Length;

    /// <summary>The distance flown, not counting the jumps between legs.</summary>
    public double Length => _legs.Sum(l => l.Path?.Length ?? 0);

    public int PointCount => _legs.Sum(l => l.Path?.PointCount ?? 1);

    /// <summary>The legs, for logging what each one was understood to ask for.</summary>
    public IReadOnlyList<TourLeg> Legs => _legs;

    /// <summary>
    /// How far through the whole flight a point of one leg is.
    ///
    /// The answer always lands inside the leg that was asked about. The instant a leg ends is
    /// the next leg's first instant, so the end of a leg would otherwise be answered from the
    /// place after it — which in a tour is a continent away. Anything that measures a leg by
    /// walking it from 0 to 1 then reads one sample from somewhere else entirely, and a single
    /// such sample is enough to ruin what is built from them: it put the whole Vancouver leg of
    /// the Canada tour at the height of Mount Robson, three thousand metres above the sea it
    /// stands on, and the frames came out empty.
    /// </summary>
    public double FractionOf(int leg, double u)
    {
        if (TotalSeconds <= 0) return 0;
        leg = Math.Clamp(leg, 0, _legs.Length - 1);
        var seconds = _legs[leg].Seconds;
        var into = Math.Clamp(u, 0, 1) * seconds;
        if (leg < _legs.Length - 1) into = Math.Min(into, seconds * (1 - 1e-9));
        return (_startSeconds[leg] + into) / TotalSeconds;
    }

    /// <summary>
    /// Which frames of a flight of <paramref name="frameCount"/> belong to one leg, inclusive.
    ///
    /// Rounded inwards at both ends, so no frame is claimed by two legs and the frames returned
    /// are all genuinely over the place asked for.
    /// </summary>
    public (int First, int Last) FrameRangeOf(int leg, int frameCount)
    {
        if (frameCount <= 1) return (0, 0);
        leg = Math.Clamp(leg, 0, _legs.Length - 1);
        var first = (int)Math.Ceiling(FractionOf(leg, 0) * (frameCount - 1));
        var last = (int)Math.Floor(FractionOf(leg, 1) * (frameCount - 1));
        return (first, Math.Max(first, last));
    }

    /// <summary>How far each leg travels on the ground, in real metres. Zero for a hold.</summary>
    public IReadOnlyList<double> LegMetres() =>
        _legs.Select(l => l.Path is null
            ? 0
            : l.Path.Length / MercatorElevation.UnitsPerMetre(l.Start.Y)).ToArray();

    /// <summary>Where the camera is, and which way it is heading, a fraction of the way through.</summary>
    public (MPoint Position, double BearingDegrees) At(double fraction)
    {
        var state = StateAt(fraction);
        return (state.Position, state.BearingDegrees);
    }

    /// <summary>Everything the camera is doing, a fraction of the way through the tour.</summary>
    public TourState StateAt(double fraction)
    {
        var elapsed = Math.Clamp(fraction, 0, 1) * TotalSeconds;

        // The last leg keeps its own end: at fraction 1 this would otherwise index past the array.
        var index = _legs.Length - 1;
        for (var i = 0; i < _legs.Length; i++)
            if (elapsed < _startSeconds[i] + _legs[i].Seconds) { index = i; break; }

        var leg = _legs[index];
        var into = Math.Clamp(elapsed - _startSeconds[index], 0, leg.Seconds);
        var u = leg.Seconds <= 0 ? 0 : into / leg.Seconds;
        var paced = leg.Directions.Pace(u);

        var position = leg.Anchor;
        double heading = 0;
        if (leg.Path is not null) (position, heading) = leg.Path.At(paced);

        // A leg's own bearing beats --bearing, which in turn beats the direction the line runs
        // in: the more specific instruction wins, and the file is more specific than the command.
        var bearing = leg.Directions.Bearing ?? DefaultBearing ?? heading;
        // Counted from this leg's own first frame, so a spin starts afresh at every cut rather
        // than carrying over however much the legs before it had turned.
        bearing += leg.Directions.Spin * into;

        double? pitch = null;
        if (leg.Directions.Pitch is not null || leg.Directions.PitchTo is not null)
        {
            var from = leg.Directions.Pitch ?? DefaultPitch;
            var to = leg.Directions.PitchTo ?? from;
            pitch = from + (to - from) * paced;
        }

        double? resolution = null;
        if (leg.Directions.MetresPerPixel is not null || leg.Directions.MetresPerPixelTo is not null)
        {
            // Interpolated in real metres and converted at the latitude the camera has reached,
            // which is what holds the framing steady as a leg moves north or south.
            var unitsPerMetre = MercatorElevation.UnitsPerMetre(position.Y);
            var fallback = DefaultResolutionUnits > 0
                ? DefaultResolutionUnits / MercatorElevation.UnitsPerMetre(leg.Start.Y)
                : 0;
            var from = leg.Directions.MetresPerPixel ?? (fallback > 0 ? fallback : leg.Directions.MetresPerPixelTo!.Value);
            var to = leg.Directions.MetresPerPixelTo ?? from;
            // Geometrically, so that halving the scale looks like one steady move rather than
            // a rush at the wide end and a crawl at the close one.
            var metres = from * Math.Pow(to / from, paced);
            resolution = metres * unitsPerMetre;
        }

        // A title never outlives its own leg. Asked to stay longer than the leg lasts it would
        // otherwise be cut off mid-word by the jump to the next place, which looks like a bug in
        // the fade rather than like a number in the file being too big.
        var titleSeconds = Math.Min(leg.Directions.TitleSeconds, leg.Seconds);

        return new TourState(
            position, bearing, pitch, resolution, index, into,
            leg.Directions.Title, TitleOpacity(into, titleSeconds), leg.Directions.TitleSize);
    }

    /// <summary>
    /// How solid a leg's title is, this many seconds into the leg.
    ///
    /// It fades in, holds, and fades out, all within the time the file asked for — so a title
    /// given three seconds is gone by the third second rather than starting to leave then.
    /// </summary>
    public static double TitleOpacity(double secondsIntoLeg, double titleSeconds)
    {
        if (titleSeconds <= 0 || secondsIntoLeg < 0 || secondsIntoLeg >= titleSeconds) return 0;
        var fadeIn = Math.Min(0.45, titleSeconds * 0.2);
        var fadeOut = Math.Min(1.1, titleSeconds * 0.35);
        if (secondsIntoLeg < fadeIn) return fadeIn <= 0 ? 1 : secondsIntoLeg / fadeIn;
        var left = titleSeconds - secondsIntoLeg;
        if (left < fadeOut) return fadeOut <= 0 ? 1 : left / fadeOut;
        return 1;
    }

    /// <summary>
    /// The longest line in a set of shapes, as a tour of one leg.
    ///
    /// Longest rather than first: a GPX file often carries waypoints and a route alongside the
    /// track, and the track is the thing worth flying.
    /// </summary>
    public static CameraTour? Longest(
        IEnumerable<MapShape> shapes, double secondsWanted = 0,
        double defaultPitch = 55, double defaultResolutionUnits = 0, double? defaultBearing = null)
    {
        var list = shapes as IReadOnlyList<MapShape> ?? shapes.ToList();
        MapShape? best = null;
        double bestLength = 0;
        foreach (var shape in list)
        {
            var points = PointsOf(shape);
            if (points.Count < 2) continue;
            var length = LengthOf(points);
            if (length <= 0 || length <= bestLength) continue;
            best = shape;
            bestLength = length;
        }
        if (best is null) return null;
        return new CameraTour(
            [new TourLeg
            {
                Path = new CameraPath(PointsOf(best)),
                Directions = LegDirections.From(best),
                Label = best.Id,
            }],
            secondsWanted, defaultPitch, defaultResolutionUnits, defaultBearing);
    }

    /// <summary>
    /// Every line in a set of shapes, in the order the file lists them.
    ///
    /// A line with no length is not a leg and is skipped, so a tour file may carry pins alongside
    /// its lines — unless a pin says where the camera should point or how far above the ground it
    /// should be, in which case it becomes a leg that holds over that one spot, which is how a
    /// tour orbits a peak rather than crossing it. A title alone is not enough: pins drawn in a
    /// map editor carry one as a matter of course.
    /// </summary>
    public static CameraTour? AllLines(
        IEnumerable<MapShape> shapes, double secondsWanted = 0,
        double defaultPitch = 55, double defaultResolutionUnits = 0, double? defaultBearing = null)
    {
        var legs = new List<TourLeg>();
        foreach (var shape in shapes)
        {
            var directions = LegDirections.From(shape);
            var points = PointsOf(shape);
            if (points.Count >= 2 && LengthOf(points) > 0)
            {
                legs.Add(new TourLeg
                {
                    Path = new CameraPath(points),
                    Directions = directions,
                    Label = shape.Id,
                });
            }
            else if (points.Count >= 1 && directions.AimsTheCamera)
            {
                legs.Add(new TourLeg
                {
                    Anchor = points[0],
                    Directions = directions,
                    Label = shape.Id,
                });
            }
        }
        return legs.Count == 0
            ? null
            : new CameraTour(legs, secondsWanted, defaultPitch, defaultResolutionUnits, defaultBearing);
    }

    private static IReadOnlyList<MPoint> PointsOf(MapShape shape) =>
        shape.Kind == ShapeKind.Polyline ? shape.Points : shape.OutlinePoints();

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
