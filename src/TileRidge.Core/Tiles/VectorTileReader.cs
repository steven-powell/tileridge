using System.Buffers.Binary;
using System.Numerics;

namespace TileRidge.Tiles;

/// <summary>A building footprint read from a vector tile, in tile-local coordinates.</summary>
/// <summary>Something standing at a point in a tile, with the class that says what it is.</summary>
/// <param name="Point">Where it is, in tile-local coordinates.</param>
/// <param name="Class">The schema's class: restaurant, hotel, school, and several hundred more.</param>
public readonly record struct TilePoi(Vector2 Point, string Class);

/// <summary>A piece of ground in a tile and what it is for.</summary>
/// <param name="Ring">Its outline, in tile-local coordinates.</param>
/// <param name="Class">residential, industrial, retail, commercial, school, and so on.</param>
public readonly record struct TileLandUse(Vector2[] Ring, string Class);

/// <summary>
/// A piece of planted or wooded ground in a tile: woodland, scrub, a park, a garden.
///
/// Unlike <see cref="TileLandUse"/> this keeps a feature's rings together and tells the holes
/// from the outline. A wood with a lake in it is one feature of two rings, and a scatter that
/// could not see the difference would plant trees on the water.
/// </summary>
public readonly record struct TileGreen(
    /// <summary>The outline, in tile-local coordinates.</summary>
    Vector2[] Outer,
    /// <summary>Rings cut out of it, in the same coordinates. Empty for most features.</summary>
    Vector2[][] Holes,
    /// <summary>The schema's class: wood, grass, sand, rock, or a park's protection level.</summary>
    string Class,
    /// <summary>
    /// The schema's subclass, which is what actually says whether anything grows there:
    /// forest, wood, scrub, park, garden, meadow, flowerbed, and so on. Empty when absent.
    /// </summary>
    string Subclass);

/// <summary>What a body of water is, which is what decides how it is drawn and where its surface sits.</summary>
public enum WaterKind
{
    /// <summary>Anything the schema classed as water but not as one of the kinds below.</summary>
    Other,
    /// <summary>The sea. Its surface is sea level, so it needs no elevation sample at all.</summary>
    Ocean,
    Lake,
    River,
    Pond,
    /// <summary>A swimming pool. Tiny, and there are more of them in a tile than anything else.</summary>
    SwimmingPool,
}

/// <summary>
/// A body of water in a tile: the sea, a lake, a river, a pond.
///
/// Rings and holes exactly as <see cref="TileGreen"/> keeps them, because an island in a lake is
/// a hole in the water the same way a lake in a wood is a hole in the trees.
/// </summary>
public readonly record struct TileWater(
    /// <summary>The outline, in tile-local coordinates.</summary>
    Vector2[] Outer,
    /// <summary>Islands cut out of it, in the same coordinates. Empty for most bodies.</summary>
    Vector2[][] Holes,
    WaterKind Kind);

/// <summary>
/// A footprint the schema marks <c>hide_3d</c>: the outline of a whole building whose mass is
/// published as separate parts. It is never extruded — the parts are what stands there — but it
/// is exactly the grouping key those parts otherwise lack, so it is returned for classification.
/// </summary>
public readonly record struct TileSite(
    /// <summary>The outline, in the same tile-local coordinates as the buildings.</summary>
    Vector2[] Ring,
    /// <summary>The height the outline claims, which is the whole building's.</summary>
    float HeightMetres);

public readonly record struct TileBuilding(
    /// <summary>The outer ring. Holes are not returned; see the remarks on <see cref="VectorTileReader"/>.</summary>
    Vector2[] Ring,
    /// <summary>Height in metres, as the source published it.</summary>
    float HeightMetres,
    /// <summary>Height of the underside in metres, for a part that starts above the ground.</summary>
    float MinHeightMetres);

/// <summary>
/// What a road is for. The width it is drawn at, whether it carries markings and whether it gets
/// a pavement all follow from this, because the vector schema has no lanes, width or sidewalk
/// field to read them from.
/// </summary>
public enum RoadClass
{
    /// <summary>Not a road this renderer draws.</summary>
    None = 0,
    Motorway,
    Trunk,
    Primary,
    Secondary,
    Tertiary,
    /// <summary>A residential or unclassified street.</summary>
    Minor,
    /// <summary>An alley, a driveway or a parking aisle.</summary>
    Service,
    Track,
    Footway,
    Cycleway,
    Steps,
    /// <summary>A pedestrianised street or square.</summary>
    Pedestrian,
}

/// <summary>One road centreline from a vector tile, in tile units.</summary>
public readonly record struct TileRoad(
    Vector2[] Line,
    RoadClass Class,
    /// <summary>True when traffic runs one way, which is what decides the centre marking.</summary>
    bool OneWay,
    /// <summary>A bridge, a tunnel or neither. Tunnels are not drawn on the surface.</summary>
    bool Bridge,
    bool Tunnel,
    /// <summary>The schema's layer tag: which road is on top where two cross.</summary>
    int Layer);

/// <summary>A paved area rather than a line: a plaza, a pedestrianised square, a bridge deck.</summary>
public readonly record struct TileRoadArea(Vector2[] Ring, RoadClass Class, int Layer);

