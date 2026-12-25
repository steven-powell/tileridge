using TileRidge.ModelFiles;
using TileRidge.Scene;

namespace TileRidge.Sample.Miami;

/// <summary>
/// Where things are in Miami, in Web Mercator map units.
/// </summary>
internal static class Places
{
    public const double EarthRadius = 6378137.0;

    public static (double X, double Y) At(double longitude, double latitude) =>
        (longitude * Math.PI / 180.0 * EarthRadius,
         EarthRadius * Math.Log(Math.Tan(Math.PI / 4 + latitude * Math.PI / 360.0)));

    /// <summary>Metres per map unit at a latitude, which Mercator stretches.</summary>
    public static double MetresPerUnit(double latitude) =>
        Math.Cos(latitude * Math.PI / 180.0);

    /// <summary>The far corners of the map this sample lets you reach.</summary>
    public static readonly (double West, double South, double East, double North) MiamiDegrees =
        (-80.230, 25.715, -80.095, 25.860);

    /// <summary>
    /// A loop of real South Beach streets.
    ///
    /// Up Ocean Drive with the park and the beach on one side, west across 15th Street, back
    /// down Collins Avenue between the hotels, and east again along 10th.
    /// </summary>
    public static readonly (double Lon, double Lat)[] ChaseRoute =
    [
        // North up Ocean Drive, west along 15th Street, south down Collins Avenue, and back
        // along 10th. Taken from the road centrelines in the vector tiles the map already
        // streams, rather than read off the imagery by eye: the first route was authored that
        // way and drove through a block of hotels and out onto the sand.
        (-80.13064, 25.78040),
        (-80.13014, 25.78268),
        (-80.12954, 25.78657),
        (-80.12957, 25.78760),
        (-80.13047, 25.78760),
        (-80.13052, 25.78728),
        (-80.13108, 25.78363),
        (-80.13115, 25.78322),
        (-80.13121, 25.78284),
        (-80.13143, 25.78178),
        (-80.13174, 25.78040),
    ];
}

/// <summary>
/// One vehicle going round the route.
/// </summary>
internal sealed class Vehicle
{
    public required string Id { get; init; }
    public required ModelMesh Mesh { get; init; }

    /// <summary>How far along the route it is, in metres.</summary>
    public double Along;

    /// <summary>Metres a second.</summary>
    public double Speed;

    /// <summary>How far to the right of the centre line it drives, so two abreast do not overlap.</summary>
    public double Offset;

    public double X, Y, Heading;
}

/// <summary>
/// Two police cars chasing two sports cars round South Beach, and the people watching.
///
/// The cars are a handful of named things that move, which is what <see cref="ModelLayer"/> is
/// for: each has an id, and each tick moves it where it is rather than removing and re-adding it.
/// The crowd is the other shape entirely - hundreds of figures that no part of the program needs
/// to name - so they go through <see cref="InstanceLayer"/> as a block of copies.
/// </summary>
internal sealed class Chase
{
    private readonly List<Vehicle> _vehicles = [];
    private readonly double[] _legLengths;
    private readonly double _routeLength;
    private readonly (double X, double Y)[] _route;

    private readonly ModelLayer _models;
    private readonly InstanceLayer _instances;
    // One set per figure, because a set is one mesh drawn many times. Three sets of two hundred
    // is three uploads a tick rather than one, and is the difference between a crowd and a
    // regiment.
    private readonly List<InstanceSet> _crowdSets = [];
    private readonly List<MapInstance[]> _crowdCopies = [];
    private readonly int[] _crowdOf = [];

    // The walkers, if a rigged figure was found: one set holding every pose of the clip, with
    // each person sorted into the pose their own stride has reached.
    private readonly AnimatedInstanceSet? _walkers;
    private MapInstance[] _walkerCopies = [];
    private float[] _walkerPhase = [];
    private readonly double[] _crowdPhase;
    private readonly double[] _crowdStep;
    private readonly double[] _crowdPace;
    private readonly float[] _crowdSize;
    private readonly ShapeColour[] _crowdColour;
    private double _walk;

    /// <summary>
    /// How far one time through the walk clip carries a person.
    ///
    /// Measured from the clip rather than guessed: CesiumMan's cycle is two seconds and covers
    /// about a metre and a half of ground at an ordinary pace. Too short and the feet skate
    /// forwards, too long and they skate backwards, and both are obvious once you look for it.
    /// </summary>
    private const double StrideMetres = 1.55;

    /// <summary>Steps a second. A person walking at an ordinary pace takes about two.</summary>
    private const double StepsPerSecond = 1.0;
    private readonly double[] _crowdAlong;
    private readonly double[] _crowdSide;
    private readonly float _ground;

