using System.Numerics;
using Mapsui;
using TileRidge.Gl;
using TileRidge.Terrain;

namespace TileRidge.Scene;

/// <summary>
/// Lines, rings, circles and rectangles drawn on the map, draped over the terrain.
///
/// This is the general drawing surface the tile layers do not provide: a consumer of the library
/// holds a list of <see cref="MapShape"/> and the layer turns it into geometry. Nothing here is
/// rasterised — there is no Skia canvas behind it — because a 2-D canvas cannot follow a tilted
/// surface. Every shape becomes real triangles that the depth buffer treats like anything else,
/// so a line disappears behind a hill and a filled zone wraps over it.
///
/// One mesh is built per shape and per part, because colour travels in the instance rather than
/// the vertex. That suits tens or hundreds of shapes. Tens of thousands would want a different
/// arrangement, and this layer would be the wrong tool.
/// </summary>
public sealed class ShapeLayer
{
    private readonly List<MapShape> _shapes = new();
    private readonly List<Part> _parts = new();
    private readonly List<SceneDrawRecord> _draws = new();
    private readonly List<SceneInstance> _oneInstance = new(1);

    private bool _dirty = true;
    private double _unitScale = 1.0;
    private bool _groundResolved;
    private double _builtAtResolution = -1;
    private (double X, double Y) _anchor;

    /// <summary>A shape's outline or its fill, uploaded and ready to draw.</summary>
    private sealed class Part
    {
        public float[] Vertices = [];
        public uint[] Indices = [];
        public ShapeColour Colour;
        public uint Mesh;
        public uint Instance;
    }

    public IReadOnlyList<MapShape> Shapes => _shapes;

    /// <summary>
    /// False while any drape sample fell on ground that has not arrived yet, and the layer is
    /// still willing to try again. The engine asks for frames while this is false, which is what
    /// fills a line in as elevation streams.
    ///
    /// It goes true once the samples all land <em>or</em> after <see cref="MaxDrapeAttempts"/>
    /// fruitless rebuilds. In places where the heights never arrive at all — the open ocean, a
    /// view outside the elevation source's coverage, a source that is not answering — a single
    /// drawn line would otherwise keep a host redrawing for ever.
    /// </summary>
    public bool GroundResolved => _shapes.Count == 0 || _groundResolved || _drapeAttempts >= MaxDrapeAttempts;

    /// <summary>
    /// True when every drape sample landed on real elevation — the cap above does not count.
    ///
    /// Unlike <see cref="GroundResolved"/> this cannot be satisfied by giving up, so it is the
    /// honest answer to "is this line sitting on real ground yet". A recorded render waits on it
    /// before taking each frame.
    ///
    /// An empty layer is resolved, because there is nothing left to resolve. It used to read
    /// false: the flag only ever becomes true inside the rebuild, and the engine skips the
    /// rebuild entirely when there is nothing to draw. Nothing interactive noticed, but the
    /// video renderer waits on this before recording each frame, so every render of a view with
    /// no path file waited out its whole patience on every frame and then drew the frame anyway,
    /// mid-stream — which is exactly the determinism the renderer exists to provide.
    /// </summary>
    public bool GroundFullyResolved => _shapes.Count == 0 || _groundResolved;

    /// <summary>How many times a shape re-drapes waiting for elevation before settling for what it has.</summary>
    public int MaxDrapeAttempts { get; set; } = 24;

    private int _drapeAttempts;
    public int Count => _shapes.Count;

    /// <summary>Raised whenever the contents change, so a host can ask for a new frame.</summary>
    public event Action? Changed;

    /// <summary>Metres a shape is lifted clear of the ground on top of its own height.</summary>
    public double DrapeBiasMetres { get; set; } = 0.35;

    /// <summary>
    /// How far apart drape samples are, as a multiple of the terrain's own step. Below one the
    /// extra samples tell you nothing the elevation data does not already say.
    /// </summary>
    public double DrapeStepFactor { get; set; } = 0.5;

    public void Add(MapShape shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        _shapes.Add(shape);
        Invalidate();
    }

    public void AddRange(IEnumerable<MapShape> shapes)
    {
        var any = false;
        foreach (var s in shapes) { _shapes.Add(s); any = true; }
        if (any) Invalidate();
    }

    public bool Remove(MapShape shape)
    {
        if (!_shapes.Remove(shape)) return false;
        Invalidate();
        return true;
    }

    public int RemoveById(string id)
    {
        var removed = _shapes.RemoveAll(s => s.Id == id);
        if (removed > 0) Invalidate();
        return removed;
    }

    public void Clear()
    {
        if (_shapes.Count == 0) return;
        _shapes.Clear();
        Invalidate();
    }