/// <summary>
/// Just enough of the Mapbox Vector Tile format to read building footprints and their heights.
///
/// This is written out rather than taken from a package on purpose. The format needed here is
/// tiny — a nested protobuf of polygons and a couple of numeric tags — while every .NET vector
/// tile library brings a geometry stack with it, and the browser build pays for every byte of
/// that in download size and in startup time on the interpreter. Decoding is also the one part
/// of the path that runs per tile on the browser's single thread, so it is worth owning.
///
/// Two deliberate omissions, both of which would otherwise show as artifacts:
///
/// <list type="bullet">
/// <item><b>Holes are dropped.</b> A polygon's inner rings are a courtyard, and the extruder
/// measures a ring's winding and flips it, so an inner ring handed to it would be built as a
/// solid block filling the courtyard. Dropping them leaves a building with its courtyard filled
/// in, which is wrong but invisible; extruding them would put a block where the gap should be,
/// which is wrong and obvious.</item>
/// <item><b>Clipped geometry is not rejoined.</b> Tiles carry a buffer of their neighbours'
/// geometry, so a building near an edge appears in both tiles. The caller decides which tile owns
/// it — see <see cref="IsOwnedByTile"/> — rather than this trying to stitch rings together.</item>
/// </list>
/// </summary>
public static class VectorTileReader
{
    /// <summary>The layer names the known free sources use for buildings.</summary>
    private static readonly string[] BuildingLayers = ["building", "buildings"];

    /// <summary>The layer names the known free sources use for roads and paths.</summary>
    private static readonly string[] TransportLayers = ["transportation", "transport", "road", "roads"];
    private static readonly string[] PoiLayers = ["poi"];
    private static readonly string[] LandUseLayers = ["landuse"];

    /// <summary>
    /// The layer names carrying ground cover. Deliberately not folded into
    /// <see cref="LandUseLayers"/>: that list feeds the building classifier, and adding woodland
    /// and lawns to it would change what colour buildings come out.
    ///
    /// The <c>park</c> layer is deliberately absent. It carries where protection applies rather
    /// than what grows: a national park's boundary is one polygon over a whole mountain, glaciers,
    /// scree and lakes included, so planting it would grow a forest on the ice. Where a reserve
    /// really is wooded, <c>landcover</c> says so.
    /// </summary>
    private static readonly string[] GreenLayers = ["landcover"];

    /// <summary>
    /// The road classes worth putting traffic on.
    ///
    /// The OpenMapTiles schema puts a great deal in this layer that is not a street a car drives
    /// along: ferry routes, railways, aerial tramways, pedestrian paths and the service lanes
    /// behind buildings. Driving a hatchback down a funicular is funnier than it is convincing.
    /// </summary>
    private static readonly string[] DrivableClasses =
        ["motorway", "trunk", "primary", "secondary", "tertiary", "minor", "street", "residential", "unclassified"];

    /// <summary>
    /// The height tags, in the order they are preferred.
    ///
    /// <c>render_height</c> is the OpenMapTiles schema's already-resolved figure: it folds a
    /// building's levels into metres where no explicit height is tagged, which is why it is
    /// present on every feature while a raw <c>height</c> is not.
    /// </summary>
    private static readonly string[] HeightKeys = ["render_height", "height"];

    private static readonly string[] MinHeightKeys = ["render_min_height", "min_height"];

    /// <summary>Default height for a building with no usable height tag: about three storeys.</summary>
    public const float FallbackHeightMetres = 9f;

    /// <summary>
    /// Reads the buildings from one vector tile. Returns an empty list for a tile with no building
    /// layer, which is an ordinary answer over water or open country.
    /// </summary>
    /// <param name="extent">The layer's coordinate extent, normally 4096. Set on return.</param>
    /// <param name="sites">
    /// If given, receives the <c>hide_3d</c> outlines. They are not buildings and are never
    /// returned as such; pass a list only when something needs to know which parts belong
    /// together. Leave it null and they are discarded as before.
    /// </param>
    public static List<TileBuilding> ReadBuildings(
        ReadOnlySpan<byte> tile, out int extent, List<TileSite>? sites = null)
    {
        extent = 4096;
        var result = new List<TileBuilding>();
        if (tile.Length == 0) return result;

        var reader = new Protobuf(tile);
        while (reader.Next(out var field, out var wire))
        {
            if (field != 3 || wire != WireType.Bytes) { reader.Skip(wire); continue; }
            var layer = reader.Bytes();
            ReadLayer(layer, result, ref extent, sites);
        }
        return result;
    }

    /// <summary>
    /// Reads what stands on the ground and what the ground is for, in the same tile-local
    /// coordinates as the buildings.
    ///
    /// Both come out of the tile already fetched for the footprints, so this costs a decode and
    /// no network at all. They exist because the building layer carries no type: a footprint is
    /// a height and nothing else, and what a building is has to be read off its tenants and the
    /// land under it.
    /// </summary>
    public static (List<TilePoi> Points, List<TileLandUse> Areas) ReadLandUse(
        ReadOnlySpan<byte> tile, out int extent)
    {
        extent = 4096;
        var points = new List<TilePoi>();
        var areas = new List<TileLandUse>();
        if (tile.Length == 0) return (points, areas);

        var reader = new Protobuf(tile);
        while (reader.Next(out var field, out var wire))
        {
            if (field != 3 || wire != WireType.Bytes) { reader.Skip(wire); continue; }
            var layer = reader.Bytes();
            var isPoi = LayerNameIsOneOf(layer, PoiLayers);
            var isLand = !isPoi && LayerNameIsOneOf(layer, LandUseLayers);
            if (!isPoi && !isLand) continue;
            ReadClassLayer(layer, isPoi, points, areas, ref extent);
        }
        return (points, areas);
    }

