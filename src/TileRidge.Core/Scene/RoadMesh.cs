using System.Numerics;
using BruTile;
using TileRidge.Terrain;
using TileRidge.Tiles;

namespace TileRidge.Scene;

/// <summary>One colour's worth of a tile's road surface, ready to upload.</summary>
public readonly record struct RoadBand(float[] Vertices, uint[] Indices, ShapeColour Colour);

/// <summary>
/// Turns one vector tile's road centrelines into flat ribbons draped over the terrain.
///
/// <para>Four meshes come out, one per colour, because colour travels in the instance here and a
/// mesh is drawn as one instance. They are stacked a few centimetres apart so that coplanar
/// surfaces never fight in the depth buffer, and in an order chosen by what has to cover what:
/// a side street's asphalt crosses the main road's pavement at every junction, so the pavement
/// goes underneath. That costs the kerb its height — a raised pavement would show through the
/// asphalt as a grey band across every side road — which is a fair trade at a scale where a kerb
/// is a few pixels and a junction is unmissable.</para>
/// </summary>
public static class RoadMesh
{
    /// <summary>How far the whole surface floats above the sampled ground, in metres.</summary>
    ///
    /// <remarks>
    /// <para>The terrain mesh interpolates between its own samples while a road is draped on the
    /// samples themselves, so on a slope the two disagree by whatever the ground does in between,
    /// and without a bias the road sinks into the hillside in patches.</para>
    /// <para>Much smaller than <see cref="ShapeLayer.DrapeBiasMetres"/> on purpose, because things
    /// stand on a road and nothing stands on a drawn line. A car, a pedestrian and a tree are all
    /// placed at the ground this same sampler returns, so every centimetre here is a centimetre of
    /// wheel buried in the tarmac. Six is about two pixels at the closest view the samples use.</para>
    /// </remarks>
    public const double BiasMetres = 0.05;

    /// <summary>
    /// The order the surfaces stack in, in metres above the bias. Only far enough apart that the
    /// depth buffer can tell them apart, and in the order of what has to cover what: a side
    /// street's asphalt crosses the main road's pavement at every junction, so the pavement goes
    /// underneath. That costs the kerb its height, which is a fair trade at a scale where a kerb
    /// is a few pixels and a grey band across every side road would not be.
    /// </summary>
    private const double PavementLift = 0.005;
    private const double PavingLift = 0.01;
    private const double CarriagewayLift = 0.015;
    private const double MarkingLift = 0.025;

    /// <summary>
    /// The finest a centreline is resampled so it follows the ground, in metres.
    ///
    /// <para>Fixed rather than taken from the camera or from whatever elevation level happens to
    /// be cached. A tile is meshed once and kept, so a step chosen while the camera was far away
    /// would be baked into a road that is then looked at from close up — and the step has to be
    /// finer than the terrain under it, not finer than the view of it.</para>
    /// </summary>
    private const double StepMetres = 6.0;

    /// <summary>
    /// How far a straight piece of road may rise above the ground under it before it is split.
    ///
    /// <para>Loose, because a road floating a little in the bottom of a dip is hard to see at all
    /// — the surface covers the ground it floats over — and this is where most of the saving
    /// comes from.</para>
    /// </summary>
    private const double FloatToleranceMetres = 0.30;

    /// <summary>
    /// How far the ground may rise above a straight piece of road before it is split.
    ///
    /// <para>Tied to the bias on purpose, because this is the direction that buries the road:
    /// over a crest the chord passes under the hill, and anything past what the surface is lifted
    /// by comes out as tarmac with a hummock of terrain through it. These two were separate
    /// numbers for an afternoon — a quarter-metre tolerance against a five-centimetre lift — and
    /// nothing caught it, because every close render was of a flat city.</para>
    /// <para>It bounds the centreline, not the kerb. A pavement sits several metres to the side
    /// and crosses ground the centreline never passed over, so on rolling terrain the worst
    /// buried triangle measures about 7 cm against a 6.5 cm lift — flush — while synthetic ground
    /// that heaves twenty-five metres every sixty reaches half a metre. Probing more finely along
    /// the centreline does not help, which is how the lateral cause was found: at seven probes a
    /// piece the figures do not move at all.</para>
    /// </summary>
    private const double SinkToleranceMetres = BiasMetres;

