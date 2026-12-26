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
        // Tenth Street is not the straight line of latitude it looks like on the imagery: its
        // centreline drifts about twenty metres north towards the west end, and a straight leg
        // between its two ends cuts the corner of the block and drives the cars through forty
        // metres of hotel. These two are read off the centreline itself.
        (-80.13174, 25.78057),
        (-80.13120, 25.78048),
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

    /// <summary>True for the two being chased, false for the two doing the chasing.</summary>
    public bool Runner { get; init; }

    /// <summary>Degrees it has spun away from the road, which a crash winds up and friction unwinds.</summary>
    public double Spin;

    /// <summary>
    /// How much further it has to go before it stops, or null if it is not stopping.
    ///
    /// A distance left rather than a place to stop at, because the place would have to be
    /// compared against a position that wraps round the loop. Written as a position, a police
    /// car whose target had wrapped past the route's start read a negative distance and was
    /// teleported onto its mark.
    /// </summary>
    public double? StopIn;

    public double X, Y, Heading;
}

/// <summary>What the sample is in the middle of.</summary>
internal enum Act
{
    /// <summary>Four cars going round the loop.</summary>
    Chase,
    /// <summary>One of them spinning to a halt, and the police braking behind it.</summary>
    Crash,
    /// <summary>The driver away on foot with the police after him.</summary>
    Pursuit,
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

    // The walkers: one set per dressed figure, each holding every pose of the cycle, with each
    // person sorted into the pose their own stride has reached. One set per figure because a set
    // is one model drawn many times, and three figures that all walk is three sets - which is
    // still three uploads a tick rather than seven hundred.
    private readonly List<AnimatedInstanceSet> _walkerSets = [];
    private readonly List<MapInstance[]> _walkerCopies = [];
    private readonly List<float[]> _walkerPhase = [];
    private readonly double[] _strideOf = [];
    private readonly double[] _crowdPhase;
    private readonly double[] _crowdStep;
    private readonly double[] _crowdPace;
    private readonly float[] _crowdSize;
    private readonly ShapeColour[] _crowdColour;
    private double _walk;

    /// <summary>Steps a second. A person walking at an ordinary pace takes about two.</summary>
    private const double StepsPerSecond = 1.0;
    private readonly double[] _crowdAlong;
    private readonly double[] _crowdSide;
    private readonly double[] _crowdLane;
    private readonly float _ground;

    // --- the crash and what follows ---

    /// <summary>Which car the camera is on. Cycling this is what the button and the key do.</summary>
    private int _focus;

    private Act _act = Act.Chase;
    private double _actSeconds;
    private Vehicle? _wreck;

    /// <summary>
    /// The driver and the two officers after him, as slots reserved on the crowd's own sets.
    ///
    /// Reserved rather than given sets of their own, which would be tidier to read and would
    /// upload a second copy of a figure's twelve poses to the card - about six megabytes each,
    /// for three people. A set draws whatever length of span it is handed, so the crowd fills
    /// the front of each array and the pursuit fills the tail when there is one.
    /// </summary>
    private readonly int _runnerSet = -1, _officerSet = -1;
    private int _runnerSlot = -1, _officerSlot = -1;

    /// <summary>How far each of the three has run, in metres along the route.</summary>
    private double _runnerAlong, _officerAlong1, _officerAlong2;

    /// <summary>Where each of them got out, and the pavement they are heading for.</summary>
    private double _fromSide, _toSide, _officerFrom1, _officerFrom2;

    /// <summary>How long it takes them to get from the car door across to the pavement.</summary>
    private const double OutOfTheCar = 1.5;

    /// <summary>Where someone who got out at <paramref name="from"/> is by now.</summary>
    private double Sideways(double along, double from)
    {
        var pavement = Pave(along, _toSide, 0.75);
        return from + (pavement - from) * Math.Clamp(_actSeconds / OutOfTheCar, 0, 1);
    }

    /// <summary>
    /// Where on the pavement a given lane is, or the old fixed band if the footprints have not
    /// arrived yet.
    /// </summary>
    private double Pave(double along, double side, double lane) =>
        _pavement?.Place(along, side, lane) ?? Math.Sign(side) * (11 + lane * 6);