    public Chase(ModelLayer models, InstanceLayer instances, Models3D meshes, float groundMetres, int crowd)
    {
        _models = models;
        _instances = instances;
        _ground = groundMetres;

        _route = [.. Places.ChaseRoute.Select(p => Places.At(p.Lon, p.Lat))];
        _legLengths = new double[_route.Length];
        var metresPerUnit = Places.MetresPerUnit(Places.ChaseRoute[0].Lat);
        for (var i = 0; i < _route.Length; i++)
        {
            var next = _route[(i + 1) % _route.Length];
            var dx = next.X - _route[i].X;
            var dy = next.Y - _route[i].Y;
            _legLengths[i] = Math.Sqrt(dx * dx + dy * dy) * metresPerUnit;
            _routeLength += _legLengths[i];
        }

        // The ones being chased, then the ones doing the chasing, a little way back.
        _vehicles.Add(new Vehicle { Id = "runner-1", Mesh = meshes.SportsCarA, Speed = 23, Offset = -2.2, Along = 0 });
        _vehicles.Add(new Vehicle { Id = "runner-2", Mesh = meshes.SportsCarB, Speed = 23, Offset = 2.2, Along = 14 });
        _vehicles.Add(new Vehicle { Id = "police-1", Mesh = meshes.PoliceCar, Speed = 22.4, Offset = -2.2, Along = -38 });
        _vehicles.Add(new Vehicle { Id = "police-2", Mesh = meshes.PoliceCar, Speed = 22.4, Offset = 2.2, Along = -54 });
        foreach (var v in _vehicles)
        {
            v.Along = (v.Along + _routeLength) % _routeLength;
            Place(v);
            _models.Add(new MapModelPlacement(v.Id, v.X, v.Y, v.Mesh, v.Heading) { GroundMetres = groundMetres });
        }

        // The crowd. Scattered along the route's pavements and drifting, because a figure that
        // never moves at all reads as scenery rather than as a person.
        _crowdPhase = new double[crowd];
        _crowdStep = new double[crowd];
        _crowdPace = new double[crowd];
        _crowdSize = new float[crowd];
        _crowdColour = new ShapeColour[crowd];
        _crowdAlong = new double[crowd];
        _crowdSide = new double[crowd];
        var rng = new Random(20261224);
        for (var i = 0; i < crowd; i++)
        {
            _crowdAlong[i] = rng.NextDouble() * _routeLength;
            _crowdSide[i] = (rng.Next(2) == 0 ? -1 : 1) * (11 + rng.NextDouble() * 6);
            _crowdPhase[i] = rng.NextDouble() * Math.Tau;
            _crowdStep[i] = rng.NextDouble();                 // nobody in step with anybody else
            // An ordinary walking pace, and half of them going the other way up the street.
            _crowdPace[i] = (rng.Next(2) == 0 ? 1 : -1) * (1.1 + rng.NextDouble() * 0.5);
            // People are not all the same height. One rigged figure otherwise reads as an army.
            _crowdSize[i] = (float)(0.92 + rng.NextDouble() * 0.16);
            // Beachwear: pale and bright, nothing too dark against the pavement.
            var shade = (float)(0.55 + rng.NextDouble() * 0.42);
            _crowdColour[i] = new ShapeColour(
                shade * (float)(0.75 + rng.NextDouble() * 0.3),
                shade * (float)(0.75 + rng.NextDouble() * 0.3),
                shade * (float)(0.75 + rng.NextDouble() * 0.3));
        }
        if (crowd > 0 && meshes.Walker is { } walking)
        {
            // Everybody walks. The static figures are not used at all when there is a rigged one:
            // a street of people who stride and a street of people who glide do not mix.
            _walkers = _instances.AddAnimated("crowd", walking);
            _walkerCopies = new MapInstance[crowd];
            _walkerPhase = new float[crowd];
            _crowdOf = new int[crowd];
        }
        else if (crowd > 0)
        {
            var people = meshes.People;
            _crowdOf = new int[crowd];
            for (var i = 0; i < crowd; i++) _crowdOf[i] = i % people.Count;
            for (var k = 0; k < people.Count; k++)
            {
                _crowdSets.Add(_instances.Add($"crowd-{k}", people[k]));
                _crowdCopies.Add(new MapInstance[_crowdOf.Count(v => v == k)]);
            }
        }
    }

    public IReadOnlyList<Vehicle> Vehicles => _vehicles;

    /// <summary>The car the camera follows.</summary>
    public Vehicle Lead => _vehicles[0];

