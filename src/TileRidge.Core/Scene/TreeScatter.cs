using System.Numerics;
using TileRidge.Gl;
using TileRidge.Tiles;

namespace TileRidge.Scene;

/// <summary>
/// One planted tree, in the tile's own coordinates, before it knows what it stands on.
/// </summary>
/// <param name="X">Tile-local x, in tile units.</param>
/// <param name="Y">Tile-local y, in tile units, running north to south as the format does.</param>
/// <param name="HeightMetres">How tall it is.</param>
/// <param name="Yaw">Which way it faces, in radians. Nothing about a tree is symmetrical enough
/// for this to be skipped: a wood of identically oriented crowns reads as a pattern.</param>
/// <param name="Species">Which model it wears.</param>
/// <param name="Order">A hash of where it stands, used to shuffle the planting so that drawing
/// only the first so many of them thins a wood evenly instead of cropping it.</param>
public readonly record struct TreePlant(
    float X, float Y, float HeightMetres, float Yaw, TreeSpecies Species,
    float R, float G, float B, uint Order);

/// <summary>
/// Plants trees over the wooded and planted ground of one vector tile.
///
/// Deterministic: everything about a tree — where it stands, which species it is, how tall, which
/// way it faces, its shade of green — comes from a hash of the tile and the grid cell. The same
/// tile planted twice comes out identical, which is what lets a tile be dropped and refetched
/// without the wood changing, and what lets a rendered flight be reproduced frame for frame.
///
/// The per-tile cap thins rather than crops. Planting until the cap is reached and then stopping
/// fills the northern strip of a wood and leaves the rest bare, because the rows are walked in
/// order — which is exactly what the first version of this did. Instead the candidate cells are
/// estimated from the ring areas before anything is planted, cells are accepted at the rate that
/// estimate implies, and whatever still overshoots is trimmed by hashed order, which is uniform
/// over the tile by construction.
///
/// The layout is a jittered grid rather than true Poisson disc sampling. A grid cell per tree
/// with the tree moved off the centre by up to a third of a cell gives a spacing that varies the
/// way a planted wood's does, at a fraction of the cost: the alternative needs a spatial index
/// and rejection sampling per candidate, on the thread that decodes tiles.
///
/// Whether a cell is inside its polygon is answered a row at a time, by crossing the row against
/// every edge of the outline and of its holes and filling between alternate crossings. Testing
/// each candidate point against the whole ring instead was what made the building classifier slow
/// enough to be worth fixing, and a wood has hundreds of times more candidates than a tile has
/// buildings.
/// </summary>
public static class TreeScatter
{
    // How many meshes a tree is drawn from is no longer fixed: it is whatever the
    // TreeModelSet in use has parts, because an imported model of five materials needs five of
    // them. TreeModelSet.BuiltIn still has the seven this started with.

    /// <summary>
    /// How many thinning levels a tile is packed with. Drawing level <c>k</c> of a slot draws
    /// every tree whose hashed order falls in the first <c>(k+1)/Levels</c> of the range — the
    /// same set of trees in every slot, so a canopy is drawn exactly when its trunk is.
    /// </summary>
    public const int Levels = 4;

    /// <summary>
    /// The slot a species' canopy is drawn from in <see cref="TreeModelSet.BuiltIn"/>. Says
    /// nothing about any other set, whose parts are its own.
    /// </summary>
    public static int CanopySlot(TreeSpecies species) => (int)species;

    /// <summary>
    /// The slot a trunk is drawn from in <see cref="TreeModelSet.BuiltIn"/>, or -1 for a
    /// species that has none.
    /// </summary>
    public static int TrunkSlot(TreeSpecies species) => species switch
    {
        TreeSpecies.Bush => -1,
        TreeSpecies.Palm => 6,
        _ => 5,
    };

    /// <summary>
    /// Which of a species' whole trees a plant is drawn as, from its hashed order.
    ///
    /// Rehashed rather than taken from the order directly, because the order is also what the
    /// thinning levels threshold on: left correlated, dropping to a quarter detail would drop a
    /// quarter of the variants with it rather than a quarter of every variant.
    /// </summary>
    public static int VariantIndex(uint order, int count) =>
        count <= 1 ? 0 : (int)(Mix(order ^ 0x9E3779B9u) % (uint)count);

