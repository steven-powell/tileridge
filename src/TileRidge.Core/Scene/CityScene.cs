using System.Numerics;
using System.Text.Json;
using TileRidge.Gl;
using TileRidge.Terrain;

namespace TileRidge.Scene;

/// <summary>
/// A district of buildings, with traffic and pedestrians moving through it.
///
/// Everything is held in metres east and north of an anchor rather than in Web Mercator. At
/// Amsterdam's coordinates a float32 steps about half a metre, which is enough to make a car
/// jitter and a wall miss its neighbour; the anchor stays in double precision and only the small
/// offset reaches the GPU.
/// </summary>
public sealed class CityScene
{
    private const double EarthRadius = 6378137.0;
    private const double HalfWorld = 20037508.342789244;

    /// <summary>
    /// A street, with the distance to each point worked out once. Walking the polyline to find
    /// its length for every mover on every frame is what made this expensive in the browser.
    /// </summary>
    private readonly record struct Street(Vector2[] Points, float[] Cumulative, float Total)
    {
        /// <summary>Ground elevation in metres at each point, filled in once elevation arrives.</summary>
        public float[] Ground { get; init; } = [];
    }

    /// <summary>A footprint kept so the mesh can be rebuilt once the ground under it is known.</summary>
    /// <param name="Style">What the building is for, where the source said. Unknown otherwise.</param>
    /// <param name="Pitched">
    /// 1 where the source said the roof is pitched, 0 where it said flat, -1 where it did not say
    /// and <see cref="RoofRules"/> decides from the footprint's shape.
    /// </param>
    private readonly record struct Footprint(Vector2[] Ring, float Height, Vector2 Centre,
                                             BuildingStyle Style = BuildingStyle.Unknown,
                                             int Pitched = -1);

    private readonly List<Street> _streets = new();
    private readonly List<Car> _cars = new();
    private readonly List<Walker> _walkers = new();
    private const int Seed = 20261217;                   // same scene every run
    private Random _random = new(Seed);

    private SceneInstance[] _carInstances = [];
    private SceneInstance[] _walkerInstances = [];

    private readonly List<Footprint> _footprints = new();
    private bool _groundResolved;
    private bool _meshDirty;

    private MeshBuilder? _buildingMesh;
    private uint _buildings, _carMesh, _personMesh;
    private uint _carBuffer, _walkerBuffer, _buildingBuffer;
    private bool _uploaded;


    public string Name { get; private set; } = "";

    /// <summary>Scene anchor in Web Mercator — the centre of the baked district.</summary>
    public (double X, double Y) Anchor { get; private set; }

    /// <summary>Map units per metre at the anchor, from the Mercator stretch at this latitude.</summary>
    public double UnitsPerMetre { get; private set; } = 1;

    /// <summary>How far the district reaches from its anchor, in metres.</summary>
    public float RadiusMetres { get; private set; }

    public int BuildingCount { get; private set; }
    /// <summary>How many roads the scene holds. Zero means there was nothing to drive on.</summary>
    public int StreetCount => _streets.Count;

    public int CarCount => _cars.Count;
    public int WalkerCount => _walkers.Count;

    /// <summary>Ground height in metres the whole district sits on. Flat districts only.</summary>
    public float GroundMetres { get; set; }

    private sealed class Car
    {
        public int Street; public float Along; public float Speed; public float Lane;
        public float R, G, B;
    }

    private sealed class Walker
    {
        public int Street; public float Along; public float Speed; public float Side;
        public float R, G, B;
    }

    /// <summary>Reads a baked district from disk, or returns null if it is not there.</summary>
    public static CityScene? TryLoad(string path, int cars = 260, int walkers = 220)
    {
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        return Load(stream, cars, walkers);
    }