    /// <summary>
    /// Metres a second on foot. About six is a fit man running, which is what both of these are.
    ///
    /// The officers are a shade quicker, so the gap closes rather than opens. It is the more
    /// interesting of the two and the more watchable: a chase where the distance grows ends with
    /// the pursuers off the back of the frame and nothing to look at but a man jogging.
    /// </summary>
    private const double RunSpeed = 5.6;
    private const double OfficerSpeed = 5.72;

    /// <summary>
    /// How much longer a running stride is than a walking one.
    ///
    /// The cycle being borrowed is a walk and there is only one of it in the donor, so a run here
    /// is that walk taking longer steps rather than a different gait: the legs still swing
    /// through a walk's arc. At a distance it reads as running because the ground goes past at
    /// running speed. Up close it would not, and an honest fix is a second clip rather than a
    /// number.
    /// </summary>
    private const double RunStride = 1.9;

    /// <summary>The fastest anybody goes on the straights, in metres per second. About 80 km/h.</summary>
    private const double TopSpeed = 23.0;

    /// <summary>What the road allows at each point of it.</summary>
    private readonly SpeedProfile _speeds;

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

        // What the road allows, corner by corner. Worked out once and shared by every car: the
        // police brake where the car in front braked because it is the corner that decides.
        _speeds = new SpeedProfile(s => PointAt(s), _routeLength, metresPerUnit, TopSpeed);