    /// <summary>The longest straight piece, so a road still has vertices to follow a long slope with.</summary>
    private const double MaxStraightMetres = 120.0;

    /// <summary>Marking geometry: a dash, the gap after it, and how far markings stop short of a junction.</summary>
    private const double DashMetres = 3.0;
    private const double GapMetres = 6.0;
    private const double TrimMetres = 7.0;
    private const double MarkingWidthMetres = 0.16;

    /// <summary>A traffic lane, for working out how many a one-way road has from its width.</summary>
    private const double LaneMetres = 3.5;

    /// <summary>How far an edge line sits inside the carriageway edge.</summary>
    private const double EdgeInsetMetres = 0.45;

    /// <summary>
    /// A cap on how finely one centreline is resampled. A road that runs the length of a tile is
    /// long, and without this a single motorway could fill a tile's mesh on its own.
    /// </summary>
    private const int MaxPointsPerLine = 400;

    public static RoadBand[]? Build(
        IReadOnlyList<TileRoad> roads,
        IReadOnlyList<TileRoadArea> areas,
        Extent extent, int tileExtent,
        RoadOptions options,
        Func<double, double, float?>? sample,
        out bool anyMissing)
    {
        anyMissing = false;
        if (tileExtent <= 0) return null;
        if (roads.Count == 0 && areas.Count == 0) return null;

        var unitsPerMetre = MercatorElevation.UnitsPerMetre(extent.CenterY);
        if (unitsPerMetre <= 0) return null;
        var scaleX = extent.Width / tileExtent;
        var scaleY = extent.Height / tileExtent;
        var step = StepMetres * unitsPerMetre;
        var longest = MaxStraightMetres * unitsPerMetre;
        var tolerance = FloatToleranceMetres;
        var sink = SinkToleranceMetres;

        var paving = new MeshBuilder { Style = 0 };
        var pavement = new MeshBuilder { Style = 0 };
        var carriageway = new MeshBuilder { Style = 0 };
        var marking = new MeshBuilder { Style = 0 };

        var missing = false;
        // The vertices are relative to the tile's own corner and the sampler answers in world
        // coordinates, so the corner goes back on here. Sampling in tile-local coordinates asks
        // for the elevation near the equator off the west coast of Africa, which is the sea.
        var originX = extent.MinX;
        var originY = extent.MinY;
        float Ground(double localX, double localY)
        {
            var g = sample?.Invoke(originX + localX, originY + localY);
            if (g is null) missing = true;
            return (float)((g ?? 0) * unitsPerMetre);
        }

        // Carriageways first, and the paths afterwards, because a path has to know whether the
        // ground it runs over is already a street's pavement. In a city where the pavements are
        // mapped as footways in their own right — most of Manhattan — drawing both puts two grey
        // bands down every avenue with a stripe of bare imagery between them.
        var line = new List<Vector2>();
        var paved = new PavedMask(extent, unitsPerMetre);
        foreach (var road in roads)
        {
            // A tunnel is under the ground this draws on. Drawing it on the surface puts a road
            // across the hill it runs through.
            if (road.Tunnel) continue;
            if (!RoadOptions.IsCarriageway(road.Class)) continue;
            var width = RoadOptions.WidthMetres(road.Class);
            if (width <= 0) continue;

            var geometry = Trace(road.Line, extent, scaleX, scaleY, line, step, longest, tolerance, sink,
                                 sample, originX, originY);
            if (geometry is null) continue;
            // How far the road runs, in map units. Not the number of points: the bands below are
            // cut from the line by arc length, and handing them a count draws the first few
            // metres of every road and nothing else.
            var total = geometry[^1].Length;

            var halfUnits = width * 0.5 * options.WidthScale * unitsPerMetre;
            Emit(carriageway, geometry, 0, total, 0, halfUnits,
                 (BiasMetres + CarriagewayLift) * unitsPerMetre, Ground);

            var pw = options.PavementWidthMetres * unitsPerMetre;
            var hasPavement = options.Pavements && RoadOptions.HasPavement(road.Class);
            if (hasPavement)
            {
                var centre = halfUnits + pw * 0.5;
                var lift = (BiasMetres + PavementLift) * unitsPerMetre;
                Emit(pavement, geometry, 0, total, centre, pw * 0.5, lift, Ground);
                Emit(pavement, geometry, 0, total, -centre, pw * 0.5, lift, Ground);
            }
            // The whole street, kerb to kerb, is spoken for whether or not a pavement was drawn:
            // a footway down the middle of a motorway is a mapping of something else.
            paved.Stamp(geometry, halfUnits + (hasPavement ? pw : 0));

            if (options.Markings)
                AddMarkings(marking, geometry, road, halfUnits, width * options.WidthScale,
                            unitsPerMetre, extent, Ground);
        }

        if (options.Paths)
        {
            foreach (var road in roads)
            {
                if (road.Tunnel) continue;
                if (RoadOptions.IsCarriageway(road.Class)) continue;
                var width = RoadOptions.WidthMetres(road.Class);
                if (width <= 0) continue;

                var geometry = Trace(road.Line, extent, scaleX, scaleY, line, step, longest, tolerance, sink,
                                     sample, originX, originY);
                if (geometry is null) continue;
                if (paved.MostlyCovers(geometry)) continue;

                Emit(paving, geometry, 0, geometry[^1].Length, 0,
                     width * 0.5 * options.WidthScale * unitsPerMetre,
                     (BiasMetres + PavingLift) * unitsPerMetre, Ground);
            }
        }

        if (options.PavedAreas)
        {
            var ring = new List<Vector2>();
            foreach (var area in areas)
            {
                ToWorld(area.Ring, extent, scaleX, scaleY, ring);
                FillRing(paving, ring, step, longest, tolerance, sink, sample, originX, originY,
                         (BiasMetres + PavingLift) * unitsPerMetre, Ground);
            }
        }

        anyMissing = missing;

        var bands = new List<RoadBand>(4);
        Add(bands, paving, options.Paving);
        Add(bands, pavement, options.Pavement);
        Add(bands, carriageway, options.Carriageway);
        Add(bands, marking, options.Marking);
        return bands.Count == 0 ? null : bands.ToArray();

        static void Add(List<RoadBand> into, MeshBuilder mesh, ShapeColour colour)
        {
            if (mesh.TriangleCount == 0) return;
            into.Add(new RoadBand(mesh.Vertices, mesh.Indices, colour));
        }
    }