    /// <summary>
    /// A per-tree multiplier on its model's colours, so a wood of one model is not one colour.
    /// Exactly one when the set asks for no jitter, which is what keeps the built-in shapes
    /// drawing precisely as they did before the models arrived.
    /// </summary>
    public static float Shade(float jitter, uint order) =>
        jitter <= 0f ? 1f : 1f + (Unit(Mix(order ^ 0x5F356495u)) - 0.5f) * 2f * jitter;

    /// <summary>The highest hashed order a thinning level draws.</summary>
    public static uint OrderThreshold(int level) =>
        level >= Levels - 1 ? uint.MaxValue : (uint)((level + 1) / (double)Levels * uint.MaxValue);

    /// <summary>
    /// Plants every area of one tile into <paramref name="into"/>.
    /// </summary>
    /// <param name="areas">The tile's greenery, as <see cref="VectorTileReader.ReadGreenery"/> read it.</param>
    /// <param name="tileExtent">The tile's coordinate extent, normally 4096.</param>
    /// <param name="metresPerTileUnit">Ground metres to one tile unit, at this tile's latitude.</param>
    /// <param name="latitudeDegrees">The tile's latitude, which decides what grows there.</param>
    /// <param name="options">Density, bushes and the per-tile cap.</param>
    /// <param name="seed">A hash of the tile key, so two tiles never plant the same wood.</param>
    /// <param name="into">
    /// Receives the plants, sorted by <see cref="TreePlant.Order"/> and no more numerous than
    /// <see cref="TreeOptions.MaxPerTile"/>.
    /// </param>
    public static void Plant(
        IReadOnlyList<TileGreen> areas,
        int tileExtent,
        double metresPerTileUnit,
        double latitudeDegrees,
        TreeOptions options,
        uint seed,
        List<TreePlant> into,
        IReadOnlyList<TileWater>? water = null,
        int waterTileExtent = 0)
    {
        if (areas.Count == 0 || tileExtent <= 0 || metresPerTileUnit <= 0) return;

        // Water to keep out of, in this layer's own coordinates.
        //
        // A lake inside a wood is sometimes a hole in the wood's own outline, which the holes
        // below already handle, and sometimes a feature of its own in the water layer overlapping
        // a wood that does not know about it - the Amsterdamse Bos is the second kind, and used
        // to come out as a wood full of trees standing in a lake. Only the second kind needs
        // this; the first costs nothing because a point in a hole never reaches the test.
        var lakes = WaterToKeepOutOf(water, waterTileExtent, tileExtent);

        // What grows at this latitude. Conifers take over from broadleaves going north or south,
        // and palms stop well before the temperate zone: a palm on a Toronto boulevard is the
        // single most obvious thing a scatter like this can get wrong.
        var lat = Math.Abs(latitudeDegrees);
        var coniferShare = (float)Math.Clamp((lat - 33.0) / 23.0, 0.0, 0.78);
        var palms = lat <= 31.0;

        var crossings = new List<float>(32);

        // What fraction of the candidate cells to plant, so that a tile over its cap comes out
        // thinned evenly instead of planted from the north edge until the cap runs out. The
        // estimate is the ring areas over the cell area, which needs no scanline pass at all.
        var acceptance = Acceptance(areas, tileExtent, metresPerTileUnit, options);
        // A backstop against an estimate that came out low on a shape the area does not describe
        // well. With the acceptance rate right this never binds; what it prevents is a decode
        // thread planting a million trees before the trim notices.
        var ceiling = Math.Max(options.MaxPerTile * 4, 1024);
        var firstPlant = into.Count;

        foreach (var area in areas)
        {
            if (into.Count - firstPlant >= ceiling) break;

            var (cover, spacingMetres) = TreeRules.For(area.Class, area.Subclass);
            if (cover == TreeCover.None) continue;
            if (cover == TreeCover.Scrub && !options.Bushes) continue;

            var cell = (float)(spacingMetres / options.Density / metresPerTileUnit);
            if (!float.IsFinite(cell) || cell <= 0.01f) continue;

            Bounds(area.Outer, out var minX, out var minY, out var maxX, out var maxY);
            // Tiles carry a buffer of their neighbours' ground, so a wood crossing an edge is in
            // both tiles. Clamping to the tile means exactly one of them plants each tree.
            minX = MathF.Max(minX, 0f); minY = MathF.Max(minY, 0f);
            maxX = MathF.Min(maxX, tileExtent); maxY = MathF.Min(maxY, tileExtent);
            if (maxX <= minX || maxY <= minY) continue;

            var firstRow = (int)MathF.Floor(minY / cell);
            var lastRow = (int)MathF.Ceiling(maxY / cell);
            // A degenerate ring, or a density that would plant millions: refuse rather than hang
            // the decode thread on a tile nobody will look at.
            if (lastRow - firstRow > 20_000) continue;

            for (var row = firstRow; row <= lastRow; row++)
            {
                if (into.Count - firstPlant >= ceiling) break;

                var y = (row + 0.5f) * cell;
                if (y < minY || y > maxY) continue;

                crossings.Clear();
                AddCrossings(area.Outer, y, crossings);
                foreach (var hole in area.Holes) AddCrossings(hole, y, crossings);
                if (crossings.Count < 2) continue;
                crossings.Sort();

                for (var i = 0; i + 1 < crossings.Count; i += 2)
                {
                    var x0 = crossings[i];
                    var x1 = crossings[i + 1];
                    if (x1 <= 0f || x0 >= tileExtent) continue;

                    var firstCell = (int)MathF.Floor(x0 / cell);
                    var lastCell = (int)MathF.Ceiling(x1 / cell);
                    for (var column = firstCell; column <= lastCell; column++)
                    {
                        var centre = (column + 0.5f) * cell;
                        if (centre < x0 || centre > x1) continue;

                        var h = Hash(seed, column, row);
                        // Thinning first, on its own hash, so that the tree a cell would have
                        // grown is the same tree whatever the rate: turning the density down
                        // removes trees rather than moving the survivors.
                        if (acceptance < 1f && Unit(Mix(h ^ 0x7ED55D16u)) >= acceptance) continue;

                        var jx = centre + (Unit(h) - 0.5f) * cell * 0.66f;
                        var h2 = Mix(h ^ 0x9E3779B9u);
                        // Less jitter across the row than along it: the row is where the point
                        // was tested for being inside, and a point thrown far off it can land in
                        // a hole the test said it was clear of.
                        var jy = y + (Unit(h2) - 0.5f) * cell * 0.46f;
                        if (jx < 0f || jx >= tileExtent || jy < 0f || jy >= tileExtent) continue;
                        // The row said the cell was clear of the holes; the jitter can still have
                        // thrown the tree into one near its edge. Overhanging the outline is
                        // invisible — a wood is not drawn with a boundary — but a tree standing
                        // in a lake is the one artifact of this that anybody would notice, so the
                        // holes, and only the holes, are tested again at the point itself.
                        if (InAnyHole(area.Holes, jx, jy)) continue;
                        if (InAnyLake(lakes, jx, jy)) continue;

                        var h3 = Mix(h2 ^ 0x85EBCA6Bu);
                        var h4 = Mix(h3 ^ 0xC2B2AE35u);
                        var species = Pick(cover, coniferShare, palms, Unit(h3));
                        var (lo, hi) = HeightRange(species, cover);
                        var height = lo + (hi - lo) * Unit(h4);
                        var (r, g, b) = Foliage(species, Unit(Mix(h4 ^ 0x27D4EB2Fu)));

                        into.Add(new TreePlant(
                            jx, jy, height,
                            Unit(Mix(h ^ 0x165667B1u)) * MathF.PI * 2f,
                            species, r, g, b,
                            Order: Mix(h ^ 0x9E3779B1u ^ seed)));
                        if (into.Count - firstPlant >= ceiling) break;
                    }
                }
            }
        }

        // Sorted by hashed order, and trimmed to the cap if the estimate still left it over.
        // Both matter downstream: the order is what lets a prefix of a slot be drawn as an even
        // sample of the wood, and trimming by that same order keeps the trim even too.
        into.Sort(static (a, b) => a.Order.CompareTo(b.Order));
        if (into.Count > options.MaxPerTile) into.RemoveRange(options.MaxPerTile, into.Count - options.MaxPerTile);
    }