    /// <summary>Rebuilds from scratch next frame. Call after changing a shape in place.</summary>
    public void Invalidate()
    {
        _dirty = true;
        _groundResolved = false;
        _drapeAttempts = 0;
        Changed?.Invoke();
    }

    /// <summary>The extent of everything in the layer, or null if it is empty.</summary>
    public MRect? Extent()
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        var any = false;
        foreach (var s in _shapes)
            foreach (var p in s.OutlinePoints(unitScale: _unitScale))
            {
                any = true;
                minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
                minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
            }
        return any ? new MRect(minX, minY, maxX, maxY) : null;
    }

    // ---- building -------------------------------------------------------------------

    /// <summary>
    /// Rebuilds the geometry if anything has changed, or if the zoom has moved far enough that a
    /// stroke measured in pixels would now be the wrong width on the ground.
    /// </summary>
    /// <param name="resolution">Map units per pixel at the camera.</param>
    /// <param name="sampleGroundMetres">Terrain height, or null where none has arrived yet.</param>
    /// <param name="terrainStepUnits">The terrain mesh's own spacing, in map units.</param>
    /// <param name="unitScale">
    /// <see cref="TileRidge.Geo.MapBody.UnitScale"/>, so a radius, a width or a height given in
    /// metres means this body's metres. 1 on the earth, and leaving it out keeps the earlier
    /// behaviour exactly.
    /// </param>
    public bool Rebuild(double resolution, Func<double, double, float?> sampleGroundMetres,
        double terrainStepUnits, double unitScale = 1.0)
    {
        if (unitScale != _unitScale) { _unitScale = unitScale; _dirty = true; }
        var zoomMoved = _builtAtResolution > 0 &&
                        Math.Abs(Math.Log2(resolution / _builtAtResolution)) > 0.4;
        if (!_dirty && !zoomMoved && GroundResolved) return false;
        if (!_dirty && !zoomMoved) _drapeAttempts++; else _drapeAttempts = 0;

        _builtAtResolution = resolution;
        _anchor = AnchorOf();
        var step = Math.Max(terrainStepUnits * DrapeStepFactor, resolution * 2);

        var built = new List<Part>();
        var everySampleLanded = true;

        foreach (var shape in _shapes)
        {
            // A point has no size on the ground: it is drawn a few pixels across, which means
            // its radius depends on where the camera is.
            var pointRadius = Math.Max(shape.StrokeWidthPixels, 2) * 1.6 * resolution;
            var outline = shape.OutlinePoints(pointRadiusUnits: pointRadius, unitScale: _unitScale);
            if (outline.Count < 2) continue;

            var widthUnits = StrokeWidthUnits(shape, outline[0].Y, resolution, _unitScale);

            // A point is a dot: it reads as filled whether or not a fill was asked for.
            var fillColour = shape.Fill ?? (shape.Kind == ShapeKind.Point ? shape.Stroke : null);
            if (fillColour is { } fill && shape.IsClosed)
            {
                var mesh = new MeshBuilder();
                FillRing(mesh, shape, outline, step, sampleGroundMetres, ref everySampleLanded);
                if (mesh.TriangleCount > 0)
                    built.Add(new Part { Vertices = mesh.Vertices, Indices = mesh.Indices, Colour = fill });
            }

            if (shape.Stroke is { } stroke && widthUnits > 0)
            {
                var mesh = new MeshBuilder();
                var closed = shape.IsClosed;
                Ribbon(mesh, shape, outline, closed, widthUnits, step, sampleGroundMetres, ref everySampleLanded);
                if (mesh.TriangleCount > 0)
                    built.Add(new Part { Vertices = mesh.Vertices, Indices = mesh.Indices, Colour = stroke });
            }
        }

        _pendingParts = built;
        _dirty = false;
        // Elevation streams in like everything else. Until every sample landed on real data the
        // geometry is provisional and gets built again, exactly as the city's streets do.
        _groundResolved = everySampleLanded;
        return true;
    }

    private List<Part>? _pendingParts;

    private (double X, double Y) AnchorOf()
    {
        var e = Extent();
        return e is null ? (0, 0) : (e.Centroid.X, e.Centroid.Y);
    }

    private static double StrokeWidthUnits(MapShape shape, double atY, double resolution, double unitScale)
    {
        if (shape.StrokeWidthMetres is { } metres)
            return Math.Max(metres, 0) * MercatorElevation.UnitsPerMetre(atY, unitScale);
        return Math.Max(shape.StrokeWidthPixels, 0) * resolution;
    }

    /// <summary>
    /// Turns a run of points into a flat ribbon of the given width, following the ground.
    ///
    /// Corners are mitred, and a mitre is clamped: without the clamp a hairpin in a recorded
    /// path throws its corner off to infinity, which is one long thin triangle across the view.
    /// </summary>
    private void Ribbon(MeshBuilder mesh, MapShape shape, IReadOnlyList<MPoint> pts, bool closed,
                        double widthUnits, double step, Func<double, double, float?> ground, ref bool allLanded)
    {
        var dense = Densify(pts, closed, step);
        if (dense.Count < 2) return;

        var half = widthUnits * 0.5;
        var n = dense.Count;
        var left = new MPoint[n];
        var right = new MPoint[n];

        for (var i = 0; i < n; i++)
        {
            var prev = i > 0 ? dense[i - 1] : (closed ? dense[n - 1] : dense[i]);
            var next = i < n - 1 ? dense[i + 1] : (closed ? dense[0] : dense[i]);
            var dx = next.X - prev.X;
            var dy = next.Y - prev.Y;
            var len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-12) { dx = 1; dy = 0; len = 1; }
            dx /= len; dy /= len;
            var nx = -dy; var ny = dx;
            left[i] = new MPoint(dense[i].X + nx * half, dense[i].Y + ny * half);
            right[i] = new MPoint(dense[i].X - nx * half, dense[i].Y - ny * half);
        }

        var last = closed ? n : n - 1;
        for (var i = 0; i < last; i++)
        {
            var j = (i + 1) % n;
            var a = Drape(shape, left[i], ground, ref allLanded);
            var b = Drape(shape, right[i], ground, ref allLanded);
            var c = Drape(shape, right[j], ground, ref allLanded);
            var d = Drape(shape, left[j], ground, ref allLanded);
            AddFlat(mesh, a, b, c, d);
        }
    }

    private void FillRing(MeshBuilder mesh, MapShape shape, IReadOnlyList<MPoint> outline, double step,
                          Func<double, double, float?> ground, ref bool allLanded)
    {
        var dense = Densify(outline, closed: true, step);
        if (dense.Count < 3) return;

        var ring = dense.Select(p => new Vector2((float)(p.X - _anchor.X), (float)(p.Y - _anchor.Y))).ToList();
        if (shape.Holes.Count > 0)
        {
            var holes = shape.Holes
                .Select(h => (IReadOnlyList<Vector2>)Densify(h, closed: true, step)
                    .Select(p => new Vector2((float)(p.X - _anchor.X), (float)(p.Y - _anchor.Y))).ToList())
                .ToList();
            ring = MeshBuilder.BridgeHoles(ring, holes);
        }
        else if (MeshBuilder.SignedArea(ring) < 0) ring.Reverse();

        if (shape.ExtrudeMetres > 0)
        {
            // A solid: walls and a roof, standing on the ground under its own centre. One height
            // for the whole thing, because a wall that follows the terrain is not a wall.
            var centre = new MPoint(_anchor.X + ring.Average(v => v.X), _anchor.Y + ring.Average(v => v.Y));
            var unitsPerMetre = MercatorElevation.UnitsPerMetre(centre.Y, _unitScale);
            var g = ground(centre.X, centre.Y);
            if (g is null) allLanded = false;
            mesh.Ground = (float)((g ?? 0) * unitsPerMetre);
            mesh.AddExtrudedPolygon(ring, (float)(shape.HeightMetres * unitsPerMetre),
                                    (float)(shape.ExtrudeMetres * unitsPerMetre));
            return;
        }

        foreach (var (a, b, c) in MeshBuilder.Triangulate(ring))
        {
            var pa = Drape(shape, new MPoint(_anchor.X + a.X, _anchor.Y + a.Y), ground, ref allLanded);
            var pb = Drape(shape, new MPoint(_anchor.X + b.X, _anchor.Y + b.Y), ground, ref allLanded);
            var pc = Drape(shape, new MPoint(_anchor.X + c.X, _anchor.Y + c.Y), ground, ref allLanded);
            AddFlatTriangle(mesh, pa, pb, pc);
        }
    }

    /// <summary>
    /// A vertex in the layer's own space: x and y are map units from the anchor, z is how far the
    /// shape sits above the ground, and the ground under it travels separately.
    ///
    /// The split is the whole of draping. The renderer multiplies the ground term by the terrain
    /// exaggeration and leaves the object's own height alone, so a line put together this way
    /// rises and falls with the mountain as the slider moves. Folding the ground into z instead —
    /// which is what this did at first — leaves the line at its true elevation while the terrain
    /// around it grows, and at 2.5x the mountain swallows it whole.
    /// </summary>
    private Drapedpoint Drape(MapShape shape, MPoint p, Func<double, double, float?> ground, ref bool allLanded)
    {
        var unitsPerMetre = MercatorElevation.UnitsPerMetre(p.Y, _unitScale);
        var g = ground(p.X, p.Y);
        if (g is null) allLanded = false;
        return new Drapedpoint(
            new Vector3((float)(p.X - _anchor.X), (float)(p.Y - _anchor.Y),
                        (float)((shape.HeightMetres + DrapeBiasMetres) * unitsPerMetre)),
            (float)((g ?? 0) * unitsPerMetre));
    }

    /// <summary>A position in the layer's space, and the ground height under it in map units.</summary>
    private readonly record struct Drapedpoint(Vector3 Position, float GroundUnits);

    private static void AddFlat(MeshBuilder mesh, Drapedpoint a, Drapedpoint b, Drapedpoint c, Drapedpoint d)
    {
        AddFlatTriangle(mesh, a, b, c);
        AddFlatTriangle(mesh, a, c, d);
    }

    private static void AddFlatTriangle(MeshBuilder mesh, Drapedpoint a, Drapedpoint b, Drapedpoint c)
    {
        // Both windings, because a draped ribbon is seen from above and a caller may hand in
        // points either way round; a one-sided ribbon vanishes for half of them.
        mesh.AddTriangle(a.Position, a.GroundUnits, b.Position, b.GroundUnits, c.Position, c.GroundUnits);
        mesh.AddTriangle(a.Position, a.GroundUnits, c.Position, c.GroundUnits, b.Position, b.GroundUnits);
    }

    /// <summary>Splits every segment so no piece is longer than the terrain can describe.</summary>
    private static List<MPoint> Densify(IReadOnlyList<MPoint> pts, bool closed, double step)
    {
        var result = new List<MPoint>();
        if (pts.Count == 0) return result;
        var n = closed ? pts.Count : pts.Count - 1;
        for (var i = 0; i < n; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            result.Add(a);
            var dx = b.X - a.X; var dy = b.Y - a.Y;
            var len = Math.Sqrt(dx * dx + dy * dy);
            if (step <= 0 || len <= step) continue;
            // Capped: a line right across the world must not try to make a million vertices.
            var pieces = (int)Math.Min(Math.Ceiling(len / step), 4096);
            for (var k = 1; k < pieces; k++)
            {
                var t = (double)k / pieces;
                result.Add(new MPoint(a.X + dx * t, a.Y + dy * t));
            }
        }
        if (!closed) result.Add(pts[^1]);
        return result;
    }

    // ---- drawing --------------------------------------------------------------------

    /// <summary>Uploads anything newly built, then lists what to draw.</summary>
    public void BuildDrawList(IGlDevice device, List<SceneDrawRecord> into, out (double X, double Y) anchor)
    {
        anchor = _anchor;
        if (_pendingParts is { } fresh)
        {
            ReleaseResources(device);
            _parts.AddRange(fresh);
            _pendingParts = null;
            foreach (var part in _parts)
            {
                part.Mesh = device.CreateMesh(part.Vertices, part.Indices);
                _oneInstance.Clear();
                _oneInstance.Add(new SceneInstance
                {
                    EastMetres = 0, NorthMetres = 0, UpMetres = 0,
                    YawRadians = 0, Scale = 1f,
                    Red = part.Colour.R, Green = part.Colour.G, Blue = part.Colour.B,
                    Alpha = Math.Clamp(part.Colour.A, 0f, 1f),
                });
                part.Instance = device.CreateInstanceBuffer(
                    System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_oneInstance));
            }
        }
        // Solid parts first, then the see-through ones. Order matters once the depth buffer is
        // not being written: a translucent fill drawn before the outline on top of it would
        // blend with whatever was behind instead of with the outline.
        foreach (var part in _parts)
            if (part.Mesh != 0 && part.Colour.A >= 0.999f)
                into.Add(new SceneDrawRecord(part.Mesh, part.Instance, 1));
        foreach (var part in _parts)
            if (part.Mesh != 0 && part.Colour.A < 0.999f)
                into.Add(new SceneDrawRecord(part.Mesh, part.Instance, 1, Translucent: true));
    }

    public void Forget()
    {
        _parts.Clear();
        _dirty = true;
        _groundResolved = false;
    }

    public void ReleaseResources(IGlDevice device)
    {
        foreach (var part in _parts)
        {
            if (part.Mesh != 0) device.DeleteMesh(part.Mesh);
            if (part.Instance != 0) device.DeleteInstanceBuffer(part.Instance);
        }
        _parts.Clear();
    }
}