    /// <summary>Reads a district baked by tools/TileRidge.BakeCity.</summary>
    public static CityScene Load(Stream json, int cars = 260, int walkers = 220)
    {
        var scene = new CityScene();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        scene.Name = root.GetProperty("name").GetString() ?? "";

        var bbox = root.GetProperty("bbox");
        double south = bbox[0].GetDouble(), west = bbox[1].GetDouble();
        double north = bbox[2].GetDouble(), east = bbox[3].GetDouble();
        var anchor = Project((west + east) * 0.5, (south + north) * 0.5);
        scene.Anchor = anchor;
        scene.UnitsPerMetre = MercatorElevation.UnitsPerMetre(anchor.Y);

        Vector2 ToLocal(double lon, double lat)
        {
            var (x, y) = Project(lon, lat);
            return new Vector2((float)((x - anchor.X) / scene.UnitsPerMetre),
                               (float)((y - anchor.Y) / scene.UnitsPerMetre));
        }

        foreach (var b in root.GetProperty("buildings").EnumerateArray())
        {
            var height = (float)b.GetProperty("h").GetDouble();
            var ring = new List<Vector2>();
            foreach (var p in b.GetProperty("r").EnumerateArray())
                ring.Add(ToLocal(p[0].GetDouble(), p[1].GetDouble()));
            if (ring.Count < 4) continue;

            var centre = Vector2.Zero;
            foreach (var v in ring) centre += v;
            centre /= ring.Count;

            // Both optional. A district baked before OverpassCity carried the tags has neither,
            // and then this reads exactly as it did: no style, and the shape rule left to decide
            // about the roof.
            var style = b.TryGetProperty("s", out var sv) && sv.TryGetInt32(out var si)
                        && si >= 0 && si <= (int)BuildingStyle.Civic
                        ? (BuildingStyle)si : BuildingStyle.Unknown;
            var pitched = b.TryGetProperty("rf", out var rv) && rv.TryGetInt32(out var ri) ? ri : -1;

            scene._footprints.Add(new Footprint(ring.ToArray(), height, centre, style, pitched));
            if (style != BuildingStyle.Unknown) scene.ClassifiedCount++;
            scene.BuildingCount++;
        }
        scene.RebuildBuildingMesh();

        foreach (var s in root.GetProperty("streets").EnumerateArray())
        {
            var line = new List<Vector2>();
            foreach (var p in s.GetProperty("r").EnumerateArray())
                line.Add(ToLocal(p[0].GetDouble(), p[1].GetDouble()));
            if (line.Count >= 2) scene._streets.Add(MakeStreet(line.ToArray()));
        }

        float far = 0;
        foreach (var f in scene._footprints)
            foreach (var v in f.Ring) far = Math.Max(far, v.Length());
        foreach (var st in scene._streets)
            foreach (var v in st.Points) far = Math.Max(far, v.Length());
        scene.RadiusMetres = far;

        scene.Populate(cars, walkers);
        return scene;
    }

    /// <summary>
    /// A scene with no buildings, built from roads that arrived with the vector tiles rather than
    /// from a baked file — which is what puts traffic anywhere in the world instead of only in
    /// the one district that ships with the samples.
    /// </summary>
    /// <param name="anchor">World Mercator the scene is measured from, normally the view centre.</param>
    /// <param name="worldStreets">Road centrelines in world Mercator.</param>
    /// <param name="radiusMetres">Roads further than this from the anchor are left out.</param>
    public static CityScene FromStreets(
        string name, (double X, double Y) anchor, IEnumerable<IReadOnlyList<Mapsui.MPoint>> worldStreets,
        int cars, int walkers, double radiusMetres)
    {
        var scene = new CityScene { Name = name };
        scene.Anchor = anchor;
        scene.UnitsPerMetre = MercatorElevation.UnitsPerMetre(anchor.Y);

        var limit = radiusMetres * radiusMetres;
        float far = 0;
        foreach (var line in worldStreets)
        {
            if (line.Count < 2) continue;
            var local = new List<Vector2>(line.Count);
            var anyInside = false;
            foreach (var p in line)
            {
                var v = new Vector2((float)((p.X - anchor.X) / scene.UnitsPerMetre),
                                    (float)((p.Y - anchor.Y) / scene.UnitsPerMetre));
                local.Add(v);
                if (v.LengthSquared() <= limit) anyInside = true;
            }
            // A road is kept whole if any of it is in range: cutting one at the circle's edge
            // would leave traffic appearing and vanishing in the middle of a straight.
            if (!anyInside) continue;
            scene._streets.Add(MakeStreet(local.ToArray()));
            foreach (var v in local) far = Math.Max(far, v.Length());
        }

        scene.RadiusMetres = far;
        scene.Populate(cars, walkers);
        return scene;
    }

    /// <summary>How many of the footprints the source's own tags identified.</summary>
    public int ClassifiedCount { get; private set; }

    /// <summary>How many were built with a pitched roof the last time the mesh was made.</summary>
    public int RoofedCount { get; private set; }