    /// <summary>
    /// What fraction of the candidate cells to plant, from the ground each area covers.
    ///
    /// Area over cell area is a good estimate of how many cells a polygon holds and costs one
    /// pass over its points, where counting the cells properly costs the whole scanline fill.
    /// </summary>
    private static float Acceptance(
        IReadOnlyList<TileGreen> areas, int tileExtent, double metresPerTileUnit, TreeOptions options)
    {
        double cells = 0;
        foreach (var area in areas)
        {
            var (cover, spacingMetres) = TreeRules.For(area.Class, area.Subclass);
            if (cover == TreeCover.None) continue;
            if (cover == TreeCover.Scrub && !options.Bushes) continue;

            var cell = spacingMetres / options.Density / metresPerTileUnit;
            if (!double.IsFinite(cell) || cell <= 0.01) continue;

            var ground = Math.Abs(Area(area.Outer));
            foreach (var hole in area.Holes) ground -= Math.Abs(Area(hole));
            if (ground <= 0) continue;

            // Only the part inside the tile counts: a wood crossing an edge is in both tiles and
            // each plants its own share, so the whole ring's area would overstate this one's.
            Bounds(area.Outer, out var minX, out var minY, out var maxX, out var maxY);
            var whole = (double)(maxX - minX) * (maxY - minY);
            if (whole > 0)
            {
                var insideX = Math.Max(0.0, Math.Min(maxX, tileExtent) - Math.Max(minX, 0f));
                var insideY = Math.Max(0.0, Math.Min(maxY, tileExtent) - Math.Max(minY, 0f));
                ground *= Math.Clamp(insideX * insideY / whole, 0.0, 1.0);
            }
            cells += ground / (cell * cell);
        }
        if (cells <= options.MaxPerTile) return 1f;
        return (float)Math.Clamp(options.MaxPerTile / cells, 1e-4, 1.0);
    }