    /// <summary>
    /// Reads the wooded and planted ground from one vector tile, in the same tile-local
    /// coordinates as the buildings.
    ///
    /// Out of the tile the footprints already came from, so this is a decode and no network at
    /// all. The schema has no individual trees — <c>natural=tree</c> is a node, and the tile
    /// schemas drop nodes of that kind — so what a renderer has to work from is the area: this
    /// returns the areas, and the caller plants them.
    /// </summary>
    public static List<TileGreen> ReadGreenery(ReadOnlySpan<byte> tile, out int extent)
    {
        extent = 4096;
        var result = new List<TileGreen>();
        var areas = new List<ClassedArea>();
        if (tile.Length == 0) return result;

        var reader = new Protobuf(tile);
        while (reader.Next(out var field, out var wire))
        {
            if (field != 3 || wire != WireType.Bytes) { reader.Skip(wire); continue; }
            var layer = reader.Bytes();
            if (!LayerNameIsOneOf(layer, GreenLayers)) continue;
            ReadAreaLayer(layer, areas, ref extent);
        }
        foreach (var a in areas) result.Add(new TileGreen(a.Outer, a.Holes, a.Class, a.Subclass));
        return result;
    }

    /// <summary>Water layer name in the OpenMapTiles schema. Lines (<c>waterway</c>) are not read.</summary>
    private static readonly string[] WaterLayers = ["water"];

    /// <summary>
    /// Every body of water in a tile, outlines and islands kept together.
    ///
    /// Measured on real tiles at level 14: the sea arrives as one <see cref="WaterKind.Ocean"/>
    /// polygon covering as much of a tile as it should - 68.7% off Miami Beach, 76.7% in the
    /// Hudson, 8.3% at Stanley Park - so the sea needs no special case and no coastline of its
    /// own. Note that a river mouth can arrive twice, once as river and once as ocean covering
    /// the same water; both sit at sea level, so the surfaces coincide rather than disagree.
    /// </summary>
    public static List<TileWater> ReadWater(ReadOnlySpan<byte> tile, out int extent)
    {
        extent = 4096;
        var result = new List<TileWater>();
        var areas = new List<ClassedArea>();
        if (tile.Length == 0) return result;

        var reader = new Protobuf(tile);
        while (reader.Next(out var field, out var wire))
        {
            if (field != 3 || wire != WireType.Bytes) { reader.Skip(wire); continue; }
            var layer = reader.Bytes();
            if (!LayerNameIsOneOf(layer, WaterLayers)) continue;
            ReadAreaLayer(layer, areas, ref extent);
        }
        foreach (var a in areas) result.Add(new TileWater(a.Outer, a.Holes, KindOf(a.Class)));
        return result;
    }

    /// <summary>The schema's water classes, as they appear in a real tile.</summary>
    private static WaterKind KindOf(string cls) => cls switch
    {
        "ocean" => WaterKind.Ocean,
        "lake" => WaterKind.Lake,
        "river" => WaterKind.River,
        "pond" => WaterKind.Pond,
        "swimming_pool" => WaterKind.SwimmingPool,
        _ => WaterKind.Other,
    };

    /// <summary>One classified polygon with its holes, before it is given a name by its caller.</summary>
    private readonly record struct ClassedArea(
        Vector2[] Outer, Vector2[][] Holes, string Class, string Subclass);

    /// <summary>
    /// Reads a layer of classified polygons, keeping each feature's holes with its outline.
    ///
    /// Shared by greenery and water because the two are the same problem: a wood with a lake in
    /// it and a lake with an island in it are both one feature of several rings, and a consumer
    /// that cannot tell the holes from the outline fills in both.
    /// </summary>
    private static void ReadAreaLayer(ReadOnlySpan<byte> layer, List<ClassedArea> into, ref int extent)
    {
        var keys = new List<string>();
        var values = new List<object?>();
        var featureSpans = new List<(int Start, int Length)>();
        var localExtent = 4096;

        var reader = new Protobuf(layer);
        while (reader.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (3, WireType.Bytes): keys.Add(reader.String()); break;
                case (4, WireType.Bytes): values.Add(ReadValue(reader.Bytes())); break;
                case (5, WireType.Varint): localExtent = (int)reader.Varint(); break;
                case (2, WireType.Bytes):
                    reader.BytesRange(out var featureStart, out var featureLength);
                    if (featureLength > 0) featureSpans.Add((featureStart, featureLength));
                    break;
                default: reader.Skip(wire); break;
            }
        }
        extent = localExtent;