    /// <summary>One centreline taken all the way from tile units to a resampled path, or null if too short.</summary>
    private static Along[]? Trace(
        Vector2[] source, Extent extent, double scaleX, double scaleY, List<Vector2> scratch,
        double step, double longest, double tolerance, double sink,
        Func<double, double, float?>? sample, double originX, double originY)
    {
        ToWorld(source, extent, scaleX, scaleY, scratch);
        var dense = Densify(scratch, step, longest, tolerance, sink, sample, originX, originY);
        return dense.Count < 2 ? null : Resample(dense);
    }

    /// <summary>
    /// A coarse record of which ground a street already covers, kerb to kerb.
    ///
    /// Grid rather than geometry on purpose: the question asked of it is "has this little patch
    /// been paved already", several thousand times a tile, and a grid answers that in a lookup
    /// where testing against every nearby ribbon would not.
    /// </summary>
    private sealed class PavedMask
    {
        private const int MaxCells = 512;
        private readonly bool[] _cells;
        private readonly int _nx, _ny;
        private readonly double _cellX, _cellY;

        public PavedMask(Extent extent, double unitsPerMetre)
        {
            // About three metres a cell, which is the width of the thing being asked about, and
            // never so many cells that a tile pays for the array more than for the roads.
            var want = 3.0 * unitsPerMetre;
            _nx = Math.Clamp((int)Math.Ceiling(extent.Width / want), 1, MaxCells);
            _ny = Math.Clamp((int)Math.Ceiling(extent.Height / want), 1, MaxCells);
            _cellX = extent.Width / _nx;
            _cellY = extent.Height / _ny;
            _cells = new bool[_nx * _ny];
        }

        /// <summary>
        /// Marks the ground a street covers. Along the segments rather than at the samples: the
        /// samples are as far apart as the resampling step, and a row of discs that far apart
        /// leaves gaps the moment the step grows past the width of the road.
        /// </summary>
        public void Stamp(Along[] path, double radius)
        {
            if (radius <= 0) return;
            var walk = Math.Min(_cellX, _cellY);
            if (path.Length == 1) { Disc(path[0].Point, radius); return; }
            for (var i = 0; i + 1 < path.Length; i++)
            {
                var a = path[i].Point;
                var b = path[i + 1].Point;
                var pieces = walk > 0 ? Math.Max((int)Math.Ceiling((b - a).Length() / walk), 1) : 1;
                for (var k = 0; k <= pieces; k++)
                    Disc(Vector2.Lerp(a, b, (float)k / pieces), radius);
            }
        }