        // The ones being chased, then the ones doing the chasing, a little way back.
        _vehicles.Add(new Vehicle { Id = "runner-1", Mesh = meshes.SportsCarA, Speed = 23, Offset = -2.2, Along = 0, Runner = true });
        _vehicles.Add(new Vehicle { Id = "runner-2", Mesh = meshes.SportsCarB, Speed = 23, Offset = 2.2, Along = 14, Runner = true });
        // The police keep station rather than trailing off. They used to run half a metre a
        // second slower, which over two minutes put them seventy metres back - so a crash late
        // in a session had its officers getting out of cars that were still coming, a long way
        // behind a man they could never see.
        _vehicles.Add(new Vehicle { Id = "police-1", Mesh = meshes.PoliceCar, Speed = 23, Offset = -2.2, Along = -38 });
        _vehicles.Add(new Vehicle { Id = "police-2", Mesh = meshes.PoliceCar, Speed = 23, Offset = 2.2, Along = -54 });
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
        _crowdLane = new double[crowd];
        var rng = new Random(20261224);
        for (var i = 0; i < crowd; i++)
        {
            _crowdAlong[i] = rng.NextDouble() * _routeLength;
            // Which side of the road, and how far across its pavement. A share rather than a
            // distance, so a narrow stretch packs them in and a wide one lets them spread.
            _crowdSide[i] = rng.Next(2) == 0 ? -1 : 1;
            _crowdLane[i] = 0.12 + rng.NextDouble() * 0.82;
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
        if (crowd > 0 && meshes.Walkers.Count > 0)
        {
            // Everybody walks. The static figures are not drawn at all when there is a walk to
            // lend them: a street of people who stride and a street of people who glide do not
            // mix, and these are the same three figures either way.
            var walkers = meshes.Walkers;
            _crowdOf = new int[crowd];
            _strideOf = new double[walkers.Count];

            // Who plays whom. The officers have to be the figure in uniform or the foot chase is
            // three men in jumpers; the driver is whoever is left, and the first of them will do.
            _officerSet = meshes.OfficerWalker >= 0 && meshes.OfficerWalker < walkers.Count
                ? meshes.OfficerWalker
                : walkers.Count - 1;
            _runnerSet = Enumerable.Range(0, walkers.Count).FirstOrDefault(k => k != _officerSet);

            // The crowd is civilians. The uniform is kept back for the two who get out of the
            // police cars: a pavement where every third person is a policeman is not a pavement,
            // and once the chase is on foot it is also three officers chasing one of themselves.
            var civilians = Enumerable.Range(0, walkers.Count).Where(k => k != _officerSet).ToArray();
            if (civilians.Length == 0) civilians = [.. Enumerable.Range(0, walkers.Count)];
            for (var i = 0; i < crowd; i++) _crowdOf[i] = civilians[i % civilians.Length];

            for (var k = 0; k < walkers.Count; k++)
            {
                _walkerSets.Add(_instances.AddAnimated($"crowd-{k}", walkers[k].Model));
                var n = _crowdOf.Count(v => v == k);
                var spare = (k == _runnerSet ? 1 : 0) + (k == _officerSet ? 2 : 0);
                _walkerCopies.Add(new MapInstance[n + spare]);
                _walkerPhase.Add(new float[n + spare]);
                _strideOf[k] = walkers[k].StrideMetres;
            }
            _runnerSlot = _runnerSet >= 0 ? _crowdOf.Count(v => v == _runnerSet) : -1;
            _officerSlot = _officerSet >= 0 ? _crowdOf.Count(v => v == _officerSet) : -1;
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

    /// <summary>
    /// The flashing lights on the police cars, as lights on the map.
    ///
    /// <para>Four of them, which is every light the shaders have room for: a red and a blue on
    /// each car. They alternate rather than both burning, because what reads as a police car at
    /// a distance is not the colours but the beat.</para>
    ///
    /// <para>Lamps rather than spots -- the whole 360 degrees -- so the colour falls on the road
    /// under the car and up the fronts of the buildings either side, which is what a light bar
    /// does to a street. A spot would paint one wall and leave the rest of it dark.</para>
    /// </summary>
    public void UpdateLights(MapLightSet lights, double groundMetres)
    {
        var police = _vehicles.Where(v => !v.Runner).Take(2).ToList();
        var wanted = police.Count * 2;
        while (lights.Count > wanted) { lights.Clear(); break; }
        while (lights.Count < wanted) if (!lights.Add(default)) break;
        if (lights.Count < wanted) return;

        // Two beats a second, the two cars half a beat apart so the street never goes quiet.
        for (var i = 0; i < police.Count; i++)
        {
            var v = police[i];
            var beat = _lightClock * BeatsPerSecond + i * 0.5;
            var redOn = (beat % 1.0) < 0.5;
            // A real bar double-flashes rather than holding each colour for half a beat.
            var flash = Math.Abs(Math.Sin(beat * Math.Tau * 2));
            for (var k = 0; k < 2; k++)
            {
                var red = k == 0;
                var lit = red == redOn ? 0.35 + 0.65 * flash : 0.0;
                lights.Set(i * 2 + k, new MapLight(
                    v.X, v.Y,
                    HeightMetres: 1.9,
                    BearingDegrees: 0,
                    TiltDegrees: 90,
                    ConeDegrees: 360,
                    RangeMetres: 18,
                    Colour: red ? new ShapeColour(1.0f, 0.10f, 0.12f) : new ShapeColour(0.18f, 0.35f, 1.0f),
                    // Measured on the sample's own street at its own sun: at this strength the
                    // colour reaches the road and the first floor of the buildings and changes
                    // about a third of the frame. At twice it, three quarters of the street is
                    // tinted and six per cent of it is blown to white.
                    Intensity: lit * 1.1,
                    GroundMetres: groundMetres));
            }
        }
    }

    /// <summary>How many times a second each colour comes round.</summary>
    private const double BeatsPerSecond = 2.0;

    private double _lightClock;

    /// <summary>What the road allows, for the line on screen.</summary>
    public string Driving =>
        $"{_speeds.TopSpeed * 3.6:F0} km/h on the straights, {_speeds.Slowest * 3.6:F0} through the tightest corner";

    /// <summary>What is going on: a chase, a crash, or a man running away from one.</summary>
    public Act Act => _act;

    /// <summary>The car the camera is on.</summary>
    public Vehicle Lead => _vehicles[Math.Clamp(_focus, 0, _vehicles.Count - 1)];

    /// <summary>What the camera should be looking at, which is not always a car.</summary>
    public (double X, double Y, double Heading, string What) Focus
    {
        get
        {
            if (_act == Act.Pursuit && _runnerSlot >= 0)
            {
                var (x, y, heading) = Follow(_runnerAlong, Sideways(_runnerAlong, _fromSide));
                return (x, y, heading, "the driver, on foot");
            }
            var v = Lead;
            return (v.X, v.Y, v.Heading, v.Id);
        }
    }

    /// <summary>Puts the camera on the next car round.</summary>
    public void NextCar()
    {
        if (_vehicles.Count == 0) return;
        _focus = (_focus + 1) % _vehicles.Count;
    }

    /// <summary>
    /// Wrecks a car and starts the foot chase.
    ///
    /// <para>Whichever sports car the camera is on, or the first one if the camera happens to be
    /// on a police car: a police car crashing and then its own driver running away from itself
    /// is not the story. The other sports car carries on and is gone round the loop within a few
    /// seconds, which is what the one that got away would do.</para>
    /// </summary>
    public void Crash()
    {
        if (_act != Act.Chase) return;
        var car = Lead.Runner ? Lead : _vehicles.FirstOrDefault(v => v.Runner);
        if (car is null) return;

        _wreck = car;
        _act = Act.Crash;
        _actSeconds = 0;
        const double slide = 34;
        car.StopIn = slide;

        // Where the police pull up. Worked out as the distance each of them still has to run,
        // measured the way round the loop they are actually going, so pressing the button after
        // the cars have been round a few times gives the same picture as pressing it at once.
        //
        // Twelve and twenty metres back: far enough not to drive through the wreck, close enough
        // that the two who get out are in the same shot as the man they are chasing. At thirty
        // they are a pair of specks behind the camera for the whole chase.
        var behind = 12.0;
        foreach (var police in _vehicles.Where(v => !v.Runner))
        {
            var ahead = ((car.Along + slide - police.Along) % _routeLength + _routeLength) % _routeLength;
            police.StopIn = Math.Max(2, ahead - behind);
            behind += 8;
        }
        // The camera goes to the car that is about to spin, wherever it was.
        _focus = _vehicles.IndexOf(car);
    }

    /// <summary>Puts the cars back on the road and everyone back in them.</summary>
    public void Reset()
    {
        _act = Act.Chase;
        _actSeconds = 0;
        _wreck = null;
        foreach (var v in _vehicles)
        {
            v.StopIn = null;
            v.Spin = 0;
            v.Speed = _speeds.At(v.Along);
        }
        _focus = 0;
    }

    /// <summary>
    /// Moves everything on by a tick.
    /// </summary>
    /// <param name="seconds">How long since the last one.</param>
    /// <param name="camX">Where the camera is, for leaving the far half of the crowd out.</param>
    /// <param name="camY">As <paramref name="camX"/>.</param>
    public void Advance(double seconds, double camX, double camY)
    {
        if (seconds <= 0) return;
        _camX = camX;
        _camY = camY;

        if (_act != Act.Chase) _actSeconds += seconds;
        _lightClock += seconds;

        // One notification for the lot, rather than one per car.
        using (_models.BeginUpdate())
            foreach (var v in _vehicles)
            {
                Drive(v, seconds);
                Place(v);
                // The ground is handed over rather than looked up: South Beach is flat, and a
                // terrain lookup per car per tick is the one thing that makes moving them cost
                // anything worth measuring.
                _models.MoveTo(v.Id, v.X, v.Y, v.Heading + v.Spin, groundMetres: _ground);
            }

        // Everybody out - but only once every car has actually stopped. Going on the wreck alone
        // had the officers stepping out of police cars that were still doing twenty.
        if (_act == Act.Crash && _wreck is { } w && _runnerSlot >= 0
            && _vehicles.All(v => v.StopIn is null || v.Speed <= 0.02))
        {
            _act = Act.Pursuit;
            _actSeconds = 0;
            var police = _vehicles.Where(v => !v.Runner).ToList();

            // Each of them starts at the door of their own car, and takes a second and a half to
            // get across to the pavement. Starting them all on the kerb had three men appear out
            // of thin air twelve metres from the cars they were supposed to be getting out of.
            _runnerAlong = w.Along;
            _fromSide = w.Offset;
            _toSide = w.Offset < 0 ? -12 : 12;
            _officerAlong1 = police.Count > 0 ? police[0].Along : w.Along - 12;
            _officerAlong2 = police.Count > 1 ? police[1].Along : w.Along - 20;
            _officerFrom1 = police.Count > 0 ? police[0].Offset : _toSide;
            _officerFrom2 = police.Count > 1 ? police[1].Offset : _toSide;
        }

        if (_act == Act.Pursuit)
        {
            _runnerAlong += RunSpeed * seconds;
            _officerAlong1 += OfficerSpeed * seconds;
            _officerAlong2 += OfficerSpeed * seconds;
            // Close on him, but do not run through him.
            _officerAlong1 = Math.Min(_officerAlong1, _runnerAlong - 2.2);
            _officerAlong2 = Math.Min(_officerAlong2, _runnerAlong - 4.4);
        }

        if (_walkerSets.Count > 0) { AdvanceWalkers(seconds); return; }
        if (_crowdSets.Count == 0) return;
        _walk += seconds;
        Span<int> filled = stackalloc int[_crowdSets.Count];
        for (var i = 0; i < _crowdOf.Length; i++)
        {
            _crowdPhase[i] += seconds * 0.6;
            var along = (_crowdAlong[i] + Math.Sin(_crowdPhase[i]) * 9 + _routeLength) % _routeLength;
            var (x, y, heading) = Follow(along, Pave(along, _crowdSide[i], _crowdLane[i]));
            if (!InSight(x, y)) continue;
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
        for (var k = 0; k < _crowdSets.Count; k++)
            _crowdSets[k].Set(_crowdCopies[k].AsSpan(0, filled[k]));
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
        if (_walkerSets.Count == 0) return;

        // Where everybody is, every frame: it is cheap arithmetic and it keeps the camera's
        // aim smooth. What is throttled is writing them to the card.
        for (var i = 0; i < _crowdOf.Length; i++)
            _crowdAlong[i] = (_crowdAlong[i] + _crowdPace[i] * seconds + _routeLength) % _routeLength;

        _crowdClock += seconds;
        if (_act != Act.Pursuit && _crowdClock < 1.0 / CrowdHertz) return;
        _crowdClock = 0;

        Span<int> filled = stackalloc int[_walkerSets.Count];
        for (var i = 0; i < _crowdOf.Length; i++)
        {
            var pace = _crowdPace[i];
            var side = Pave(_crowdAlong[i], _crowdSide[i], _crowdLane[i]);
            var (x, y, heading) = Follow(_crowdAlong[i], side);
            if (!InSight(x, y)) continue;         // still walking, simply not drawn
            var which = _crowdOf[i];
            var at = filled[which]++;

            _walkerCopies[which][at] = new MapInstance
            {
                X = x, Y = y,
                GroundMetres = _ground,
                // Facing the way they are going. Someone walking the other way is turned round,
                // which is what the negative pace means. The figure faces north at a yaw of zero,
                // which the library's own importer guarantees and the walk fitting measures again
                // off the soles of the feet.
                YawDegrees = (float)(heading + (pace >= 0 ? 0 : 180)),
                Scale = _crowdSize[i],
                // White, which leaves every part its own colour.
                //
                // These figures are dressed: their suits and skin and shoes come out of the
                // model's own texture as a dozen flat-coloured parts, and the instance colour
                // multiplies into every one of them. A tint here would put the same wash over a
                // man's face, his shirt and his shoes alike. The crowd is varied by height
                // instead, and by being three different men rather than one.
                Colour = new ShapeColour(1f, 1f, 1f),
            };
            // Distance covered, over the stride one cycle carries them, is where in the cycle
            // their feet are. Plus an offset so nobody is in step with anybody else.
            var cycles = Math.Abs(_crowdAlong[i]) / _strideOf[which];
            _walkerPhase[which][at] =
                (float)((cycles + _crowdStep[i]) * _walkerSets[which].Model.DurationSeconds);
        }
        // The three on foot, into whatever slots the crowd has not filled. Written at the end of
        // what is in use rather than at a fixed index, because the crowd's length now depends on
        // how much of it is in sight: a fixed index would leave a gap of stale copies between
        // the crowd and the chase, and those would be drawn.
        //
        // Nothing is uploaded for them when there is no chase on - a set draws the length of
        // span it is handed, and the crowd's own length is all it gets.
        var used = new int[_walkerSets.Count];
        for (var k = 0; k < _walkerSets.Count; k++) used[k] = filled[k];
        if (_act == Act.Pursuit)
        {
            if (_runnerSet >= 0)
                used[_runnerSet] = Afoot(_runnerSet, used[_runnerSet], _runnerAlong, Sideways(_runnerAlong, _fromSide), 1.0f);
            if (_officerSet >= 0)
            {
                used[_officerSet] = Afoot(_officerSet, used[_officerSet],
                    _officerAlong1, Sideways(_officerAlong1, _officerFrom1) * 0.92, 1.02f);
                used[_officerSet] = Afoot(_officerSet, used[_officerSet],
                    _officerAlong2, Sideways(_officerAlong2, _officerFrom2) * 1.08, 0.99f);
            }
        }

        for (var k = 0; k < _walkerSets.Count; k++)
            _walkerSets[k].Set(
                _walkerCopies[k].AsSpan(0, used[k]),
                _walkerPhase[k].AsSpan(0, used[k]));
    }

    /// <summary>
    /// Puts one of the three on foot into its reserved slot, and says how much of the set is now
    /// in use.
    ///
    /// Running, not walking: the stride is lengthened rather than the cycle hurried, because a
    /// cycle played fast enough to cover ground at a run turns the legs over about twice as
    /// often as a person's ever do, which reads as scurrying. Long steps at the right rate is
    /// the closer of the two wrong answers available from one walk clip.
    /// </summary>
    private int Afoot(int set, int slot, double along, double side, float size)
    {
        if (slot >= _walkerCopies[set].Length) return slot;
        var (x, y, heading) = Follow(along, side);
        _walkerCopies[set][slot] = new MapInstance
        {
            X = x, Y = y,
            GroundMetres = _ground,
            YawDegrees = (float)heading,
            Scale = size,
            Colour = new ShapeColour(1f, 1f, 1f),
        };
        var cycles = Math.Abs(along) / (_strideOf[set] * RunStride);
        _walkerPhase[set][slot] = (float)(cycles * _walkerSets[set].Model.DurationSeconds);
        return slot + 1;
    }

    /// <summary>
    /// Moves a car along the route, or brings it to a halt where it was told to.
    ///
    /// <para>A car that is braking is slowed by how far it has left rather than by the clock, so
    /// it stops where it was aimed instead of wherever it happened to be when the timer ran out.
    /// The one that is spinning also keeps turning, with the spin winding down as the speed
    /// does: a car that has lost traction turns fastest while it is still moving.</para>
    /// </summary>
    private void Drive(Vehicle v, double seconds)
    {
        if (v.StopIn is { } left)
        {
            if (left <= 0.02) v.Speed = 0;
            else
            {
                // Stopping distance, turned round: the speed that would just reach the mark.
                var wanted = Math.Sqrt(2 * Decel * left);
                v.Speed = Math.Min(v.Speed, wanted);
                var step = Math.Min(v.Speed * seconds, left);
                v.Along = (v.Along + step) % _routeLength;
                v.StopIn = left - step;
            }
            if (v == _wreck)
            {
                // Two and a half turns by the time it stops, fastest while it is still moving,
                // which is when a car that has lost traction does spin fastest.
                v.Spin += 620 * (v.Speed / 23.0) * seconds;
            }
            return;
        }
        // Drive to what the road allows a little way ahead, not to what it allows here: a driver
        // brakes for the corner he can see, and the profile already guarantees the corner can be
        // made from this speed. Looking only at the current point makes the braking start inside
        // the corner, which is what an arcade game does and no driver does.
        var lookahead = Math.Max(8.0, v.Speed * 1.1);
        var allowed = Math.Min(_speeds.At(v.Along), _speeds.At(v.Along + lookahead));

        if (allowed > v.Speed)
            v.Speed = Math.Min(allowed, v.Speed + SpeedProfile.Accelerate * seconds);
        else
            v.Speed = Math.Max(allowed, v.Speed - SpeedProfile.Brake * 1.6 * seconds);

        v.Along = (v.Along + v.Speed * seconds) % _routeLength;
    }

    /// <summary>Where a distance along the route is, in map units. For the speed profile.</summary>
    private (double X, double Y) PointAt(double along)
    {
        var s = (along % _routeLength + _routeLength) % _routeLength;
        var leg = 0;
        while (leg < _legLengths.Length - 1 && s > _legLengths[leg]) { s -= _legLengths[leg]; leg++; }
        var a = _route[leg];
        var b = _route[(leg + 1) % _route.Length];
        var t = _legLengths[leg] > 0 ? Math.Clamp(s / _legLengths[leg], 0, 1) : 0;
        return (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
    }

    /// <summary>Metres a second a car loses while braking. A hard stop, not an emergency one.</summary>
    private const double Decel = 6.5;

    private double _camX, _camY;

    /// <summary>
    /// Where the pavement runs out, once it has been read. Null until then, and null for good if
    /// the footprints cannot be had, in which case everyone walks where they always did.
    /// </summary>
    private Pavement? _pavement;

    /// <summary>The route and its legs, for whatever wants to measure along them.</summary>
    public (double X, double Y)[] Route => _route;
    public double[] LegLengths => _legLengths;
    public double RouteLength => _routeLength;

    /// <summary>Hands over the pavement once it has been read off the building tiles.</summary>
    public void UsePavement(Pavement pavement) => _pavement = pavement;

    /// <summary>
    /// How far from the camera a person is still worth drawing, in metres.
    ///
    /// The route is a kilometre and a half round and the camera sees a couple of hundred metres
    /// of it, so most of the crowd is behind the camera or round a corner. Leaving them out is
    /// the difference between a frame the card can keep up with and one it cannot: measured over
    /// South Beach with seven hundred figures of nineteen thousand triangles in twelve parts
    /// each, 178 ms a frame with all of them against 42 ms with none.
    ///
    /// They keep walking either way - it is only the drawing that is skipped - so nobody
    /// teleports when the camera comes round to them.
    /// </summary>
    private double CrowdSightMetres => _act == Act.Pursuit ? 90 : 170;

    /// <summary>
    /// How many times a second the crowd is written to the card.
    ///
    /// <para>Not sixty. Each set's instances are rebuilt and re-uploaded whenever the set is
    /// refilled, once per part, so refilling the crowd every frame is the single most expensive
    /// thing this sample does: measured over South Beach, the crowd cost 96 ms a frame against
    /// the trees' 2.4 ms, for fewer objects.</para>
    ///
    /// <para>Twenty is enough because of how little a walker moves between two of them: at an
    /// ordinary 1.2 m/s that is six centimetres, about two pixels at the range the chase camera
    /// sits at, and the walk itself only changes pose every sixteen centimetres.</para>
    ///
    /// <para>The chase on foot is drawn every frame regardless. The man being followed moves
    /// nearly five times as fast and the camera is locked to him, so a twentieth of a second of
    /// his movement is a jump the eye goes straight to.</para>
    /// </summary>
    private const double CrowdHertz = 20;
    private double _crowdClock;

    /// <summary>Whether a point is near enough the camera to be worth putting in a buffer.</summary>
    private bool InSight(double x, double y)
    {
        var metresPerUnit = Places.MetresPerUnit(25.78);
        var reach = CrowdSightMetres / metresPerUnit;
        var dx = x - _camX;
        var dy = y - _camY;
        return dx * dx + dy * dy <= reach * reach;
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