    /// <summary>
    /// Which buildings get a pitched roof, and how steep.
    ///
    /// Borrowed, not owned. The engine hands over the same <see cref="RoofRules"/> the streamed
    /// vector tiles use, so one switch drives both and a district fetched for the view is built
    /// the way the rest of the world is. Null until it is handed one, and then nothing but a
    /// source that said outright "pitched" puts a roof on anything.
    /// </summary>
    public RoofRules? Roofs
    {
        get => _roofs;
        set
        {
            if (ReferenceEquals(value, _roofs)) return;
            _roofs = value;
            RebuildBuildingMesh();
        }
    }
    private RoofRules? _roofs;

    /// <summary>Rebuilds the mesh because the roof rule changed. Called by the engine.</summary>
    internal void RebuildForRoofChange() => RebuildBuildingMesh();

    /// <summary>Extrudes every footprint into one mesh, each standing on its own ground height.</summary>
    private void RebuildBuildingMesh()
    {
        var mesh = new MeshBuilder();
        var roofed = 0;
        foreach (var f in _footprints)
        {
            mesh.Ground = GroundAt(f.Centre);
            // The baked city's rings are already in metres, so the bay and storey sizes go in
            // as metres too, and the roof rule -- which works in metres -- reads them as they are.
            var ring = new List<Vector2>(f.Ring);
            var variant = FacadeVariants.For(
                new BuildingShape(f.Height, 0, Math.Abs(MeshBuilder.SignedArea(ring)),
                    MeshBuilder.Perimeter(ring), 0),
                f.Style);
            mesh.Style = (float)f.Style % MeshBuilder.StyleCount
                       + (float)variant * MeshBuilder.VariantScale;
            mesh.BayMetres = FacadeVariants.BayMetres(variant);
            mesh.StoreyMetres = FacadeVariants.StoreyMetres(variant);

            // -1 means nothing said, so the shape rule decides; 0 means the source said flat,
            // which it is allowed to do even for a footprint the rule would have roofed.
            var roof = f.Pitched == 0 ? null : _roofs?.For(ring, f.Height, 0);
            if (roof is null && f.Pitched == 1 && _roofs is { Enabled: true })
            {
                // The source said pitched for something the rule declined -- normally because it
                // is large. Give it a shallow roof scaled to its own narrow way across rather
                // than the rule's cap, which exists to stop a tower growing a cottage roof.
                var span = Math.Sqrt(Math.Abs(MeshBuilder.SignedArea(ring)));
                var inset = (float)Math.Min(span * 0.35, 12.0);
                var pitch = _roofs?.PitchDegrees ?? 32.0;
                var height = (float)Math.Min(inset * Math.Tan(pitch * Math.PI / 180),
                                             f.Height * 0.45);
                if (height >= 0.5f && inset >= 1.5f) roof = (height, inset);
            }

            // No fallback here on purpose: AddExtrudedPolygonWithRoof puts up the flat building
            // itself on every path where it gives up, so adding one after a false return drew
            // the whole building twice, in the same place, with the second copy fighting the
            // first in the depth buffer.
            if (roof is { } r)
            {
                if (mesh.AddExtrudedPolygonWithRoof(f.Ring, 0, f.Height, r.RoofHeightMetres, r.InsetMetres))
                    roofed++;
            }
            else
                mesh.AddExtrudedPolygon(f.Ring, 0, f.Height);
        }
        RoofedCount = roofed;
        _buildingMesh = mesh;
        _meshDirty = true;
    }

    private float GroundAt(Vector2 local) => _groundSampler?.Invoke(local) ?? GroundMetres;

    private Func<Vector2, float>? _groundSampler;

    /// <summary>
    /// Works out the ground under every street vertex and every footprint, once elevation for the
    /// district has arrived. Called each frame until it succeeds, because the elevation tiles
    /// stream in like everything else.
    ///
    /// Sampling matters more than it sounds: across this district the elevation data spans about
    /// nine metres, and a car is one and a half metres tall, so a single height for the whole
    /// district buries the traffic at one end and floats it at the other.
    /// </summary>
    /// <param name="sample">World Mercator x and y to metres, or null where none is loaded yet.</param>
    public bool ResolveGround(Func<double, double, float?> sample)
    {
        if (_groundResolved) return true;

        float? Local(Vector2 v) => sample(Anchor.X + v.X * UnitsPerMetre, Anchor.Y + v.Y * UnitsPerMetre);

        bool complete = true;
        for (int i = 0; i < _streets.Count; i++)
        {
            var st = _streets[i];
            for (int j = 0; j < st.Points.Length; j++)
            {
                var h = Local(st.Points[j]);
                if (h is null) { complete = false; st.Ground[j] = GroundMetres; }
                else st.Ground[j] = h.Value;
            }
        }

        _groundSampler = v => Local(v) ?? GroundMetres;
        RebuildBuildingMesh();
        if (!complete) return false;

        _groundResolved = true;
        return true;
    }