        private void Disc(Vector2 at, double radius)
        {
            var x0 = (int)Math.Floor((at.X - radius) / _cellX);
            var x1 = (int)Math.Floor((at.X + radius) / _cellX);
            var y0 = (int)Math.Floor((at.Y - radius) / _cellY);
            var y1 = (int)Math.Floor((at.Y + radius) / _cellY);
            for (var y = Math.Max(y0, 0); y <= Math.Min(y1, _ny - 1); y++)
                for (var x = Math.Max(x0, 0); x <= Math.Min(x1, _nx - 1); x++)
                    _cells[y * _nx + x] = true;
        }

        /// <summary>
        /// Whether most of a path lies on ground a street already covers. Most, not any: a
        /// footway that merely crosses a road is a crossing and is still worth drawing, while one
        /// that runs the length of an avenue is that avenue's pavement under another name.
        /// </summary>
        public bool MostlyCovers(Along[] path)
        {
            var hits = 0;
            foreach (var at in path)
            {
                var x = (int)Math.Floor(at.Point.X / _cellX);
                var y = (int)Math.Floor(at.Point.Y / _cellY);
                if (x < 0 || y < 0 || x >= _nx || y >= _ny) continue;
                if (_cells[y * _nx + x]) hits++;
            }
            return hits * 2 > path.Length;
        }
    }

    /// <summary>Tile units to map units, relative to the tile's own corner. Tile rows run north to south.</summary>
    private static void ToWorld(
        Vector2[] source, Extent extent, double scaleX, double scaleY, List<Vector2> into)
    {
        into.Clear();
        foreach (var p in source)
            into.Add(new Vector2(
                (float)(p.X * scaleX),
                (float)(extent.Height - p.Y * scaleY)));
    }