    /// <summary>Twice the signed area of a ring.</summary>
    private static double Area(Vector2[] ring)
    {
        double sum = 0;
        for (var i = 0; i < ring.Length; i++)
        {
            var a = ring[i];
            var b = ring[(i + 1) % ring.Length];
            sum += (double)a.X * b.Y - (double)b.X * a.Y;
        }
        return sum / 2.0;
    }

    /// <summary>Whether a point has landed inside one of a feature's inner rings.</summary>
    /// <summary>A water body's outline with its bounding box and its islands, ready to test against.</summary>
    private readonly record struct Lake(Vector2[] Outer, Vector2[][] Islands,
                                        float MinX, float MinY, float MaxX, float MaxY);

    /// <summary>
    /// The water in a tile, in the greenery layer's coordinates and with a bounding box each.
    ///
    /// The box is the whole reason this is precomputed. A city tile carries up to a hundred
    /// bodies and a wood carries thousands of candidate points, and all but a handful of those
    /// pairs are decided by four comparisons rather than by walking a ring of eighty vertices.
    /// Swimming pools are left out: a tree does not grow in one, but nor does a wood overlap one,
    /// and they outnumber every other body several times over.
    /// </summary>
    private static Lake[] WaterToKeepOutOf(
        IReadOnlyList<TileWater>? water, int waterTileExtent, int tileExtent)
    {
        if (water is null || water.Count == 0 || waterTileExtent <= 0) return [];
        var scale = (float)tileExtent / waterTileExtent;

        var lakes = new List<Lake>(water.Count);
        foreach (var body in water)
        {
            if (body.Kind == WaterKind.SwimmingPool) continue;
            if (body.Outer.Length < 3) continue;

            var outer = Scaled(body.Outer, scale);
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            foreach (var p in outer)
            {
                if (p.X < minX) minX = p.X;
                if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.Y > maxY) maxY = p.Y;
            }

            var islands = new Vector2[body.Holes.Length][];
            for (var i = 0; i < islands.Length; i++) islands[i] = Scaled(body.Holes[i], scale);
            lakes.Add(new Lake(outer, islands, minX, minY, maxX, maxY));
        }
        return [.. lakes];

