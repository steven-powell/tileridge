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
    /// Ocean Drive and the streets around it, hand-authored from the imagery.
    ///
    /// The chase runs north along Ocean Drive, turns west across the island and comes back down
    /// Washington Avenue, which keeps it among the buildings rather than out over the water.
    /// </summary>
    public static readonly (double Lon, double Lat)[] ChaseRoute =
    [
        (-80.13005, 25.77270),
        (-80.13010, 25.77600),
        (-80.13015, 25.77950),
        (-80.13020, 25.78300),
        (-80.13025, 25.78650),
        (-80.13030, 25.78980),
        (-80.13240, 25.79020),
        (-80.13420, 25.79010),
        (-80.13430, 25.78700),
        (-80.13425, 25.78330),
        (-80.13420, 25.77960),
        (-80.13415, 25.77600),
        (-80.13405, 25.77300),
        (-80.13200, 25.77255),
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
    private InstanceSet? _crowd;
    private MapInstance[] _crowdCopies = [];
    private readonly double[] _crowdPhase;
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
        _crowdAlong = new double[crowd];
        _crowdSide = new double[crowd];
        var rng = new Random(20261224);
        for (var i = 0; i < crowd; i++)
        {
            _crowdAlong[i] = rng.NextDouble() * _routeLength;
            _crowdSide[i] = (rng.Next(2) == 0 ? -1 : 1) * (7 + rng.NextDouble() * 5);
            _crowdPhase[i] = rng.NextDouble() * Math.Tau;
        }
        if (crowd > 0)
        {
            _crowd = _instances.Add("crowd", meshes.Person);
            _crowdCopies = new MapInstance[crowd];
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

        if (_crowd is null) return;
        for (var i = 0; i < _crowdCopies.Length; i++)
        {
            _crowdPhase[i] += seconds * 0.6;
            var along = (_crowdAlong[i] + Math.Sin(_crowdPhase[i]) * 9 + _routeLength) % _routeLength;
            var (x, y, heading) = Follow(along, _crowdSide[i]);
            _crowdCopies[i] = new MapInstance
            {
                X = x, Y = y,
                GroundMetres = _ground,
                YawDegrees = (float)(heading + (Math.Cos(_crowdPhase[i]) >= 0 ? 0 : 180)),
            };
        }
        _crowd.Set(_crowdCopies);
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