    /// <summary>
    /// Splits every segment until a straight piece follows the ground closely enough.
    ///
    /// <para>A city block is flat and needs no vertices at all between its corners; a hairpin on
    /// a hillside needs one every few metres. Asking the ground rather than assuming is what
    /// tells them apart, and it is the difference between eighteen megabytes a tile and one.</para>
    /// </summary>
    private static List<Vector2> Densify(
        List<Vector2> pts, double step, double longest, double tolerance, double sink,
        Func<double, double, float?>? sample, double originX, double originY)
    {
        var result = new List<Vector2>();
        if (pts.Count == 0) return result;
        result.Add(pts[0]);
        for (var i = 1; i < pts.Count && result.Count < MaxPointsPerLine * 4; i++)
            Split(result, pts[i - 1], pts[i], 0);
        return result;

        void Split(List<Vector2> into, Vector2 a, Vector2 b, int depth)
        {
            var span = (b - a).Length();
            if (depth < 12 && span > step && result.Count < MaxPointsPerLine * 4)
            {
                if (span > longest || Strays(a, b))
                {
                    var mid = Vector2.Lerp(a, b, 0.5f);
                    Split(into, a, mid, depth + 1);
                    Split(into, mid, b, depth + 1);
                    return;
                }
            }
            into.Add(b);
        }

        bool Strays(Vector2 a, Vector2 b)
        {
            if (sample is null) return false;           // flat ground: a straight road is straight
            var ga = sample(originX + a.X, originY + a.Y);
            var gb = sample(originX + b.X, originY + b.Y);
            // Elevation that has not arrived says nothing about whether the road bends. Splitting
            // on it would mesh the whole tile finely and then rebuild it anyway once it lands.
            if (ga is null || gb is null) return false;

            // Three probes, not one. A straight road down a constant slope needs no vertices in
            // between, which is what makes this cheap; but a dip and a rise either side of the
            // middle leave the midpoint exactly where a straight line would put it, and a single
            // probe there would call the piece flat and drive the road through both.
            for (var k = 1; k <= 3; k++)
            {
                var t = k * 0.25f;
                var at = Vector2.Lerp(a, b, t);
                var g = sample(originX + at.X, originY + at.Y);
                if (g is null) continue;
                // Signed, and the two directions are not the same question. Ground above the
                // chord buries the road and is held to the lift; ground below it leaves the road
                // floating over ground it covers anyway, and is given room.
                var above = g.Value - (ga.Value + (gb.Value - ga.Value) * t);
                if (above > sink || -above > tolerance) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// A centreline with, at every point, the sideways direction and how far along it is.
    ///
    /// Everything a road draws is a band at some sideways offset over some run of the length, so
    /// working this out once serves the carriageway, both pavements and every dash.
    /// </summary>
    private readonly record struct Along(Vector2 Point, Vector2 Side, double Length);

    private static Along[]? Resample(List<Vector2> dense)
    {
        var n = dense.Count;
        if (n < 2) return null;
        var result = new Along[n];
        double travelled = 0;
        for (var i = 0; i < n; i++)
        {
            var prev = dense[Math.Max(i - 1, 0)];
            var next = dense[Math.Min(i + 1, n - 1)];
            var d = next - prev;
            var len = d.Length();
            if (len < 1e-9f) d = new Vector2(1, 0);
            else d /= len;
            if (i > 0) travelled += (dense[i] - dense[i - 1]).Length();
            result[i] = new Along(dense[i], new Vector2(-d.Y, d.X), travelled);
        }
        return result[^1].Length <= 0 ? null : result;
    }

    /// <summary>
    /// A band of the given half width, at a sideways offset, over the arc-length range asked for.
    ///
    /// Wound so the normal comes out pointing up: the mesh builder takes a face's normal from its
    /// winding, so the other way round is not merely culled, it is lit from underneath.
    /// </summary>
    private static void Emit(
        MeshBuilder mesh, Along[] path, double from, double to,
        double offset, double half, double lift, Func<double, double, float> ground,
        Box? clip = null)
    {
        if (to <= from || half <= 0) return;
        for (var i = 0; i + 1 < path.Length; i++)
        {
            var s0 = path[i].Length;
            var s1 = path[i + 1].Length;
            if (s1 <= from || s0 >= to || s1 <= s0) continue;

            var t0 = (float)Math.Clamp((from - s0) / (s1 - s0), 0, 1);
            var t1 = (float)Math.Clamp((to - s0) / (s1 - s0), 0, 1);
            if (t1 - t0 < 1e-6f) continue;

            var a = Lerp(path[i], path[i + 1], t0);
            var b = Lerp(path[i], path[i + 1], t1);
            if (clip is { } box && !box.Holds(Vector2.Lerp(a.Point, b.Point, 0.5f))) continue;
            Quad(mesh, a, b, offset, half, lift, ground);
        }
    }

    private static Along Lerp(in Along a, in Along b, float t) => new(
        Vector2.Lerp(a.Point, b.Point, t),
        Vector2.Normalize(Vector2.Lerp(a.Side, b.Side, t)) is var s && float.IsFinite(s.X) ? s : a.Side,
        a.Length + (b.Length - a.Length) * t);

    private static void Quad(
        MeshBuilder mesh, in Along a, in Along b,
        double offset, double half, double lift, Func<double, double, float> ground)
    {
        var al = Offset(a, offset + half);
        var ar = Offset(a, offset - half);
        var bl = Offset(b, offset + half);
        var br = Offset(b, offset - half);

        // Left, right, right, left along the direction of travel: counter-clockwise seen from
        // above, which is the winding whose cross product points at the sky.
        Triangle(mesh, al, ar, br, lift, ground);
        Triangle(mesh, al, br, bl, lift, ground);
    }

    private static Vector2 Offset(in Along a, double by) =>
        new((float)(a.Point.X + a.Side.X * by), (float)(a.Point.Y + a.Side.Y * by));

    private static void Triangle(
        MeshBuilder mesh, Vector2 a, Vector2 b, Vector2 c,
        double lift, Func<double, double, float> ground)
    {
        var z = (float)lift;
        mesh.AddTriangle(
            new Vector3(a.X, a.Y, z), ground(a.X, a.Y),
            new Vector3(b.X, b.Y, z), ground(b.X, b.Y),
            new Vector3(c.X, c.Y, z), ground(c.X, c.Y));
    }

    private static void AddMarkings(
        MeshBuilder mesh, Along[] path, in TileRoad road,
        double halfUnits, double widthMetres, double unitsPerMetre,
        Extent extent, Func<double, double, float> ground)
    {
        // Nothing is painted on a lane and a half. Below a tertiary road a street is marked at
        // its junctions and nowhere else, which is not something this draws.
        if (road.Class is not (RoadClass.Motorway or RoadClass.Trunk or RoadClass.Primary
            or RoadClass.Secondary or RoadClass.Tertiary)) return;

        var total = path[^1].Length;
        var trim = TrimMetres * unitsPerMetre;
        // Markings stop short of each end of the way, which is where the junctions are: a line
        // painted straight through a crossroads is the one thing no road has. But only where the
        // way really ends — a way also ends wherever the tile cut it, and trimming there would
        // leave a gap in the paint at every tile seam on the map.
        var from = Ends(path[0].Point, extent) ? trim : 0;
        var to = total - (Ends(path[^1].Point, extent) ? trim : 0);
        if (to <= from) return;

        var lift = (BiasMetres + MarkingLift) * unitsPerMetre;
        var half = MarkingWidthMetres * 0.5 * unitsPerMetre;
        var dash = DashMetres * unitsPerMetre;
        var gap = GapMetres * unitsPerMetre;
        // Markings, unlike the surfaces under them, are clipped to the tile's own ground. Two
        // tiles drawing the same stretch of asphalt is invisible, being the same grey in the same
        // place; two tiles drawing the same dashes is not, because each counts its dashes from
        // its own copy of the way and the two patterns land out of step.
        var clip = new Box(extent.Width, extent.Height);

        void Dashed(double offset)
        {
            for (var s = from; s < to; s += dash + gap)
                Emit(mesh, path, s, Math.Min(s + dash, to), offset, half, lift, ground, clip);
        }

        if (!road.OneWay)
        {
            Dashed(0);                       // dividing oncoming traffic
        }
        else
        {
            // A one-way road has no centre line, and in a city most streets are one-way, so
            // without lane dividers almost nothing would carry paint at all. The lane count comes
            // from the width, which is itself a rule about the class.
            var lanes = Math.Clamp((int)Math.Round(widthMetres / LaneMetres), 1, 6);
            for (var i = 1; i < lanes; i++)
                Dashed(-halfUnits + i * (halfUnits * 2 / lanes));
        }

        // Edge lines, on the roads fast enough to have them.
        if (road.Class is RoadClass.Motorway or RoadClass.Trunk or RoadClass.Primary)
        {
            var inset = halfUnits - EdgeInsetMetres * unitsPerMetre;
            if (inset > half)
            {
                Emit(mesh, path, from, to, inset, half, lift, ground, clip);
                Emit(mesh, path, from, to, -inset, half, lift, ground, clip);
            }
        }
    }

    /// <summary>
    /// Whether a point is where the way itself ends rather than where the tile cut it. Tiles
    /// carry a buffer of their neighbours' geometry, so a cut end lies outside the tile's ground.
    /// </summary>
    private static bool Ends(Vector2 p, Extent extent) =>
        p.X > 0 && p.Y > 0 && p.X < extent.Width && p.Y < extent.Height;

    /// <summary>The tile's own ground, in the local units the geometry is in.</summary>
    private readonly record struct Box(double Width, double Height)
    {
        public bool Holds(Vector2 p) => p.X >= 0 && p.Y >= 0 && p.X <= Width && p.Y <= Height;
    }

    private static void FillRing(
        MeshBuilder mesh, List<Vector2> ring, double step, double longest, double tolerance,
        double sink, Func<double, double, float?>? sample, double originX, double originY, double lift,
        Func<double, double, float> ground)
    {
        if (ring.Count < 3) return;
        var dense = new List<Vector2>(ring);
        if (dense.Count > 2 && dense[0] != dense[^1]) dense.Add(dense[0]);
        var outline = Densify(dense, step, longest, tolerance, sink, sample, originX, originY);
        if (outline.Count < 3) return;
        if (outline.Count > 2 && outline[0] == outline[^1]) outline.RemoveAt(outline.Count - 1);
        if (outline.Count < 3) return;
        // Wound the way the mesh builder wants before triangulating, so every face faces the sky.
        if (MeshBuilder.SignedArea(outline) < 0) outline.Reverse();
        foreach (var (a, b, c) in MeshBuilder.Triangulate(outline))
            Triangle(mesh, a, b, c, lift, ground);
    }
}