        static Vector2[] Scaled(Vector2[] ring, float scale)
        {
            if (scale == 1f) return ring;
            var result = new Vector2[ring.Length];
            for (var i = 0; i < ring.Length; i++) result[i] = ring[i] * scale;
            return result;
        }
    }

    /// <summary>
    /// Whether a point is on water: inside a body and not on an island in it.
    ///
    /// An island counts as dry, which is the right answer and not merely a cheap one - an island
    /// in a lake is as likely to be wooded as the shore around it, and a scatter that flooded it
    /// would be making the same mistake in the other direction.
    /// </summary>
    private static bool InAnyLake(Lake[] lakes, float x, float y)
    {
        foreach (var lake in lakes)
        {
            if (x < lake.MinX || x > lake.MaxX || y < lake.MinY || y > lake.MaxY) continue;
            if (!InRing(lake.Outer, x, y)) continue;
            if (InAnyHole(lake.Islands, x, y)) continue;
            return true;
        }
        return false;
    }

    /// <summary>Whether a point is inside one ring, by crossing count.</summary>
    private static bool InRing(Vector2[] ring, float x, float y)
    {
        var inside = false;
        var previous = ring[^1];
        foreach (var point in ring)
        {
            if (previous.Y <= y != point.Y <= y)
            {
                var t = (y - previous.Y) / (point.Y - previous.Y);
                if (x < previous.X + t * (point.X - previous.X)) inside = !inside;
            }
            previous = point;
        }
        return inside;
    }

    private static bool InAnyHole(Vector2[][] holes, float x, float y)
    {
        foreach (var hole in holes)
        {
            if (hole.Length < 3) continue;
            var inside = false;
            var previous = hole[^1];
            foreach (var point in hole)
            {
                if (previous.Y <= y != point.Y <= y)
                {
                    var t = (y - previous.Y) / (point.Y - previous.Y);
                    if (x < previous.X + t * (point.X - previous.X)) inside = !inside;
                }
                previous = point;
            }
            if (inside) return true;
        }
        return false;
    }

    private static TreeSpecies Pick(TreeCover cover, float coniferShare, bool palms, float roll)
    {
        if (cover == TreeCover.Scrub) return TreeSpecies.Bush;

        if (roll < coniferShare) return TreeSpecies.Conifer;
        var rest = (roll - coniferShare) / MathF.Max(1f - coniferShare, 1e-4f);

        // Palms are planted, not wild, so they appear in parks and gardens rather than in woods.
        if (palms && cover == TreeCover.Parkland && rest < 0.34f) return TreeSpecies.Palm;
        // A few uprights among the rounded crowns. They read as a different tree at any distance
        // because it is the silhouette that differs, not the colour.
        return rest > 0.86f ? TreeSpecies.Columnar : TreeSpecies.Broadleaf;
    }

    private static (float Low, float High) HeightRange(TreeSpecies species, TreeCover cover) =>
        (species, cover) switch
        {
            (TreeSpecies.Bush, _) => (0.8f, 2.2f),
            (TreeSpecies.Palm, _) => (6f, 13f),
            (TreeSpecies.Conifer, TreeCover.Woodland) => (10f, 27f),
            (TreeSpecies.Conifer, _) => (6f, 14f),
            (TreeSpecies.Columnar, TreeCover.Woodland) => (11f, 23f),
            (TreeSpecies.Columnar, _) => (8f, 16f),
            (_, TreeCover.Woodland) => (9f, 21f),
            _ => (5f, 13f),
        };

    private static (float R, float G, float B) Foliage(TreeSpecies species, float roll)
    {
        // One base per species with a spread around it, rather than one green for everything. A
        // wood of a single colour reads as a painted surface however good the silhouettes are.
        var (r, g, b) = species switch
        {
            TreeSpecies.Conifer => (0.17f, 0.31f, 0.21f),
            TreeSpecies.Palm => (0.33f, 0.47f, 0.22f),
            TreeSpecies.Bush => (0.31f, 0.42f, 0.24f),
            TreeSpecies.Columnar => (0.30f, 0.45f, 0.24f),
            _ => (0.26f, 0.42f, 0.22f),
        };
        var lift = 0.80f + roll * 0.46f;
        // Warmer as it lightens, which is how a crown catching the sun differs from one in shade.
        return (MathF.Min(r * lift * 1.08f, 1f), MathF.Min(g * lift, 1f), MathF.Min(b * lift * 0.94f, 1f));
    }

    /// <summary>Where a row crosses a ring, for an even-odd fill. The ring need not be closed.</summary>
    private static void AddCrossings(Vector2[] ring, float y, List<float> into)
    {
        if (ring.Length < 3) return;
        var previous = ring[^1];
        foreach (var point in ring)
        {
            // Half-open on purpose: a row passing exactly through a vertex is counted once, not
            // twice, so the parity of the fill cannot flip where two edges meet.
            if (previous.Y <= y != point.Y <= y)
            {
                var t = (y - previous.Y) / (point.Y - previous.Y);
                into.Add(previous.X + t * (point.X - previous.X));
            }
            previous = point;
        }
    }

    private static void Bounds(Vector2[] ring, out float minX, out float minY, out float maxX, out float maxY)
    {
        minX = minY = float.MaxValue;
        maxX = maxY = float.MinValue;
        foreach (var p in ring)
        {
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
    }

    /// <summary>A hash of a grid cell in a tile. Stable across runs, machines and backends.</summary>
    public static uint Hash(uint seed, int column, int row) =>
        Mix(seed ^ Mix((uint)column * 0x9E3779B1u ^ Mix((uint)row * 0x85EBCA77u)));

    private static uint Mix(uint h)
    {
        h ^= h >> 16; h *= 0x7FEB352Du;
        h ^= h >> 15; h *= 0x846CA68Bu;
        h ^= h >> 16;
        return h;
    }

    /// <summary>A hash as a number in [0,1).</summary>
    public static float Unit(uint h) => (h >> 8) * (1f / 16777216f);

    /// <summary>
    /// Turns planted trees into instances, grouped by the mesh each is drawn from.
    ///
    /// Positions come out relative to the tile's own south-west corner, as the building mesh's
    /// vertices do, and the height goes in as map units so the shader's own metres-to-units of
    /// one leaves it alone. Elevation stays in metres, in the instance's z, which is where the
    /// ground exaggeration is applied — so moving the exaggeration slider moves the trees with
    /// the hill and nothing has to be packed again.
    /// </summary>
    /// <param name="plants">The tile's trees, already sorted by <see cref="TreePlant.Order"/>.</param>
    /// <param name="originX">The tile's west edge in map units.</param>
    /// <param name="originY">The tile's south edge in map units.</param>
    /// <param name="northEdgeY">The tile's north edge; rows run south from it.</param>
    /// <param name="scaleX">Map units to one tile unit, east-west.</param>
    /// <param name="scaleY">Map units to one tile unit, north-south.</param>
    /// <param name="unitsPerMetre">Map units to one metre at this tile's latitude.</param>
    /// <param name="sampleGround">Elevation in metres, or null where it has not arrived.</param>
    /// <param name="models">
    /// The meshes to draw them from, which decides how many slots there are and what colour
    /// each part takes. <see cref="TreeModelSet.BuiltIn"/> when nothing is given.
    /// </param>
    public static TreePacking Pack(
        IReadOnlyList<TreePlant> plants,
        double originX, double originY, double northEdgeY,
        double scaleX, double scaleY, double unitsPerMetre,
        Func<double, double, float?>? sampleGround,
        TreeModelSet? models = null)
    {
        models ??= TreeModelSet.BuiltIn;
        var slotCount = models.Slots;
        var slots = new SceneInstance[slotCount][];
        var prefix = new int[slotCount * Levels];
        var triangles = new int[Levels];
        var groundMissing = false;

        // Which whole tree each plant is drawn as, worked out once: the count, the fill and the
        // prefix all have to agree about it, and a hash recomputed three times is three chances
        // for them to drift apart.
        var chosen = new TreeModelVariant[plants.Count];
        var used = new int[slotCount];
        for (var i = 0; i < plants.Count; i++)
        {
            var variant = models.Variant(plants[i].Species, plants[i].Order);
            chosen[i] = variant;
            foreach (var slot in variant.PartSlots) used[slot]++;
        }
        for (var slot = 0; slot < slotCount; slot++)
            slots[slot] = used[slot] > 0 ? new SceneInstance[used[slot]] : [];

        var filled = new int[slotCount];
        for (var i = 0; i < plants.Count; i++)
        {
            var plant = plants[i];
            // Tile rows run north to south, so y is flipped — the same flip the footprints get,
            // and the one thing here that silently puts a wood in the wrong place if forgotten.
            var wx = originX + plant.X * scaleX;
            var wy = northEdgeY - plant.Y * scaleY;
            var ground = sampleGround?.Invoke(wx, wy);
            if (ground is null) groundMissing = true;

            var east = (float)(wx - originX);
            var north = (float)(wy - originY);
            var scale = (float)(plant.HeightMetres * unitsPerMetre);
            var shade = Shade(models.ShadeJitter, plant.Order);

            foreach (var slot in chosen[i].PartSlots)
            {
                var part = models.Parts[slot];
                var colour = part.TakesPlantColour
                    ? new ShapeColour(plant.R, plant.G, plant.B)
                    : part.Colour;
                slots[slot][filled[slot]++] = new SceneInstance
                {
                    EastMetres = east, NorthMetres = north, UpMetres = ground ?? 0f,
                    YawRadians = plant.Yaw, Scale = scale,
                    Red = Math.Clamp(colour.R * shade, 0f, 1f),
                    Green = Math.Clamp(colour.G * shade, 0f, 1f),
                    Blue = Math.Clamp(colour.B * shade, 0f, 1f),
                };
            }
        }

        // How far into each slot a level reaches. The plants arrived sorted by their hashed
        // order, so a level is a threshold on that order and the prefix it selects is the same
        // set of trees in every slot — which is what keeps a trunk from being drawn on its own.
        var at = new int[slotCount];
        for (var level = 0; level < Levels; level++)
        {
            var threshold = OrderThreshold(level);
            var tris = 0;
            for (var i = 0; i < plants.Count; i++)
            {
                if (plants[i].Order > threshold) continue;
                foreach (var slot in chosen[i].PartSlots) at[slot]++;
                tris += chosen[i].TriangleCount;
            }
            triangles[level] = tris;
            for (var slot = 0; slot < slotCount; slot++)
            {
                prefix[slot * Levels + level] = at[slot];
                at[slot] = 0;
            }
        }
        return new TreePacking(slots, prefix, triangles, groundMissing);
    }
}

/// <summary>
/// Planted trees packed into instances, ready for the card.
/// </summary>
/// <param name="Slots">One array per slot, in hashed order; empty where nothing grows.</param>
/// <param name="Prefix">
/// How far into each slot a thinning level reaches, flattened slot-major:
/// <c>Prefix[slot * Levels + level]</c>.
/// </param>
/// <param name="GroundMissing">
/// Whether any tree stood where the elevation had not arrived yet, so the tile has to be packed
/// again once it has.
/// </param>
/// <param name="TrianglesAtLevel">
/// What drawing this tile at each thinning level costs. Counted here rather than guessed from
/// the number of trees, because one model may be ten times another: a pine is 80 triangles and
/// an oak nearly 700, so a count of trees says very little about the work.
/// </param>
public readonly record struct TreePacking(
    SceneInstance[][] Slots, int[] Prefix, int[] TrianglesAtLevel, bool GroundMissing);
