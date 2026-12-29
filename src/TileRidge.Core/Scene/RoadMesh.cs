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
    /// <summary>How closely a pavement's kerb is found against the asphalt beside it, in metres.</summary>
    private const double PavementProbeMetres = 1.0;

    /// <summary>How many of those the coarse walk takes in one stride before narrowing down.</summary>
    private const int CoarseProbes = 6;

    /// <summary>
    /// Halvings used to find the kerb once a stride has stepped over it.
    ///
    /// Five, not three: a stride is six metres, so three halvings leave the pavement up to
    /// seventy-five centimetres short of the asphalt and a sliver of bare ground showing at the
    /// corner of every junction. Five bring that under twenty centimetres, for two more distance
    /// tests at each kerb and nothing at all along the rest of the road.
    /// </summary>
    private const int BisectSteps = 5;

    /// <summary>How thick a stop line is painted, in metres. Wider than a lane line, as in life.</summary>
    private const double StopLineWidthMetres = 0.5;

    /// <summary>
    /// How far back from the junction node the stop line sits, in metres.
    ///
    /// The node is the centre of the road being joined, not its kerb, so this has to clear half
    /// of it. Six metres clears a side street and most of an avenue.
    /// </summary>
    private const double StopLineSetbackMetres = 6.0;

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

    // ---- how much ground a road build asks for -------------------------------------------
    //
    // A count only, incremented inside the ground closure that is already there, so it costs
    // nothing measurable. Timing the build's phases from here was tried and taken out again: a
    // timestamp either side of every road's trace, emission and indexing cost 11.4 ms of a 45 ms
    // Manhattan build - 25% - which is more than most of what it was measuring. What it found is
    // in CLAUDE.md.
    private static long _groundSamples;

    /// <summary>How many ground samples the road builds have asked for since the last reset.</summary>
    public static long GroundSamples => Interlocked.Read(ref _groundSamples);

    /// <summary>Zeroes the counter, so a measurement covers a known stretch of time.</summary>
    public static void ResetStatistics() => Interlocked.Exchange(ref _groundSamples, 0);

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
        // How finely the kerb is looked for where a pavement meets another road's asphalt. A
        // metre, because this only decides where a run of pavement starts and stops: a hundred
        // metres of clear pavement is still one run and still two triangles.
        var probe = PavementProbeMetres * unitsPerMetre;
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
        //
        // Answered in metres, not map units. The scene shader multiplies the ground channel by
        // uGroundUnitsPerMetre, which already carries the Mercator stretch and the exaggeration,
        // so converting here applied the stretch twice and drew the road at ground * units
        // squared. That is nothing on the equator and nothing at the coast, and the whole road
        // network of Oshawa floating 41 m over its own hillside: the error is the elevation times
        // units minus one, so it grows with both latitude and height.
        long samples = 0;
        float Ground(double localX, double localY)
        {
            samples++;
            var g = sample?.Invoke(originX + localX, originY + localY);
            if (g is null) missing = true;
            return g ?? 0;
        }

        // Carriageways first, and the paths afterwards, because a path has to know whether the
        // ground it runs over is already a street's pavement. In a city where the pavements are
        // mapped as footways in their own right — most of Manhattan — drawing both puts two grey
        // bands down every avenue with a stripe of bare imagery between them.
        var line = new List<Vector2>();
        var paved = new PavedMask(extent, unitsPerMetre, 3.0);
        // Where the asphalt is, at kerb width and nothing more, so a pavement can be cut out of
        // the ground another road already covers. Tested exactly rather than through a grid of
        // cells: a cell that rounds outwards eats the pavement beside every road, and the
        // pavement is only a metre or two wider than the cell would be.
        var asphalt = new AsphaltIndex(unitsPerMetre);
        var junctions = JunctionNodes(roads, extent, scaleX, scaleY);
        // Pavements wait for the second pass: a pavement is cut where another road's asphalt
        // covers it, and the asphalt is not all laid until the first pass is done.
        var pending = new List<(Along[] Path, double Total, double Half, double Width, int Layer)>();
        foreach (var road in roads)
        {
            // A tunnel is under the ground this draws on. Drawing it on the surface puts a road
            // across the hill it runs through.
            if (road.Tunnel) continue;
            if (!RoadOptions.IsCarriageway(road.Class)) continue;
            var width = RoadOptions.WidthMetres(road.Class);
            if (width <= 0) continue;

            var halfUnits0 = width * 0.5 * options.WidthScale * unitsPerMetre;
            var pavementUnits = options.PavementWidthMetres * unitsPerMetre;
            var builtEdge = halfUnits0
                + (options.Pavements && RoadOptions.HasPavement(road.Class) ? pavementUnits : 0);
            var geometry = Trace(road.Line, extent, scaleX, scaleY, line, step, longest, tolerance, sink,
                                 sample, originX, originY, builtEdge, Ground);
            if (geometry is null) continue;
            // How far the road runs, in map units. Not the number of points: the bands below are
            // cut from the line by arc length, and handing them a count draws the first few
            // metres of every road and nothing else.
            var total = geometry[^1].Length;

            var halfUnits = halfUnits0;
            Emit(carriageway, geometry, 0, total, 0, halfUnits,
                 (BiasMetres + CarriagewayLift) * unitsPerMetre);

            var pw = pavementUnits;
            var hasPavement = options.Pavements && RoadOptions.HasPavement(road.Class);
            if (hasPavement) pending.Add((geometry, total, halfUnits, pw, road.Layer));

            // The whole street, kerb to kerb, is spoken for whether or not a pavement was drawn:
            // a footway down the middle of a motorway is a mapping of something else.
            paved.Stamp(geometry, halfUnits + (hasPavement ? pw : 0), road.Layer);
            asphalt.Add(geometry, halfUnits, road.Layer);

            if (options.Markings)
                AddMarkings(marking, geometry, road, halfUnits, width * options.WidthScale,
                            unitsPerMetre, extent, junctions, options.StopLines);
        }

        // Pavements, cut where the asphalt of some other road runs over them.
        //
        // A pavement is a ribbon down one side of a way, and a way runs through the junctions it
        // meets, so without this the pavement of every side street is drawn straight across the
        // avenue it joins, and a dual carriageway gets a pavement down the middle of itself. The
        // asphalt is only a centimetre higher, which is enough for the depth buffer but not for
        // two roads whose ribbons sit at slightly different heights.
        foreach (var (geometry, total, halfUnits, pw, layer) in pending)
        {
            var centre = halfUnits + pw * 0.5;
            var lift = (BiasMetres + PavementLift) * unitsPerMetre;
            EmitClear(pavement, geometry, total, centre, pw * 0.5, lift, asphalt, probe, layer);
            EmitClear(pavement, geometry, total, -centre, pw * 0.5, lift, asphalt, probe, layer);
        }


        if (options.Paths)
        {
            foreach (var road in roads)
            {
                if (road.Tunnel) continue;
                if (RoadOptions.IsCarriageway(road.Class)) continue;
                var width = RoadOptions.WidthMetres(road.Class);
                if (width <= 0) continue;

                var halfPath = width * 0.5 * options.WidthScale * unitsPerMetre;
                var geometry = Trace(road.Line, extent, scaleX, scaleY, line, step, longest, tolerance, sink,
                                     sample, originX, originY, halfPath, Ground);
                if (geometry is null) continue;
                if (paved.MostlyCovers(geometry, road.Layer)) continue;

                Emit(paving, geometry, 0, geometry[^1].Length, 0, halfPath,
                     (BiasMetres + PavingLift) * unitsPerMetre);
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
        Interlocked.Add(ref _groundSamples, samples);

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
        Func<double, double, float?>? sample, double originX, double originY,
        double edgeUnits, Func<double, double, float> ground)
    {
        ToWorld(source, extent, scaleX, scaleY, scratch);
        var dense = Densify(scratch, step, longest, tolerance, sink, sample, originX, originY);
        if (dense.Count < 2) return null;
        var path = Resample(dense);
        if (path is null) return null;

        // The ground at each edge of the ribbon, at each station. Every band of this road then
        // reads its height off the straight line between those two, so they are all exactly
        // parallel and the road still lies along the slope it crosses.
        var edge = Math.Max(edgeUnits, 0);
        for (var i = 0; i < path.Length; i++)
        {
            var at = path[i];
            var l = edge > 0 ? Offset(at, edge) : at.Point;
            var r = edge > 0 ? Offset(at, -edge) : at.Point;
            path[i] = at with
            {
                GroundLeft = ground(l.X, l.Y),
                GroundRight = ground(r.X, r.Y),
                Edge = edge,
            };
        }

        // The ribbon so far hangs from two samples a station - the ground at its left edge and
        // the ground at its right - and is a straight line everywhere between them, across the
        // road and along it alike. The ground is not. A crowned carriageway, a bank the road
        // runs across, or simply the creases where the heightfield's own cells meet will stand
        // above that straight line, and wherever it stands higher than the few centimetres the
        // surface is lifted by, the road is cut into the ground: lens-shaped patches down the
        // middle of the carriageway with the basemap's own road showing through them.
        //
        // So ask the ground instead of assuming it. Probe inside each piece, and where the
        // ground is above the surface, lift that piece's stations until it is not. A station
        // carries one height for both of its edges, so lifting it leaves the cross slope and
        // the slope along the road exactly as they were - only the height moves, only upwards,
        // and only by what the ground under that piece actually demands. Over flat ground
        // nothing moves at all, which matters: a car, a pedestrian and a tree are all placed at
        // the ground this same sampler returns, so every centimetre lifted here is a centimetre
        // of wheel buried in the tarmac, and a lift large enough to clear the worst ground
        // anywhere would bury every wheel everywhere.
        //
        // One pass, forwards. Raising a station can only help the piece behind it, which has
        // already been cleared, and the piece in front reads the raised value when its turn
        // comes.
        if (edge > 0 && path.Length > 1)
        {
            for (var i = 0; i < path.Length; i++)
            {
                var lift = Excess(path[i], edge, ground);
                if (lift > 0) path[i] = Raise(path[i], lift);
            }
            for (var i = 0; i + 1 < path.Length; i++)
            {
                var lift = Excess(Lerp(path[i], path[i + 1], 0.5f), edge, ground);
                if (lift <= 0) continue;
                path[i] = Raise(path[i], lift);
                path[i + 1] = Raise(path[i + 1], lift);
            }
        }
        return path;
    }

    /// <summary>
    /// How far the ground stands above this station's own straight cross section, in metres.
    ///
    /// Three offsets, at the middle and half way out to each edge. The edges themselves are
    /// where the surface was read from and are clear by construction, and a road is a few
    /// metres across - enough to catch a crown or a crease without turning the build into a
    /// sampling exercise.
    /// </summary>
    private static float Excess(in Along at, double edge, Func<double, double, float> ground)
    {
        var worst = 0f;
        for (var k = -1; k <= 1; k++)
        {
            var offset = k * edge * 0.5;
            var p = Offset(at, offset);
            worst = Math.Max(worst, ground(p.X, p.Y) - at.GroundAt(offset));
        }
        return worst;
    }

    /// <summary>The same station, higher. Both edges by the same amount, so the tilt is kept.</summary>
    private static Along Raise(in Along at, float by)
        => at with { GroundLeft = at.GroundLeft + by, GroundRight = at.GroundRight + by };

    /// <summary>
    /// A coarse record of which ground a street already covers, kerb to kerb.
    ///
    /// Grid rather than geometry on purpose: the question asked of it is "has this little patch
    /// been paved already", several thousand times a tile, and a grid answers that in a lookup
    /// where testing against every nearby ribbon would not.
    /// </summary>
    /// <summary>
    /// Every carriageway in the tile, as segments with their own half widths, answering whether a
    /// point is on asphalt.
    ///
    /// <para>Exact, not a raster: a grid rounds a road outwards by a cell, and the pavement this
    /// is used to cut is itself only a couple of metres wide, so rounding outwards erases it. The
    /// grid here is only an index -- it decides which segments are worth testing, not the
    /// answer.</para>
    ///
    /// <para>A road's own asphalt can never reach its own pavement, because the pavement starts
    /// at the kerb and the test is strict, so nothing has to remember which road laid what.</para>
    /// </summary>
    private sealed class AsphaltIndex
    {
        private readonly double _cell;
        private readonly Dictionary<long, List<(Vector2 A, Vector2 B, double Half, int Layer)>> _cells = [];

                /// <param name="unitsPerMetre">The Mercator stretch here, so the cell is a real size.</param>
        public AsphaltIndex(double unitsPerMetre) => _cell = Math.Max(20.0 * unitsPerMetre, 1.0);

        public void Add(Along[] path, double half, int layer)
        {
            if (half <= 0) return;
            for (var i = 0; i + 1 < path.Length; i++)
            {
                var a = path[i].Point;
                var b = path[i + 1].Point;
                var minX = Math.Min(a.X, b.X) - half; var maxX = Math.Max(a.X, b.X) + half;
                var minY = Math.Min(a.Y, b.Y) - half; var maxY = Math.Max(a.Y, b.Y) + half;
                for (var cy = (int)Math.Floor(minY / _cell); cy <= (int)Math.Floor(maxY / _cell); cy++)
                    for (var cx = (int)Math.Floor(minX / _cell); cx <= (int)Math.Floor(maxX / _cell); cx++)
                    {
                        var key = ((long)cx << 32) ^ (uint)cy;
                        if (!_cells.TryGetValue(key, out var list)) _cells[key] = list = [];
                        list.Add((a, b, half, layer));
                    }
            }
        }

        /// <summary>
        /// Whether a street's asphalt covers a point, counting only streets on the same layer.
        ///
        /// <para>The layer is what keeps a bridge and the road beneath it apart. They cross on the
        /// map and nowhere in reality, so without it an overpass loses its kerbs for the width of
        /// the road underneath - a gap in the pavement forty metres long, in mid-air - and the
        /// road underneath loses its kerbs under the bridge.</para>
        /// </summary>
        public bool Covers(Vector2 p, int layer)
        {
            var key = ((long)(int)Math.Floor(p.X / _cell) << 32) ^ (uint)(int)Math.Floor(p.Y / _cell);
            if (!_cells.TryGetValue(key, out var list)) return false;
            foreach (var (a, b, half, at) in list)
                if (at == layer && DistanceTo(p, a, b) < half) return true;
            return false;
        }

        private static double DistanceTo(Vector2 p, Vector2 a, Vector2 b)
        {
            var ab = b - a;
            var len2 = ab.LengthSquared();
            if (len2 < 1e-12f) return (p - a).Length();
            var t = Math.Clamp(Vector2.Dot(p - a, ab) / len2, 0f, 1f);
            return (p - (a + ab * t)).Length();
        }
    }

    private sealed class PavedMask
    {
        private const int MaxCells = 2048;
        /// <summary>
        /// One bit per layer rather than one flag, so a bridge deck and the road under it do not
        /// claim the same ground. Bit 0 is layer -1 and bit 7 is layer 6; anything outside that
        /// clamps to an end, which merges the rare deep stack and never merges a bridge with the
        /// surface. A byte rather than an int because a dense tile holds about 640,000 cells.
        /// </summary>
        private readonly byte[] _cells;

        /// <summary>The bit a layer tag occupies, clamped to the eight this holds.</summary>
        private static byte Bit(int layer) => (byte)(1 << Math.Clamp(layer + 1, 0, 7));
        private readonly int _nx, _ny;
        private readonly double _cellX, _cellY;

        public PavedMask(Extent extent, double unitsPerMetre, double cellMetres)
        {
            // Never so many cells that a tile pays for the array more than for the roads.
            var want = cellMetres * unitsPerMetre;
            _nx = Math.Clamp((int)Math.Ceiling(extent.Width / want), 1, MaxCells);
            _ny = Math.Clamp((int)Math.Ceiling(extent.Height / want), 1, MaxCells);
            _cellX = extent.Width / _nx;
            _cellY = extent.Height / _ny;
            _cells = new byte[_nx * _ny];
        }

        /// <summary>
        /// Marks the ground a street covers. Along the segments rather than at the samples: the
        /// samples are as far apart as the resampling step, and a row of discs that far apart
        /// leaves gaps the moment the step grows past the width of the road.
        /// </summary>
        public void Stamp(Along[] path, double radius, int layer)
        {
            if (radius <= 0) return;
            var bit = Bit(layer);
            var walk = Math.Min(_cellX, _cellY);
            if (path.Length == 1) { Disc(path[0].Point, radius, bit); return; }
            for (var i = 0; i + 1 < path.Length; i++)
            {
                var a = path[i].Point;
                var b = path[i + 1].Point;
                var pieces = walk > 0 ? Math.Max((int)Math.Ceiling((b - a).Length() / walk), 1) : 1;
                for (var k = 0; k <= pieces; k++)
                    Disc(Vector2.Lerp(a, b, (float)k / pieces), radius, bit);
            }
        }

        private void Disc(Vector2 at, double radius, byte bit)
        {
            var x0 = (int)Math.Floor((at.X - radius) / _cellX);
            var x1 = (int)Math.Floor((at.X + radius) / _cellX);
            var y0 = (int)Math.Floor((at.Y - radius) / _cellY);
            var y1 = (int)Math.Floor((at.Y + radius) / _cellY);
            for (var y = Math.Max(y0, 0); y <= Math.Min(y1, _ny - 1); y++)
                for (var x = Math.Max(x0, 0); x <= Math.Min(x1, _nx - 1); x++)
                    _cells[y * _nx + x] |= bit;
        }

        /// <summary>Whether a single point lies on ground a street on the same layer already marked.</summary>
        public bool Covers(Vector2 p, int layer)
        {
            var x = (int)Math.Floor(p.X / _cellX);
            var y = (int)Math.Floor(p.Y / _cellY);
            if (x < 0 || y < 0 || x >= _nx || y >= _ny) return false;
            return (_cells[y * _nx + x] & Bit(layer)) != 0;
        }

        /// <summary>
        /// Whether most of a path lies on ground a street already covers. Most, not any: a
        /// footway that merely crosses a road is a crossing and is still worth drawing, while one
        /// that runs the length of an avenue is that avenue's pavement under another name.
        /// </summary>
        public bool MostlyCovers(Along[] path, int layer)
        {
            var bit = Bit(layer);
            var hits = 0;
            foreach (var at in path)
            {
                var x = (int)Math.Floor(at.Point.X / _cellX);
                var y = (int)Math.Floor(at.Point.Y / _cellY);
                if (x < 0 || y < 0 || x >= _nx || y >= _ny) continue;
                if ((_cells[y * _nx + x] & bit) != 0) hits++;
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
    /// <summary>
    /// One station along a road's centreline: where it is, which way is sideways, how far along
    /// it is, and how high the ground is at each edge of the whole ribbon there.
    /// </summary>
    /// <param name="GroundLeft">The ground at <paramref name="Edge"/> to the left.</param>
    /// <param name="GroundRight">The ground at <paramref name="Edge"/> to the right.</param>
    /// <param name="Edge">
    /// How far out those two heights were taken, in map units: as far as this road draws
    /// anything, so every band of it lands between them.
    ///
    /// <para>Two heights and a straight line between them, rather than a height each band
    /// samples for itself. A band is a chord between stations, and the ground is allowed to lie
    /// a third of a metre below it before the line is split, so a marking cut from the middle of
    /// that chord and sampled against the true ground came out inside the asphalt it was painted
    /// on: over a 0.28 m dip, 21 strokes in 39. Interpolating from the same two heights makes
    /// the centimetre each band is lifted by the whole of the difference between them.</para>
    ///
    /// <para>The two edges rather than one centre, which was tried and is worse: a road laid
    /// across a hillside is not level, and holding it level lifts it off the slope. On Lombard
    /// Street it floated the asphalt two metres clear of the ground it is cut into.</para>
    /// </param>
    private readonly record struct Along(
        Vector2 Point, Vector2 Side, double Length,
        float GroundLeft, float GroundRight, double Edge)
    {
        /// <summary>The ribbon's height at a sideways offset, across the straight between its edges.</summary>
        public float GroundAt(double offset)
        {
            if (Edge <= 0) return GroundLeft;
            var t = (float)Math.Clamp((offset + Edge) / (Edge * 2), 0, 1);
            return GroundRight + (GroundLeft - GroundRight) * t;
        }
    }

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
            result[i] = new Along(dense[i], new Vector2(-d.Y, d.X), travelled, 0f, 0f, 0);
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
        double offset, double half, double lift,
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
            Quad(mesh, a, b, offset, half, lift);
        }
    }

    /// <summary>
    /// The points where two different carriageways meet.
    ///
    /// <para>A vector tile hands out ways, not a graph, but two ways that meet share a vertex
    /// exactly: the coordinates are integers in tile space, so a node is the same number in both.
    /// A vertex used by more than one road is therefore a junction, and a way that merely changes
    /// its name mid-block -- which also ends a way -- is not.</para>
    /// </summary>
    private static HashSet<long> JunctionNodes(
        IReadOnlyList<TileRoad> roads, Extent extent, double scaleX, double scaleY)
    {
        var owner = new Dictionary<long, int>();
        var shared = new HashSet<long>();
        for (var r = 0; r < roads.Count; r++)
        {
            if (roads[r].Tunnel || !RoadOptions.IsCarriageway(roads[r].Class)) continue;
            foreach (var p in roads[r].Line)
            {
                var key = NodeKey(p);
                if (!owner.TryAdd(key, r) && owner[key] != r) shared.Add(key);
            }
        }
        return shared;
    }

    /// <summary>A tile-space vertex as one number, so two ways that share it agree.</summary>
    private static long NodeKey(Vector2 tileSpace) =>
        ((long)Math.Round(tileSpace.X) << 20) ^ (long)Math.Round(tileSpace.Y);

    /// <summary>
    /// A band laid along a whole way, skipping wherever the mask says another road's asphalt is
    /// already there.
    ///
    /// <para>The cut is found by probing and then drawn as whole runs, not as one quad per probe:
    /// a pavement that is clear for a hundred metres is still two triangles.</para>
    /// </summary>
    private static void EmitClear(
        MeshBuilder mesh, Along[] path, double total, double offset, double half, double lift,
        AsphaltIndex blocked, double probeStep, int layer)
    {
        // Strides along at the resampling step and narrows down only where the answer changes,
        // rather than testing every metre of every pavement in the tile. A kerb is one place on a
        // long ribbon, so the coarse walk is nearly all of the work and the bisection is paid for
        // only at junctions. Testing every metre outright cost a South Beach tile 44 ms.
        var stride = Math.Max(probeStep * CoarseProbes, 1e-3);
        bool Clear(double at) => !blocked.Covers(PointAt(path, at, offset), layer);

        double Edge(double clear, double covered)
        {
            for (var k = 0; k < BisectSteps; k++)
            {
                var mid = (clear + covered) * 0.5;
                if (Clear(mid)) clear = mid; else covered = mid;
            }
            return clear;
        }

        var start = -1.0;
        var was = 0.0;
        var wasClear = false;
        for (var i = 0; ; i++)
        {
            var at = Math.Min(i * stride, total);
            var clear = Clear(at);
            if (i > 0 && clear != wasClear)
            {
                // The kerb is between the last probe and this one.
                var edge = clear ? Edge(at, was) : Edge(was, at);
                if (clear) start = edge;
                else { if (edge > start && start >= 0) Emit(mesh, path, start, edge, offset, half, lift); start = -1; }
            }
            else if (clear && start < 0) start = at;
            was = at; wasClear = clear;
            if (at >= total) break;
        }
        if (start >= 0 && wasClear && total > start) Emit(mesh, path, start, total, offset, half, lift);
    }

    /// <summary>Where a given arc position and sideways offset lands.</summary>
    private static Vector2 PointAt(Along[] path, double s, double offset) =>
        Offset(StationAt(path, s), offset);

    private static Along Lerp(in Along a, in Along b, float t) => new(
        Vector2.Lerp(a.Point, b.Point, t),
        Vector2.Normalize(Vector2.Lerp(a.Side, b.Side, t)) is var s && float.IsFinite(s.X) ? s : a.Side,
        a.Length + (b.Length - a.Length) * t,
        a.GroundLeft + (b.GroundLeft - a.GroundLeft) * t,
        a.GroundRight + (b.GroundRight - a.GroundRight) * t,
        a.Edge);

    private static void Quad(
        MeshBuilder mesh, in Along a, in Along b,
        double offset, double half, double lift)
    {
        var al = Offset(a, offset + half);
        var ar = Offset(a, offset - half);
        var bl = Offset(b, offset + half);
        var br = Offset(b, offset - half);

        // Left, right, right, left along the direction of travel: counter-clockwise seen from
        // above, which is the winding whose cross product points at the sky.
        // Each corner's height read off its own road's straight between its own edges, so the
        // asphalt, the kerb and the paint all lie on one surface however the ground tilts.
        var gal = a.GroundAt(offset + half);
        var gar = a.GroundAt(offset - half);
        var gbl = b.GroundAt(offset + half);
        var gbr = b.GroundAt(offset - half);
        Triangle(mesh, al, gal, ar, gar, br, gbr, lift);
        Triangle(mesh, al, gal, br, gbr, bl, gbl, lift);
    }

    private static Vector2 Offset(in Along a, double by) =>
        new((float)(a.Point.X + a.Side.X * by), (float)(a.Point.Y + a.Side.Y * by));

    private static void Triangle(
        MeshBuilder mesh, Vector2 a, float ga, Vector2 b, float gb, Vector2 c, float gc, double lift)
    {
        var z = (float)lift;
        mesh.AddTriangle(
            new Vector3(a.X, a.Y, z), ga,
            new Vector3(b.X, b.Y, z), gb,
            new Vector3(c.X, c.Y, z), gc);
    }

    private static void AddMarkings(
        MeshBuilder mesh, Along[] path, in TileRoad road,
        double halfUnits, double widthMetres, double unitsPerMetre,
        Extent extent, HashSet<long> junctions, bool stopLines)
    {
        // A lane and a half carries nothing. Everything wider than that does, residential streets
        // included: in a city grid almost every street is one, and leaving them bare left the map
        // looking unfinished at exactly the range this feature exists for.
        if (!RoadOptions.IsMarked(road.Class)) return;

        var total = path[^1].Length;
        var trim = TrimMetres * unitsPerMetre;
        // Markings stop short of a junction, which is the one place no road is painted through.
        // A way also ends where its name changes and where the tile cut it, and neither is a
        // junction: trimming at a name change leaves a bare patch mid-block, and trimming at a
        // tile cut leaves a gap in the paint at every seam on the map.
        var startsAtJunction = road.Line.Length > 0
            && junctions.Contains(NodeKey(road.Line[0])) && Ends(path[0].Point, extent);
        var endsAtJunction = road.Line.Length > 0
            && junctions.Contains(NodeKey(road.Line[^1])) && Ends(path[^1].Point, extent);
        var from = startsAtJunction ? trim : 0;
        var to = total - (endsAtJunction ? trim : 0);

        var lift = (BiasMetres + MarkingLift) * unitsPerMetre;
        var half = MarkingWidthMetres * 0.5 * unitsPerMetre;
        var dash = DashMetres * unitsPerMetre;
        var gap = GapMetres * unitsPerMetre;
        // Markings, unlike the surfaces under them, are clipped to the tile's own ground. Two
        // tiles drawing the same stretch of asphalt is invisible, being the same grey in the same
        // place; two tiles drawing the same dashes is not, because each counts its dashes from
        // its own copy of the way and the two patterns land out of step.
        var clip = new Box(extent.Width, extent.Height);

        // The stop line goes in whether or not there is room for lane markings between the
        // junctions: a short block is exactly where it shows.
        if (stopLines)
        {
            var bar = StopLineWidthMetres * 0.5 * unitsPerMetre;
            var back = StopLineSetbackMetres * unitsPerMetre;
            // Across the lanes the stopping traffic uses. On a two-way street that is its own
            // half; on a one-way street the whole width, and only at the end it runs towards.
            // Side is the left normal, so the right-hand half is the negative offset.
            var lane = road.OneWay ? 0 : -halfUnits * 0.5;
            var reach = road.OneWay ? halfUnits : halfUnits * 0.5;
            if (endsAtJunction && total > back + bar * 2)
                StopLine(mesh, path, total - back, lane, reach, bar, lift, clip);
            if (startsAtJunction && !road.OneWay && total > back + bar * 2)
                StopLine(mesh, path, back, halfUnits * 0.5, halfUnits * 0.5, bar, lift, clip);
        }

        if (to <= from) return;

        void Dashed(double offset)
        {
            for (var s = from; s < to; s += dash + gap)
                Emit(mesh, path, s, Math.Min(s + dash, to), offset, half, lift, clip);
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
                Emit(mesh, path, from, to, inset, half, lift, clip);
                Emit(mesh, path, from, to, -inset, half, lift, clip);
            }
        }
    }

    /// <summary>
    /// A bar painted across the road at one arc position: the line traffic stops at.
    ///
    /// Drawn as a short band running sideways, which the band code cannot do because it runs
    /// along the way, so the quad is laid out here from the station's own axes.
    /// </summary>
    private static void StopLine(
        MeshBuilder mesh, Along[] path, double at, double centreOffset, double reach,
        double halfThickness, double lift, Box clip)
    {
        var mid = StationAt(path, at);
        var side = mid.Side;
        var ahead = new Vector2(side.Y, -side.X);     // along the way, from the sideways normal
        var centre = Offset(mid, centreOffset);
        if (!clip.Holds(centre)) return;

        var l = centre + side * (float)reach;
        var r = centre - side * (float)reach;
        var t = ahead * (float)halfThickness;
        var g = mid.GroundAt(centreOffset);
        var z = (float)lift;
        // Counter-clockwise seen from above, the winding whose normal points at the sky.
        var a = l - t; var b = r - t; var c = r + t; var d = l + t;
        mesh.AddTriangle(new Vector3(a.X, a.Y, z), g, new Vector3(b.X, b.Y, z), g, new Vector3(c.X, c.Y, z), g);
        mesh.AddTriangle(new Vector3(a.X, a.Y, z), g, new Vector3(c.X, c.Y, z), g, new Vector3(d.X, d.Y, z), g);
    }

    /// <summary>
    /// The station at an arc position, interpolated.
    ///
    /// Found by halving rather than by walking from the start: the kerb search asks this hundreds
    /// of times for one road, and walking made the whole thing quadratic in the number of
    /// stations. A South Beach tile took 38 ms that way and 20 ms this way.
    /// </summary>
    private static Along StationAt(Along[] path, double s)
    {
        var lo = 0;
        var hi = path.Length - 1;
        while (hi - lo > 1)
        {
            var mid = (lo + hi) / 2;
            if (path[mid].Length <= s) lo = mid; else hi = mid;
        }
        var s0 = path[lo].Length;
        var s1 = path[hi].Length;
        if (hi <= lo || s1 <= s0) return path[^1];
        return Lerp(path[lo], path[hi], (float)Math.Clamp((s - s0) / (s1 - s0), 0, 1));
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
            Triangle(mesh, a, ground(a.X, a.Y), b, ground(b.X, b.Y), c, ground(c.X, c.Y), lift);
    }
}