    public void Advance(double seconds)
    {
        if (seconds <= 0) return;

        // One notification for the lot, rather than one per car.
        using (_models.BeginUpdate())
            foreach (var v in _vehicles)
            {
                v.Along = (v.Along + v.Speed * seconds) % _routeLength;
                Place(v);
                // The ground is handed over rather than looked up: South Beach is flat, and a
                // terrain lookup per car per tick is the one thing that makes moving them cost
                // anything worth measuring.
                _models.MoveTo(v.Id, v.X, v.Y, v.Heading, groundMetres: _ground);
            }

        if (_walkers is not null) { AdvanceWalkers(seconds); return; }
        if (_crowdSets.Count == 0) return;
        _walk += seconds;
        Span<int> filled = stackalloc int[_crowdSets.Count];
        for (var i = 0; i < _crowdOf.Length; i++)
        {
            _crowdPhase[i] += seconds * 0.6;
            var along = (_crowdAlong[i] + Math.Sin(_crowdPhase[i]) * 9 + _routeLength) % _routeLength;
            var (x, y, heading) = Follow(along, _crowdSide[i]);
            var which = _crowdOf[i];

            // The gait. These models have no skeleton - no joints, no weights, nothing to pose -
            // so the legs cannot swing. What a walker does besides swing its legs is rise and
            // fall on each step and roll a little from side to side, and those a whole figure
            // can do: about two steps a second, four centimetres of rise, three degrees of roll,
            // each person out of step with the next.
            var step = _walk * StepsPerSecond * Math.Tau + _crowdStep[i];
            var bob = Math.Abs(Math.Sin(step)) * 0.04;
            var roll = Math.Sin(step) * 3.0;

            _crowdCopies[which][filled[which]++] = new MapInstance
            {
                X = x, Y = y,
                GroundMetres = _ground,
                MetresAboveGround = (float)bob,
                // Facing the way they are walking, and about-face when they turn back.
                YawDegrees = (float)(heading + (Math.Cos(_crowdPhase[i]) >= 0 ? 0 : 180) + roll),
            };
        }
        for (var k = 0; k < _crowdSets.Count; k++) _crowdSets[k].Set(_crowdCopies[k]);
    }

    /// <summary>
    /// Moves the walkers and works out which pose each of them is in.
    ///
    /// The phase comes from how far the person has walked, not from the clock: a stride is a
    /// distance, so a figure whose feet are driven by time rather than by ground covered skates
    /// along with its legs going at the wrong rate. One cycle of the clip carries them one
    /// stride, and the stride is set from the clip itself.
    /// </summary>
    private void AdvanceWalkers(double seconds)
    {
        if (_walkers is null) return;
        for (var i = 0; i < _walkerCopies.Length; i++)
        {
            // Each at their own pace, and half of them the other way up the street.
            var pace = _crowdPace[i];
            _crowdAlong[i] = (_crowdAlong[i] + pace * seconds + _routeLength) % _routeLength;
            var (x, y, heading) = Follow(_crowdAlong[i], _crowdSide[i]);

            _walkerCopies[i] = new MapInstance
            {
                X = x, Y = y,
                GroundMetres = _ground,
                // Facing the way they are going. Someone walking the other way is turned round,
                // which is what the negative pace means. The figure faces north at a yaw of zero,
                // measured rather than assumed: its stride runs north-south and its toes point
                // seven degrees off north.
                YawDegrees = (float)(heading + (pace >= 0 ? 0 : 180)),
                Scale = _crowdSize[i],
                // One rigged figure, dressed differently. White would leave every one of them
                // the model's own plain grey.
                Colour = _crowdColour[i],
            };
            // Distance covered, over the stride one cycle carries them, is where in the clip
            // their feet are. Plus an offset so nobody is in step with anybody else.
            var cycles = Math.Abs(_crowdAlong[i]) / StrideMetres;
            _walkerPhase[i] = (float)((cycles + _crowdStep[i]) * _walkers.Model.DurationSeconds);
        }
        _walkers.Set(_walkerCopies, _walkerPhase);
    }

    private void Place(Vehicle v)
    {
        var (x, y, heading) = Follow(v.Along, v.Offset);
        v.X = x; v.Y = y; v.Heading = heading;
    }

    /// <summary>Where a given distance along the route is, pushed sideways by an offset.</summary>
    private (double X, double Y, double Heading) Follow(double along, double sideMetres)
    {
        along = (along % _routeLength + _routeLength) % _routeLength;
        var leg = 0;
        while (leg < _legLengths.Length - 1 && along > _legLengths[leg])
        {
            along -= _legLengths[leg];
            leg++;
        }
        var a = _route[leg];
        var b = _route[(leg + 1) % _route.Length];
        var t = _legLengths[leg] > 0 ? Math.Clamp(along / _legLengths[leg], 0, 1) : 0;
        var x = a.X + (b.X - a.X) * t;
        var y = a.Y + (b.Y - a.Y) * t;

        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length > 0) { dx /= length; dy /= length; }

        // Bearing turns the map clockwise and is the negative of a compass heading, which is why
        // this is atan2(east, north) negated rather than the other way about. A car facing the
        // wrong way down the road is the usual sign of getting it wrong.
        var heading = Math.Atan2(dx, dy) * 180 / Math.PI;

        var metresPerUnit = Places.MetresPerUnit(25.78);
        var sideUnits = sideMetres / metresPerUnit;
        // Right of the direction of travel.
        x += dy * sideUnits;
        y -= dx * sideUnits;
        return (x, y, heading);
    }
}