    private static Street MakeStreet(Vector2[] points)
    {
        var cumulative = new float[points.Length];
        float total = 0;
        for (int i = 1; i < points.Length; i++)
        {
            total += Vector2.Distance(points[i - 1], points[i]);
            cumulative[i] = total;
        }
        return new Street(points, cumulative, Math.Max(total, 1f)) { Ground = new float[points.Length] };
    }

    private void Populate(int cars, int walkers)
    {
        if (_streets.Count == 0) return;

        for (int i = 0; i < cars; i++)
        {
            var c = Models.CarColours[_random.Next(Models.CarColours.Length)];
            _cars.Add(new Car
            {
                Street = _random.Next(_streets.Count),
                Along = (float)_random.NextDouble(),
                Speed = 4f + (float)_random.NextDouble() * 6f,          // 14 to 36 km/h
                Lane = _random.Next(2) == 0 ? 2.2f : -2.2f,             // one side or the other
                R = c.R, G = c.G, B = c.B,
            });
        }
        for (int i = 0; i < walkers; i++)
        {
            var c = Models.ClothingColours[_random.Next(Models.ClothingColours.Length)];
            _walkers.Add(new Walker
            {
                Street = _random.Next(_streets.Count),
                Along = (float)_random.NextDouble(),
                Speed = 0.9f + (float)_random.NextDouble() * 0.6f,      // walking pace
                // A pavement, not the middle of the block: these streets are narrow, and much
                // beyond four metres from the centreline is somebody's front room.
                Side = (_random.Next(2) == 0 ? 1 : -1) * (3.6f + (float)_random.NextDouble() * 1.2f),
                R = c.R, G = c.G, B = c.B,
            });
        }
        _carInstances = new SceneInstance[_cars.Count];
        _walkerInstances = new SceneInstance[_walkers.Count];
    }

    /// <summary>
    /// Puts every car and person back where it started. The traffic is seeded, so after this the
    /// scene advances through exactly the same motion it did the first time: that is what lets a
    /// recorded render be reproducible, and what lets two backends be compared frame for frame.
    /// </summary>
    public void ResetMovers()
    {
        var cars = _cars.Count;
        var walkers = _walkers.Count;
        _cars.Clear();
        _walkers.Clear();
        _random = new Random(Seed);
        Populate(cars, walkers);
    }

    /// <summary>Moves everything on by one frame. Returns true if anything actually moved.</summary>
    public bool Advance(double deltaSeconds)
    {
        if (deltaSeconds <= 0 || _streets.Count == 0) return false;
        var dt = (float)Math.Min(deltaSeconds, 0.1);       // a long pause must not teleport traffic

        for (int i = 0; i < _cars.Count; i++)
        {
            var car = _cars[i];
            Step(ref car.Street, ref car.Along, car.Speed * dt, out var pos, out var yaw, out var g, car.Lane);
            _carInstances[i] = new SceneInstance
            {
                EastMetres = pos.X, NorthMetres = pos.Y, UpMetres = g,
                YawRadians = yaw, Scale = 1f, Red = car.R, Green = car.G, Blue = car.B,
            };
        }
        for (int i = 0; i < _walkers.Count; i++)
        {
            var w = _walkers[i];
            Step(ref w.Street, ref w.Along, w.Speed * dt, out var pos, out var yaw, out var g, w.Side);
            _walkerInstances[i] = new SceneInstance
            {
                EastMetres = pos.X, NorthMetres = pos.Y, UpMetres = g,
                YawRadians = yaw, Scale = 1f, Red = w.R, Green = w.G, Blue = w.B,
            };
        }
        return true;
    }

    /// <summary>Advances one mover along its street, moving it to another when it runs off the end.</summary>
    private void Step(ref int streetIndex, ref float along, float metres,
                      out Vector2 position, out float yaw, out float ground, float offset)
    {
        var street = _streets[streetIndex];
        along += metres / street.Total;
        if (along >= 1f)
        {
            along -= 1f;
            streetIndex = _random.Next(_streets.Count);     // reappear on another street
            street = _streets[streetIndex];
        }

        var want = Math.Clamp(along, 0f, 1f) * street.Total;

        // Binary search the distances worked out at load, rather than walking the line again.
        var cum = street.Cumulative;
        int lo = 1, hi = cum.Length - 1, seg = cum.Length - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (cum[mid] >= want) { seg = mid; hi = mid - 1; }
            else lo = mid + 1;
        }