        foreach (var (start, length) in featureSpans)
        {
            var feature = layer.Slice(start, length);
            var tags = new List<int>();
            int geometryType = 0, geomStart = -1, geomLength = 0;
            var f = new Protobuf(feature);
            while (f.Next(out var field, out var wire))
            {
                switch (field, wire)
                {
                    case (2, WireType.Bytes):
                        var packed = new Protobuf(f.Bytes());
                        while (packed.HasMore) tags.Add((int)packed.Varint());
                        break;
                    case (3, WireType.Varint): geometryType = (int)f.Varint(); break;
                    case (4, WireType.Bytes): f.BytesRange(out geomStart, out geomLength); break;
                    default: f.Skip(wire); break;
                }
            }
            const int Polygon = 3;
            if (geomStart < 0 || geometryType != Polygon) continue;

            string cls = "", subclass = "";
            for (var i = 0; i + 1 < tags.Count; i += 2)
            {
                var k = tags[i];
                var v = tags[i + 1];
                if (k >= keys.Count || v >= values.Count) continue;
                if (values[v] is not string sv) continue;
                if (keys[k] == "class") cls = sv;
                else if (keys[k] == "subclass") subclass = sv;
            }
            if (cls.Length == 0) continue;

            AddPolygons(
                ReadRings(feature.Slice(geomStart, geomLength), keepHoles: true), cls, subclass, into);
        }
    }

    /// <summary>
    /// Splits one feature's rings into outlines and the holes cut out of them.
    ///
    /// By sign of area rather than by the specification's winding rule, and relative to the
    /// feature's first ring rather than to an absolute direction. The format says an outer ring
    /// is wound one way and a hole the other, but tile row order runs north to south and the
    /// callers that flip it disagree on which way that leaves a ring wound; comparing each ring
    /// with the first one in its own feature needs no such agreement.
    /// </summary>
    private static void AddPolygons(
        List<Vector2[]> rings, string cls, string subclass, List<ClassedArea> into)
    {
        if (rings.Count == 0) return;
        var outerSign = Math.Sign(RingArea(rings[0]));
        if (outerSign == 0) return;

        var holes = new List<Vector2[]>();
        var outer = rings[0];
        for (var i = 1; i <= rings.Count; i++)
        {
            var isOuter = i == rings.Count || Math.Sign(RingArea(rings[i])) == outerSign;
            if (!isOuter) { holes.Add(rings[i]); continue; }
            if (outer.Length >= 3)
                into.Add(new ClassedArea(outer, holes.ToArray(), cls, subclass));
            holes.Clear();
            if (i < rings.Count) outer = rings[i];
        }
    }

    /// <summary>Twice the signed area of a ring, which is all the sign of it needs.</summary>
    private static double RingArea(Vector2[] ring)
    {
        double sum = 0;
        for (var i = 0; i < ring.Length; i++)
        {
            var a = ring[i];
            var b = ring[(i + 1) % ring.Length];
            sum += (double)a.X * b.Y - (double)b.X * a.Y;
        }
        return sum;
    }

    private static void ReadClassLayer(
        ReadOnlySpan<byte> layer, bool isPoi,
        List<TilePoi> points, List<TileLandUse> areas, ref int extent)
    {
        var keys = new List<string>();
        var values = new List<object?>();
        var featureSpans = new List<(int Start, int Length)>();
        var localExtent = 4096;

        var reader = new Protobuf(layer);
        while (reader.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (3, WireType.Bytes): keys.Add(reader.String()); break;
                case (4, WireType.Bytes): values.Add(ReadValue(reader.Bytes())); break;
                case (5, WireType.Varint): localExtent = (int)reader.Varint(); break;
                case (2, WireType.Bytes):
                    reader.BytesRange(out var featureStart, out var featureLength);
                    if (featureLength > 0) featureSpans.Add((featureStart, featureLength));
                    break;
                default: reader.Skip(wire); break;
            }
        }
        extent = localExtent;

        foreach (var (start, length) in featureSpans)
        {
            var feature = layer.Slice(start, length);
            var tags = new List<int>();
            int geometryType = 0, geomStart = -1, geomLength = 0;
            var f = new Protobuf(feature);
            while (f.Next(out var field, out var wire))
            {
                switch (field, wire)
                {
                    case (2, WireType.Bytes):
                        var packed = new Protobuf(f.Bytes());
                        while (packed.HasMore) tags.Add((int)packed.Varint());
                        break;
                    case (3, WireType.Varint): geometryType = (int)f.Varint(); break;
                    case (4, WireType.Bytes): f.BytesRange(out geomStart, out geomLength); break;
                    default: f.Skip(wire); break;
                }
            }
            if (geomStart < 0) continue;

            string? cls = null;
            for (int i = 0; i + 1 < tags.Count; i += 2)
            {
                var k = tags[i];
                var v = tags[i + 1];
                if (k >= keys.Count || v >= values.Count) continue;
                if (keys[k] == "class" && values[v] is string sv) { cls = sv; break; }
            }
            if (cls is null) continue;

            const int Point = 1, Polygon = 3;
            var geometry = feature.Slice(geomStart, geomLength);
            if (isPoi && geometryType == Point)
            {
                foreach (var p in ReadPoints(geometry)) points.Add(new TilePoi(p, cls));
            }
            else if (!isPoi && geometryType == Polygon)
            {
                foreach (var ring in ReadRings(geometry))
                    if (ring.Length >= 3) areas.Add(new TileLandUse(ring, cls));
            }
        }
    }

    /// <summary>
    /// Reads the roads from one vector tile, in the same tile-local coordinates as the buildings.
    ///
    /// Only the classes a car belongs on, and only line geometry: the layer also holds the
    /// polygons of pedestrian squares and station concourses, which are not streets.
    /// </summary>
    public static List<Vector2[]> ReadStreets(ReadOnlySpan<byte> tile, out int extent)
    {
        extent = 4096;
        var result = new List<Vector2[]>();
        if (tile.Length == 0) return result;

        var reader = new Protobuf(tile);
        while (reader.Next(out var field, out var wire))
        {
            if (field != 3 || wire != WireType.Bytes) { reader.Skip(wire); continue; }
            var layer = reader.Bytes();
            if (!LayerNameIsOneOf(layer, TransportLayers)) continue;
            ReadStreetLayer(layer, result, ref extent);
        }
        return result;
    }

    private static void ReadStreetLayer(ReadOnlySpan<byte> layer, List<Vector2[]> into, ref int extent)
    {
        var keys = new List<string>();
        var values = new List<object?>();
        var featureSpans = new List<(int Start, int Length)>();
        var localExtent = 4096;

        var reader = new Protobuf(layer);
        while (reader.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (3, WireType.Bytes): keys.Add(reader.String()); break;
                case (4, WireType.Bytes): values.Add(ReadValue(reader.Bytes())); break;
                case (5, WireType.Varint): localExtent = (int)reader.Varint(); break;
                case (2, WireType.Bytes):
                    reader.BytesRange(out var start, out var length);
                    if (length > 0) featureSpans.Add((start, length));
                    break;
                default: reader.Skip(wire); break;
            }
        }
        extent = localExtent;
        foreach (var (start, length) in featureSpans)
            ReadStreetFeature(layer.Slice(start, length), keys, values, into);
    }

    private static void ReadStreetFeature(
        ReadOnlySpan<byte> feature, List<string> keys, List<object?> values, List<Vector2[]> into)
    {
        var tags = new List<int>();
        int geometryType = 0, geomStart = -1, geomLength = 0;

        var reader = new Protobuf(feature);
        while (reader.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (2, WireType.Bytes):
                    var packed = new Protobuf(reader.Bytes());
                    while (packed.HasMore) tags.Add((int)packed.Varint());
                    break;
                case (3, WireType.Varint): geometryType = (int)reader.Varint(); break;
                case (4, WireType.Bytes): reader.BytesRange(out geomStart, out geomLength); break;
                default: reader.Skip(wire); break;
            }
        }

        if (geometryType != LineGeometry || geomStart < 0) return;

        var drivable = false;
        for (var i = 0; i + 1 < tags.Count; i += 2)
        {
            var k = tags[i];
            var v = tags[i + 1];
            if (k >= keys.Count || v >= values.Count) continue;
            if (keys[k] != "class") continue;
            // A tunnel or a bridge is still a street, so brunnel is deliberately not consulted:
            // the traffic follows the terrain either way, which is wrong under a mountain and
            // right nearly everywhere else.
            drivable = values[v] is string c && Array.IndexOf(DrivableClasses, c) >= 0;
            break;
        }
        if (!drivable) return;

        foreach (var line in ReadLines(feature.Slice(geomStart, geomLength)))
            if (line.Length >= 2) into.Add(line);
    }


    /// <summary>
    /// The classes this renderer draws on the ground, and what each is drawn as.
    ///
    /// Deliberately not the same list as <see cref="DrivableClasses"/>, which answers a different
    /// question: a service road is a road to draw and a poor road to put traffic on, while a
    /// railway is neither. Paths are split by their subclass, because the schema puts a flight of
    /// steps, a cycleway and a pedestrian square in one class.
    /// </summary>
    private static RoadClass ClassifyRoad(string? klass, string? subclass) => klass switch
    {
        "motorway" => RoadClass.Motorway,
        "trunk" => RoadClass.Trunk,
        "primary" => RoadClass.Primary,
        "secondary" => RoadClass.Secondary,
        "tertiary" => RoadClass.Tertiary,
        "minor" or "street" or "residential" or "unclassified" => RoadClass.Minor,
        "service" => RoadClass.Service,
        "track" => RoadClass.Track,
        "path" => subclass switch
        {
            "steps" => RoadClass.Steps,
            "cycleway" => RoadClass.Cycleway,
            "pedestrian" => RoadClass.Pedestrian,
            // footway, sidewalk, crossing and a bare path all draw the same narrow ribbon. The
            // schema has no sidewalk subclass of its own: a separately mapped pavement arrives
            // here as a footway, and most pavements are not mapped separately at all.
            "footway" or "sidewalk" or "crossing" or "path" => RoadClass.Footway,
            _ => RoadClass.None,
        },
        // A pedestrianised square arrives as its own class in some builds of the schema.
        "pedestrian" => RoadClass.Pedestrian,
        // Rails, ferries, piers, aerialways and anything still being built are left to the
        // basemap. Drawing a ferry route as tarmac across a harbour is worse than drawing nothing.
        _ => RoadClass.None,
    };

    /// <summary>
    /// Reads the roads from one vector tile: centrelines with enough tags to style them, and
    /// optionally the paved areas, which arrive as polygons rather than lines.
    ///
    /// <para>Features in the tile's buffer are kept rather than claimed by one tile, which is the
    /// opposite of what <see cref="IsOwnedByTile"/> does for buildings. A road clipped at a seam
    /// has to be drawn by both tiles or there is a gap; the strip they both draw is identical
    /// geometry in an identical colour at an identical height, so it costs pixels and shows
    /// nothing. Buildings cannot do this because their walls differ from either side.</para>
    /// </summary>
    /// <param name="extent">The layer's coordinate extent, normally 4096. Set on return.</param>
    /// <param name="areas">If given, receives the paved polygons. Leave it null to discard them.</param>
    public static List<TileRoad> ReadRoads(
        ReadOnlySpan<byte> tile, out int extent, List<TileRoadArea>? areas = null)
    {
        extent = 4096;
        var result = new List<TileRoad>();
        if (tile.Length == 0) return result;

        var reader = new Protobuf(tile);
        while (reader.Next(out var field, out var wire))
        {
            if (field != 3 || wire != WireType.Bytes) { reader.Skip(wire); continue; }
            var layer = reader.Bytes();
            if (!LayerNameIsOneOf(layer, TransportLayers)) continue;
            ReadRoadLayer(layer, result, areas, ref extent);
        }
        return result;
    }

    private static void ReadRoadLayer(
        ReadOnlySpan<byte> layer, List<TileRoad> into, List<TileRoadArea>? areas, ref int extent)
    {
        var keys = new List<string>();
        var values = new List<object?>();
        var featureSpans = new List<(int Start, int Length)>();
        var localExtent = 4096;

        var reader = new Protobuf(layer);
        while (reader.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (3, WireType.Bytes): keys.Add(reader.String()); break;
                case (4, WireType.Bytes): values.Add(ReadValue(reader.Bytes())); break;
                case (5, WireType.Varint): localExtent = (int)reader.Varint(); break;
                case (2, WireType.Bytes):
                    reader.BytesRange(out var start, out var length);
                    if (length > 0) featureSpans.Add((start, length));
                    break;
                default: reader.Skip(wire); break;
            }
        }
        extent = localExtent;
        foreach (var (start, length) in featureSpans)
            ReadRoadFeature(layer.Slice(start, length), keys, values, into, areas);
    }

    private static void ReadRoadFeature(
        ReadOnlySpan<byte> feature, List<string> keys, List<object?> values,
        List<TileRoad> into, List<TileRoadArea>? areas)
    {
        var tags = new List<int>();
        int geometryType = 0, geomStart = -1, geomLength = 0;

        var reader = new Protobuf(feature);
        while (reader.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (2, WireType.Bytes):
                    var packed = new Protobuf(reader.Bytes());
                    while (packed.HasMore) tags.Add((int)packed.Varint());
                    break;
                case (3, WireType.Varint): geometryType = (int)reader.Varint(); break;
                case (4, WireType.Bytes): reader.BytesRange(out geomStart, out geomLength); break;
                default: reader.Skip(wire); break;
            }
        }
        if (geomStart < 0) return;

        string? klass = null, subclass = null, brunnel = null;
        var oneway = false;
        var layerTag = 0;
        for (var i = 0; i + 1 < tags.Count; i += 2)
        {
            var k = tags[i];
            var v = tags[i + 1];
            if (k >= keys.Count || v >= values.Count) continue;
            switch (keys[k])
            {
                case "class": klass = values[v] as string; break;
                case "subclass": subclass = values[v] as string; break;
                case "brunnel": brunnel = values[v] as string; break;
                case "oneway": oneway = values[v] is long l ? l != 0 : values[v] is bool b && b; break;
                case "layer": layerTag = values[v] is long n ? (int)n : 0; break;
            }
        }

        var road = ClassifyRoad(klass, subclass);
        // A bridge deck has no class of its own in the line layer, but the schema does publish it
        // as an area. Treated as paving, which is what it looks like from above.
        if (road == RoadClass.None && klass == "bridge" && geometryType == PolygonGeometry)
            road = RoadClass.Pedestrian;
        if (road == RoadClass.None) return;

        var bridge = brunnel == "bridge";
        var tunnel = brunnel == "tunnel";

        if (geometryType == PolygonGeometry)
        {
            if (areas is null || tunnel) return;
            foreach (var ring in ReadRings(feature.Slice(geomStart, geomLength)))
                if (ring.Length >= 3) areas.Add(new TileRoadArea(ring, road, layerTag));
            return;
        }
        if (geometryType != LineGeometry) return;

        foreach (var line in ReadLines(feature.Slice(geomStart, geomLength)))
            if (line.Length >= 2)
                into.Add(new TileRoad(line, road, oneway, bridge, tunnel, layerTag));
    }

    private const int LineGeometry = 2;
    private const int PolygonGeometry = 3;

    /// <summary>Decodes the geometry command stream into open lines rather than closed rings.</summary>
    private static List<Vector2[]> ReadLines(ReadOnlySpan<byte> geometry)
    {
        var lines = new List<Vector2[]>();
        var current = new List<Vector2>();
        int x = 0, y = 0;

        var reader = new Protobuf(geometry);
        while (reader.HasMore)
        {
            var header = reader.Varint();
            var command = (int)(header & 0x7);
            var count = (int)(header >> 3);

            const int MoveTo = 1, LineTo = 2, ClosePath = 7;
            switch (command)
            {
                case MoveTo:
                    for (var i = 0; i < count && reader.HasMore; i++)
                    {
                        // A MoveTo starts a new line; whatever was being built is finished.
                        if (current.Count >= 2) lines.Add(current.ToArray());
                        current.Clear();
                        x += ZigZag(reader.Varint());
                        y += ZigZag(reader.Varint());
                        current.Add(new Vector2(x, y));
                    }
                    break;
                case LineTo:
                    for (var i = 0; i < count && reader.HasMore; i++)
                    {
                        x += ZigZag(reader.Varint());
                        y += ZigZag(reader.Varint());
                        current.Add(new Vector2(x, y));
                    }
                    break;
                case ClosePath:
                    if (current.Count >= 2) { current.Add(current[0]); lines.Add(current.ToArray()); }
                    current.Clear();
                    break;
                default:
                    if (current.Count >= 2) lines.Add(current.ToArray());
                    return lines;
            }
        }
        if (current.Count >= 2) lines.Add(current.ToArray());
        return lines;
    }

    /// <summary>Reads only the layer's name field, skipping everything else.</summary>
    private static bool LayerNameIsOneOf(ReadOnlySpan<byte> layer, string[] names)
    {
        var reader = new Protobuf(layer);
        while (reader.Next(out var field, out var wire))
        {
            if (field == 1 && wire == WireType.Bytes)
                return Array.IndexOf(names, reader.String()) >= 0;
            reader.Skip(wire);
        }
        return false;
    }

    /// <summary>
    /// Whether a footprint belongs to this tile rather than to a neighbour that also carries it.
    ///
    /// Tiles overlap by a buffer, so without this every building near an edge is extruded twice —
    /// which is not merely wasted work: two coincident surfaces fight in the depth buffer and the
    /// walls flicker. Ownership goes by the ring's centroid, so exactly one tile claims each one.
    /// </summary>
    public static bool IsOwnedByTile(ReadOnlySpan<Vector2> ring, int extent)
    {
        if (ring.Length == 0) return false;
        double cx = 0, cy = 0;
        foreach (var p in ring) { cx += p.X; cy += p.Y; }
        cx /= ring.Length; cy /= ring.Length;
        return cx >= 0 && cx < extent && cy >= 0 && cy < extent;
    }

    private static void ReadLayer(
        ReadOnlySpan<byte> layer, List<TileBuilding> into, ref int extent, List<TileSite>? sites)
    {
        // The name first, on its own cheap pass. A planet tile carries sixteen layers and the
        // buildings are one of them: parsing every layer's key and value dictionary before looking
        // at its name meant decoding transportation, landcover, water and the rest in full and
        // throwing them away, and this decode runs on the browser's single thread.
        if (!IsBuildingLayer(layer)) return;

        // Now the real pass. Keys and values are a per-layer dictionary that features index into,
        // and nothing promises they come before the features.
        string? name = null;
        var keys = new List<string>();
        var values = new List<object?>();
        var featureSpans = new List<(int Start, int Length)>();
        var localExtent = 4096;

        var reader = new Protobuf(layer);
        while (reader.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (1, WireType.Bytes): name = reader.String(); break;
                case (3, WireType.Bytes): keys.Add(reader.String()); break;
                case (4, WireType.Bytes): values.Add(ReadValue(reader.Bytes())); break;
                case (5, WireType.Varint): localExtent = (int)reader.Varint(); break;
                case (2, WireType.Bytes):
                    reader.BytesRange(out var featureStart, out var featureLength);
                    if (featureLength > 0) featureSpans.Add((featureStart, featureLength));
                    break;
                default: reader.Skip(wire); break;
            }
        }

        if (name is null) return;
        extent = localExtent;

        foreach (var (start, length) in featureSpans)
            ReadFeature(layer.Slice(start, length), keys, values, into, sites);
    }

    private static bool IsBuildingLayer(ReadOnlySpan<byte> layer)
        => LayerNameIsOneOf(layer, BuildingLayers);

    private static void ReadFeature(
        ReadOnlySpan<byte> feature, List<string> keys, List<object?> values,
        List<TileBuilding> into, List<TileSite>? sites)
    {
        var tags = new List<int>();
        int geometryType = 0;
        int geomStart = -1, geomLength = 0;

        var reader = new Protobuf(feature);
        while (reader.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (2, WireType.Bytes):
                    var packed = new Protobuf(reader.Bytes());
                    while (packed.HasMore) tags.Add((int)packed.Varint());
                    break;
                case (3, WireType.Varint): geometryType = (int)reader.Varint(); break;
                case (4, WireType.Bytes):
                    reader.BytesRange(out geomStart, out geomLength);
                    break;
                default: reader.Skip(wire); break;
            }
        }

        const int Polygon = 3;
        if (geometryType != Polygon || geomStart < 0) return;

        float height = FallbackHeightMetres, minHeight = 0;
        bool hide = false;
        for (int i = 0; i + 1 < tags.Count; i += 2)
        {
            var k = tags[i];
            var v = tags[i + 1];
            if (k >= keys.Count || v >= values.Count) continue;
            var key = keys[k];
            if (Array.IndexOf(HeightKeys, key) >= 0 && AsFloat(values[v]) is { } h) height = h;
            else if (Array.IndexOf(MinHeightKeys, key) >= 0 && AsFloat(values[v]) is { } mh) minHeight = mh;
            // The schema's own marker for geometry that should not be extruded.
            else if (key == "hide_3d" && values[v] is bool b) hide = b;
        }
        if (hide)
        {
            // Not a building: the parts inside it are. Kept only as a grouping key, and only
            // when something asked for one.
            if (sites is not null)
                foreach (var ring in ReadRings(feature.Slice(geomStart, geomLength)))
                    sites.Add(new TileSite(ring, height));
            return;
        }
        if (height <= 0) height = FallbackHeightMetres;

        foreach (var ring in ReadRings(feature.Slice(geomStart, geomLength)))
            into.Add(new TileBuilding(ring, height, minHeight));
    }

    /// <summary>
    /// Decodes the geometry command stream into points.
    ///
    /// Its own loop rather than borrowing the ring decoder: a point feature is a MoveTo and
    /// nothing else, and the ring decoder throws away anything with fewer than three vertices or
    /// a negative area, so every point in the tile came back as none at all.
    /// </summary>
    private static List<Vector2> ReadPoints(ReadOnlySpan<byte> geometry)
    {
        var points = new List<Vector2>();
        int x = 0, y = 0;
        var reader = new Protobuf(geometry);
        while (reader.HasMore)
        {
            var header = reader.Varint();
            var command = (int)(header & 0x7);
            var count = (int)(header >> 3);
            const int MoveTo = 1;
            if (command != MoveTo) return points;    // anything else is not a point feature
            for (int i = 0; i < count && reader.HasMore; i++)
            {
                x += ZigZag(reader.Varint());
                y += ZigZag(reader.Varint());
                points.Add(new Vector2(x, y));
            }
        }
        return points;
    }

    /// <summary>
    /// Decodes the geometry command stream into outer rings. Inner rings — the negative-area ones,
    /// which are holes — are discarded here.
    /// </summary>
    /// <summary>
    /// Every ring of one feature's geometry, in the tile's own y-down coordinates.
    ///
    /// <paramref name="keepHoles"/> decides whether the rings cut out of an outline come back.
    /// Buildings do not want them - a courtyard filled in is a far smaller error than a wall
    /// built along the inside of one - but ground cover and water do: an island in a lake is a
    /// hole in the water exactly as a lake in a wood is a hole in the trees, and a consumer
    /// handed only the outlines floods the island and plants the lake. Dropping them here was
    /// why <see cref="TileGreen.Holes"/> was empty on every tile ever read, including the ones
    /// whose features really do have holes.
    /// </summary>
    private static List<Vector2[]> ReadRings(ReadOnlySpan<byte> geometry, bool keepHoles = false)
    {
        var rings = new List<Vector2[]>();
        var current = new List<Vector2>();
        int x = 0, y = 0;

        var reader = new Protobuf(geometry);
        while (reader.HasMore)
        {
            var header = reader.Varint();
            var command = (int)(header & 0x7);
            var count = (int)(header >> 3);

            const int MoveTo = 1, LineTo = 2, ClosePath = 7;
            switch (command)
            {
                case MoveTo:
                    for (int i = 0; i < count && reader.HasMore; i++)
                    {
                        Close(rings, current);
                        x += ZigZag(reader.Varint());
                        y += ZigZag(reader.Varint());
                        current.Add(new Vector2(x, y));
                    }
                    break;

                case LineTo:
                    for (int i = 0; i < count && reader.HasMore; i++)
                    {
                        x += ZigZag(reader.Varint());
                        y += ZigZag(reader.Varint());
                        current.Add(new Vector2(x, y));
                    }
                    break;

                case ClosePath:
                    Close(rings, current);
                    break;

                default:
                    return rings;          // unknown command: the rest cannot be trusted
            }
        }
        Close(rings, current);
        return rings;

        void Close(List<Vector2[]> rings, List<Vector2> current)
        {
            if (current.Count >= 3)
            {
                // Positive area is an outer ring in the tile's own y-down coordinates; negative is
                // a hole. A caller that asked for holes gets both and tells them apart itself.
                var area = Scene.MeshBuilder.SignedArea(current);
                if (area > 0 || (keepHoles && area < 0)) rings.Add(current.ToArray());
            }
            current.Clear();
        }
    }

    private static int ZigZag(ulong v) => (int)((v >> 1) ^ (ulong)(-(long)(v & 1)));

    private static float? AsFloat(object? value) => value switch
    {
        float f => f,
        double d => (float)d,
        long l => l,
        ulong u => u,
        int i => i,
        _ => null,
    };

    private static object? ReadValue(ReadOnlySpan<byte> value)
    {
        var reader = new Protobuf(value);
        while (reader.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (1, WireType.Bytes): return reader.String();
                case (2, WireType.Fixed32): return reader.Float();
                case (3, WireType.Fixed64): return reader.Double();
                case (4, WireType.Varint): return (long)reader.Varint();
                case (5, WireType.Varint): return reader.Varint();
                case (6, WireType.Varint): return ZigZag64(reader.Varint());
                case (7, WireType.Varint): return reader.Varint() != 0;
                default: reader.Skip(wire); break;
            }
        }
        return null;
    }

    private static long ZigZag64(ulong v) => (long)(v >> 1) ^ -(long)(v & 1);

    private enum WireType { Varint = 0, Fixed64 = 1, Bytes = 2, Fixed32 = 5 }

    /// <summary>
    /// A forward-only protobuf reader over a span. Only the four wire types the vector tile format
    /// uses are handled; anything else makes the tile unreadable rather than silently wrong.
    /// </summary>
    private ref struct Protobuf(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _at = 0;

        public readonly bool HasMore => _at < _data.Length;
        public readonly int Position => _at;

        public bool Next(out int field, out WireType wire)
        {
            field = 0; wire = WireType.Varint;
            if (!HasMore) return false;
            var key = Varint();
            field = (int)(key >> 3);
            wire = (WireType)(int)(key & 0x7);
            return true;
        }

        public ulong Varint()
        {
            ulong result = 0;
            int shift = 0;
            while (_at < _data.Length && shift <= 63)
            {
                var b = _data[_at++];
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
            }
            return result;
        }

        public ReadOnlySpan<byte> Bytes()
        {
            BytesRange(out var start, out var length);
            return length == 0 ? default : _data.Slice(start, length);
        }

        /// <summary>
        /// Where a length-delimited field's payload starts and how long it is.
        ///
        /// Needed because <see cref="Position"/> before a call to <see cref="Bytes"/> points at the
        /// length prefix, not at the payload — recording that as the start put every nested message
        /// out by the width of one varint.
        /// </summary>
        public void BytesRange(out int start, out int length)
        {
            length = (int)Varint();
            start = _at;
            if (length < 0 || _at + length > _data.Length) { _at = _data.Length; start = 0; length = 0; return; }
            _at += length;
        }

        public string String() => System.Text.Encoding.UTF8.GetString(Bytes());

        public float Float()
        {
            if (_at + 4 > _data.Length) { _at = _data.Length; return 0; }
            var v = BinaryPrimitives.ReadSingleLittleEndian(_data.Slice(_at, 4));
            _at += 4;
            return v;
        }

        public double Double()
        {
            if (_at + 8 > _data.Length) { _at = _data.Length; return 0; }
            var v = BinaryPrimitives.ReadDoubleLittleEndian(_data.Slice(_at, 8));
            _at += 8;
            return v;
        }

        public void Skip(WireType wire)
        {
            switch (wire)
            {
                case WireType.Varint: Varint(); break;
                case WireType.Fixed64: _at = Math.Min(_at + 8, _data.Length); break;
                case WireType.Bytes: Bytes(); break;
                case WireType.Fixed32: _at = Math.Min(_at + 4, _data.Length); break;
                default: _at = _data.Length; break;       // unknown: stop rather than guess
            }
        }
    }
}