        var a = street.Points[seg - 1];
        var b = street.Points[seg];
        var segLength = cum[seg] - cum[seg - 1];
        var t = segLength < 1e-4f ? 0f : (want - cum[seg - 1]) / segLength;
        var dir = segLength < 1e-4f ? new Vector2(0, 1) : (b - a) / segLength;
        var side = new Vector2(dir.Y, -dir.X);             // right-hand side of travel
        position = Vector2.Lerp(a, b, Math.Clamp(t, 0, 1)) + side * offset;
        ground = float.Lerp(street.Ground[seg - 1], street.Ground[seg], Math.Clamp(t, 0, 1));
        // Models face north, and yaw turns clockwise from it.
        yaw = (float)Math.Atan2(dir.X, dir.Y);
    }

    /// <summary>Uploads the meshes. On the GL thread, once per context.</summary>
    public void CreateResources(IGlDevice device)
    {
        // The building mesh is rebuilt when the ground under the district becomes known, so an
        // upload can be needed again later, not only on the first frame.
        if (_uploaded)
        {
            if (!_meshDirty || _buildingMesh is null) return;
            device.DeleteMesh(_buildings);
            _buildings = device.CreateMesh(_buildingMesh.Vertices, _buildingMesh.Indices);
            _meshDirty = false;
            return;
        }
        // A scene built from streamed roads has no buildings at all, and must still upload its
        // cars and its people.
        if (_buildingMesh is not null)
        {
            _buildings = device.CreateMesh(_buildingMesh.Vertices, _buildingMesh.Indices);
            _meshDirty = false;
        }

        var car = Models.Car();
        _carMesh = device.CreateMesh(car.Vertices, car.Indices);
        var person = Models.Person();
        _personMesh = device.CreateMesh(person.Vertices, person.Indices);

        // One instance, at the anchor, with the mesh already in world metres.
        if (_buildings != 0) _buildingBuffer = device.CreateInstanceBuffer([BuildingInstance()]);
        _carBuffer = device.CreateInstanceBuffer(_carInstances);
        _walkerBuffer = device.CreateInstanceBuffer(_walkerInstances);
        _uploaded = true;
    }

    private SceneInstance BuildingInstance() => new()
    {
        EastMetres = 0, NorthMetres = 0, UpMetres = 0, YawRadians = 0, Scale = 1f,
        Red = Models.BuildingColour.R, Green = Models.BuildingColour.G, Blue = Models.BuildingColour.B,
    };

    /// <summary>The draw list for this frame, after <see cref="Advance"/>.</summary>
    /// <summary>
    /// The buildings. Drawn separately from the traffic because they take the wall shading and
    /// the traffic must not: the ambient darkening ramps over about one storey, and a car is
    /// shorter than that, so sharing a draw call would leave every vehicle and pedestrian in the
    /// district sunk in shadow from the waist down.
    /// </summary>
    public void BuildBuildingDrawList(List<SceneDrawRecord> into)
    {
        if (!_uploaded || _buildings == 0) return;
        into.Add(new SceneDrawRecord(_buildings, _buildingBuffer, 1));
    }

    /// <summary>The cars and the people.</summary>
    public void BuildMoverDrawList(IGlDevice device, List<SceneDrawRecord> into)
    {
        if (!_uploaded) return;
        device.UpdateInstanceBuffer(_carBuffer, _carInstances);
        device.UpdateInstanceBuffer(_walkerBuffer, _walkerInstances);
        into.Add(new SceneDrawRecord(_carMesh, _carBuffer, _carInstances.Length));
        into.Add(new SceneDrawRecord(_personMesh, _walkerBuffer, _walkerInstances.Length));
    }

    public void Forget()
    {
        _uploaded = false;
        _meshDirty = true;      // the mesh has to be uploaded again into the new context
    }

    public void ReleaseResources(IGlDevice device)
    {
        if (!_uploaded) return;
        if (_buildings != 0) device.DeleteMesh(_buildings);
        device.DeleteMesh(_carMesh);
        device.DeleteMesh(_personMesh);
        if (_buildingBuffer != 0) device.DeleteInstanceBuffer(_buildingBuffer);
        device.DeleteInstanceBuffer(_carBuffer);
        device.DeleteInstanceBuffer(_walkerBuffer);
        _uploaded = false;
    }

    private static (double X, double Y) Project(double lon, double lat) =>
        (lon / 180.0 * HalfWorld,
         Math.Log(Math.Tan((90 + lat) * Math.PI / 360.0)) * HalfWorld / Math.PI);
}
