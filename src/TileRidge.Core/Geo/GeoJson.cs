using System.Globalization;
using System.Text;
using System.Text.Json;
using Mapsui;
using TileRidge.Scene;

namespace TileRidge.Geo;

/// <summary>
/// Reads and writes GeoJSON, RFC 7946.
///
/// The whole of it, not the part this library happens to draw. A file that goes in comes back out
/// with what it arrived with: every geometry type including nested GeometryCollection, a Feature
/// with a null geometry, polygon holes, positions carrying an altitude, a bbox at any level, an
/// id, and foreign members — anything the spec allows alongside the members it defines.
///
/// What is <em>drawn</em> is a smaller set, because a renderer has to choose a shape for each
/// thing: see <see cref="ReadShapes"/>. What is <em>kept</em> is everything, which is why
/// <see cref="GeoJsonDocument"/> exists separately from the shapes read out of it.
///
/// Coordinates are longitude then latitude in WGS 84, as the spec requires. They are converted to
/// and from the Web Mercator the camera uses on the way through. The spec also allows a position
/// to carry a third number; the reader keeps it as the elevation of that point, and the writer
/// puts it back.
/// </summary>
public static class GeoJson
{
    /// <summary>Reads a document, keeping everything in it.</summary>
    public static GeoJsonDocument Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return GeoJsonDocument.From(doc.RootElement);
    }

    /// <summary>Reads a document and turns whatever can be drawn into shapes.</summary>
    public static IReadOnlyList<MapShape> ReadShapes(string json) => Parse(json).ToShapes();

    /// <summary>Writes shapes as a FeatureCollection.</summary>
    public static string Write(IEnumerable<MapShape> shapes, bool indented = true)
        => GeoJsonDocument.FromShapes(shapes).ToJson(indented);

    // ---- coordinates ----------------------------------------------------------------

    private const double R = 6378137.0;

    /// <summary>Longitude and latitude in degrees to world Web Mercator.</summary>
    public static MPoint ToMercator(double lon, double lat)
    {
        var clamped = Math.Clamp(lat, -89.9999, 89.9999);
        return new MPoint(R * lon * Math.PI / 180.0,
                          R * Math.Log(Math.Tan(Math.PI / 4 + clamped * Math.PI / 360.0)));
    }

    /// <summary>World Web Mercator back to longitude and latitude in degrees.</summary>
    public static (double Lon, double Lat) ToLonLat(double x, double y)
        => (x / R * 180.0 / Math.PI,
            (Math.Atan(Math.Exp(y / R)) * 2 - Math.PI / 2) * 180.0 / Math.PI);

    internal static string Number(double v) =>
        v.ToString("0.#########", CultureInfo.InvariantCulture);
}

/// <summary>A position: longitude, latitude, and the altitude the spec allows after them.</summary>
public readonly record struct GeoPosition(double Lon, double Lat, double? Altitude = null)
{
    public MPoint ToMercator() => GeoJson.ToMercator(Lon, Lat);

    public static GeoPosition FromMercator(MPoint p, double? altitude = null)
    {
        var (lon, lat) = GeoJson.ToLonLat(p.X, p.Y);
        return new GeoPosition(lon, lat, altitude);
    }
}

/// <summary>Every geometry type the spec defines.</summary>
public enum GeoJsonGeometryType
{
    Point, MultiPoint, LineString, MultiLineString, Polygon, MultiPolygon, GeometryCollection,
}

/// <summary>
/// One geometry, in the spec's own shape rather than this renderer's.
///
/// The coordinate nesting differs per type, so rather than seven classes the positions are held
/// three deep and each type says how many of those levels it uses: a LineString fills one ring, a
/// Polygon fills one ring per linear ring, a MultiPolygon fills one group per polygon.
/// </summary>
public sealed class GeoJsonGeometry
{
    public GeoJsonGeometryType Type { get; init; }

    /// <summary>Groups of rings of positions. See the class remarks for how deep each type goes.</summary>
    public IReadOnlyList<IReadOnlyList<IReadOnlyList<GeoPosition>>> Coordinates { get; init; } = [];

    /// <summary>Only a GeometryCollection has these, and they may nest again.</summary>
    public IReadOnlyList<GeoJsonGeometry> Geometries { get; init; } = [];

    public double[]? BoundingBox { get; init; }

    /// <summary>Members the spec does not define, kept so a round trip loses nothing.</summary>
    public IReadOnlyDictionary<string, JsonElement>? Foreign { get; init; }

    /// <summary>Every position in this geometry and anything nested inside it.</summary>
    public IEnumerable<GeoPosition> AllPositions()
    {
        foreach (var group in Coordinates)
            foreach (var ring in group)
                foreach (var p in ring) yield return p;
        foreach (var g in Geometries)
            foreach (var p in g.AllPositions()) yield return p;
    }
}

/// <summary>A Feature: a geometry that may be null, properties that may be null, and an id.</summary>
public sealed class GeoJsonFeature
{
    public GeoJsonGeometry? Geometry { get; init; }

    /// <summary>Null is a different thing from empty, and the spec allows both. This keeps them apart.</summary>
    public IReadOnlyDictionary<string, JsonElement>? Properties { get; init; }

    /// <summary>A string or a number, per the spec. Kept as it came.</summary>
    public JsonElement? Id { get; init; }

    public double[]? BoundingBox { get; init; }

    public IReadOnlyDictionary<string, JsonElement>? Foreign { get; init; }
}

/// <summary>
/// A whole GeoJSON document: a FeatureCollection, a single Feature, or a bare geometry — the spec
/// allows any of the three at the top level, and so does this.
/// </summary>
public sealed class GeoJsonDocument
{
    /// <summary>"FeatureCollection", "Feature", or a geometry type.</summary>
    public string Type { get; init; } = "FeatureCollection";

    public IReadOnlyList<GeoJsonFeature> Features { get; init; } = [];

    /// <summary>Set when the top level is a bare geometry rather than a feature.</summary>
    public GeoJsonGeometry? Geometry { get; init; }

    public double[]? BoundingBox { get; init; }

    public IReadOnlyDictionary<string, JsonElement>? Foreign { get; init; }

    // ---- reading --------------------------------------------------------------------

    private static readonly string[] DocumentMembers = ["type", "features", "bbox", "geometry", "properties", "id"];
    private static readonly string[] GeometryMembers = ["type", "coordinates", "geometries", "bbox"];

    public static GeoJsonDocument From(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException("GeoJSON must be an object.");
        var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString()! : throw new FormatException("GeoJSON needs a \"type\".");

        var bbox = ReadBbox(root);
        var foreign = Foreigners(root, DocumentMembers);

        if (type == "FeatureCollection")
        {
            var features = new List<GeoJsonFeature>();
            if (root.TryGetProperty("features", out var fs) && fs.ValueKind == JsonValueKind.Array)
                foreach (var f in fs.EnumerateArray()) features.Add(ReadFeature(f));
            return new GeoJsonDocument { Type = type, Features = features, BoundingBox = bbox, Foreign = foreign };
        }
        if (type == "Feature")
            return new GeoJsonDocument { Type = type, Features = [ReadFeature(root)], BoundingBox = bbox, Foreign = foreign };

        return new GeoJsonDocument { Type = type, Geometry = ReadGeometry(root), BoundingBox = bbox, Foreign = foreign };
    }

    private static GeoJsonFeature ReadFeature(JsonElement f)
    {
        GeoJsonGeometry? geometry = null;
        if (f.TryGetProperty("geometry", out var g) && g.ValueKind == JsonValueKind.Object)
            geometry = ReadGeometry(g);

        IReadOnlyDictionary<string, JsonElement>? props = null;
        if (f.TryGetProperty("properties", out var p) && p.ValueKind == JsonValueKind.Object)
        {
            var d = new Dictionary<string, JsonElement>();
            foreach (var m in p.EnumerateObject()) d[m.Name] = m.Value.Clone();
            props = d;
        }

        JsonElement? id = f.TryGetProperty("id", out var i) ? i.Clone() : null;
        return new GeoJsonFeature
        {
            Geometry = geometry,
            Properties = props,
            Id = id,
            BoundingBox = ReadBbox(f),
            Foreign = Foreigners(f, DocumentMembers),
        };
    }

    private static GeoJsonGeometry ReadGeometry(JsonElement g)
    {
        var name = g.TryGetProperty("type", out var t) ? t.GetString() : null;
        if (!Enum.TryParse<GeoJsonGeometryType>(name, out var type))
            throw new FormatException($"unknown geometry type \"{name}\"");

        var bbox = ReadBbox(g);
        var foreign = Foreigners(g, GeometryMembers);

        if (type == GeoJsonGeometryType.GeometryCollection)
        {
            var inner = new List<GeoJsonGeometry>();
            if (g.TryGetProperty("geometries", out var gs) && gs.ValueKind == JsonValueKind.Array)
                foreach (var child in gs.EnumerateArray()) inner.Add(ReadGeometry(child));
            return new GeoJsonGeometry { Type = type, Geometries = inner, BoundingBox = bbox, Foreign = foreign };
        }

        var coords = g.TryGetProperty("coordinates", out var c) ? c : default;
        var groups = type switch
        {
            // An empty "coordinates" is legal and means an empty geometry.
            GeoJsonGeometryType.Point => Wrap(Wrap(ReadPositions(coords, 0))),
            GeoJsonGeometryType.MultiPoint or GeoJsonGeometryType.LineString => Wrap(Wrap(ReadPositions(coords, 1))),
            GeoJsonGeometryType.MultiLineString or GeoJsonGeometryType.Polygon => Wrap(ReadRings(coords)),
            GeoJsonGeometryType.MultiPolygon => ReadGroups(coords),
            _ => [],
        };
        return new GeoJsonGeometry { Type = type, Coordinates = groups, BoundingBox = bbox, Foreign = foreign };
    }

    private static IReadOnlyList<T> Wrap<T>(T one) => [one];

    private static IReadOnlyList<GeoPosition> ReadPositions(JsonElement e, int depth)
    {
        var list = new List<GeoPosition>();
        if (e.ValueKind != JsonValueKind.Array) return list;
        if (depth == 0) { if (e.GetArrayLength() > 0) list.Add(ReadPosition(e)); return list; }
        foreach (var p in e.EnumerateArray()) list.Add(ReadPosition(p));
        return list;
    }

    private static IReadOnlyList<IReadOnlyList<GeoPosition>> ReadRings(JsonElement e)
    {
        var rings = new List<IReadOnlyList<GeoPosition>>();
        if (e.ValueKind != JsonValueKind.Array) return rings;
        foreach (var r in e.EnumerateArray()) rings.Add(ReadPositions(r, 1));
        return rings;
    }

    private static IReadOnlyList<IReadOnlyList<IReadOnlyList<GeoPosition>>> ReadGroups(JsonElement e)
    {
        var groups = new List<IReadOnlyList<IReadOnlyList<GeoPosition>>>();
        if (e.ValueKind != JsonValueKind.Array) return groups;
        foreach (var g in e.EnumerateArray()) groups.Add(ReadRings(g));
        return groups;
    }

    private static GeoPosition ReadPosition(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() < 2)
            throw new FormatException("a position needs at least a longitude and a latitude");
        var lon = e[0].GetDouble();
        var lat = e[1].GetDouble();
        double? alt = e.GetArrayLength() >= 3 && e[2].ValueKind == JsonValueKind.Number ? e[2].GetDouble() : null;
        return new GeoPosition(lon, lat, alt);
    }

    private static double[]? ReadBbox(JsonElement e)
    {
        if (!e.TryGetProperty("bbox", out var b) || b.ValueKind != JsonValueKind.Array) return null;
        var v = new double[b.GetArrayLength()];
        for (var i = 0; i < v.Length; i++) v[i] = b[i].GetDouble();
        return v;
    }

    private static IReadOnlyDictionary<string, JsonElement>? Foreigners(JsonElement e, string[] known)
    {
        Dictionary<string, JsonElement>? d = null;
        foreach (var m in e.EnumerateObject())
        {
            if (Array.IndexOf(known, m.Name) >= 0) continue;
            (d ??= new())[m.Name] = m.Value.Clone();
        }
        return d;
    }

    // ---- turning it into things this renderer draws ---------------------------------

    /// <summary>
    /// Flattens the document into shapes.
    ///
    /// A multi-part geometry becomes one shape per part, and a GeometryCollection is walked right
    /// down however deep it goes. The feature's properties travel with every shape it produced,
    /// along with its id, so writing them back out reassembles a file that says the same thing —
    /// not, byte for byte, the same file.
    ///
    /// Colours follow the simplestyle convention — <c>stroke</c>, <c>stroke-width</c>,
    /// <c>stroke-opacity</c>, <c>fill</c>, <c>fill-opacity</c> — because that is what the tools
    /// that write GeoJSON by hand actually use.
    /// </summary>
    public IReadOnlyList<MapShape> ToShapes()
    {
        var shapes = new List<MapShape>();
        if (Geometry is not null) Flatten(Geometry, null, shapes);
        foreach (var f in Features) Flatten(f.Geometry, f, shapes);
        return shapes;
    }

    private static void Flatten(GeoJsonGeometry? g, GeoJsonFeature? feature, List<MapShape> into)
    {
        if (g is null) return;        // a Feature with a null geometry is legal and draws nothing

        if (g.Type == GeoJsonGeometryType.GeometryCollection)
        {
            foreach (var child in g.Geometries) Flatten(child, feature, into);
            return;
        }

        switch (g.Type)
        {
            case GeoJsonGeometryType.Point:
                foreach (var ring in g.Coordinates)
                    foreach (var r in ring)
                        if (r.Count > 0) into.Add(Make(ShapeKind.Point, [r[0]], [], feature));
                break;
            case GeoJsonGeometryType.MultiPoint:
                foreach (var ring in g.Coordinates)
                    foreach (var r in ring)
                        foreach (var p in r) into.Add(Make(ShapeKind.Point, [p], [], feature));
                break;
            case GeoJsonGeometryType.LineString:
                foreach (var ring in g.Coordinates)
                    foreach (var r in ring)
                        if (r.Count >= 2) into.Add(Make(ShapeKind.Polyline, r, [], feature));
                break;
            case GeoJsonGeometryType.MultiLineString:
                foreach (var group in g.Coordinates)
                    foreach (var r in group)
                        if (r.Count >= 2) into.Add(Make(ShapeKind.Polyline, r, [], feature));
                break;
            case GeoJsonGeometryType.Polygon:
            case GeoJsonGeometryType.MultiPolygon:
                foreach (var polygon in g.Coordinates)
                {
                    if (polygon.Count == 0) continue;
                    into.Add(Make(ShapeKind.Polygon, Open(polygon[0]),
                                  polygon.Skip(1).Select(Open).ToList(), feature));
                }
                break;
        }
    }

    /// <summary>
    /// Drops a linear ring's repeated closing position.
    ///
    /// GeoJSON requires it; this renderer's rings are open and the writer puts it back. Kept, it
    /// would be a zero-length segment at the seam, and every save of a loaded file would grow the
    /// ring by one more copy of its first point.
    /// </summary>
    private static IReadOnlyList<GeoPosition> Open(IReadOnlyList<GeoPosition> ring)
    {
        if (ring.Count >= 2 &&
            Math.Abs(ring[0].Lon - ring[^1].Lon) < 1e-12 &&
            Math.Abs(ring[0].Lat - ring[^1].Lat) < 1e-12)
            return ring.Take(ring.Count - 1).ToList();
        return ring;
    }

    private static MapShape Make(ShapeKind kind, IReadOnlyList<GeoPosition> ring,
                                 IReadOnlyList<IReadOnlyList<GeoPosition>> holes, GeoJsonFeature? feature)
    {
        var props = feature?.Properties;
        var stroke = ShapeColour.TryParse(Text(props, "stroke")) ?? new ShapeColour(0.95f, 0.30f, 0.25f);
        if (Num(props, "stroke-opacity") is { } so) stroke = stroke with { A = (float)so };
        ShapeColour? fill = ShapeColour.TryParse(Text(props, "fill"));
        if (fill is { } f && Num(props, "fill-opacity") is { } fo) fill = f with { A = (float)fo };
        // No fill unless the file asks for one. A default translucent fill would be a lie: the
        // scene instance carries three colour channels and no alpha, so every fill draws solid
        // and a polygon would come out as an opaque slab over the map. See ShapeColour.A.


        var elevations = ring.Select(p => p.Altitude).ToList();
        return new MapShape
        {
            Id = feature?.Id?.ToString(),
            Kind = kind,
            Points = ring.Select(p => p.ToMercator()).ToList(),
            Holes = holes.Select(h => (IReadOnlyList<MPoint>)h.Select(p => p.ToMercator()).ToList()).ToList(),
            Stroke = stroke,
            StrokeWidthPixels = Num(props, "stroke-width") ?? 3,
            Fill = fill,
            Elevations = elevations.Any(e => e is not null) ? elevations : null,
            Properties = props?.ToDictionary(kv => kv.Key, kv => (object?)kv.Value),
        };
    }

    private static string? Text(IReadOnlyDictionary<string, JsonElement>? p, string key)
        => p is not null && p.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Num(IReadOnlyDictionary<string, JsonElement>? p, string key)
        => p is not null && p.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    // ---- writing --------------------------------------------------------------------

    public static GeoJsonDocument FromShapes(IEnumerable<MapShape> shapes)
    {
        var features = new List<GeoJsonFeature>();
        foreach (var s in shapes)
        {
            var geometry = ToGeometry(s);
            if (geometry is null) continue;
            var props = new Dictionary<string, JsonElement>();
            if (s.Properties is not null)
                foreach (var kv in s.Properties)
                    if (kv.Value is JsonElement je) props[kv.Key] = je;
                    else props[kv.Key] = JsonSerializer.SerializeToElement(kv.Value);

            if (s.Stroke is { } stroke)
            {
                props["stroke"] = JsonSerializer.SerializeToElement(stroke.ToHex()[..7]);
                props["stroke-width"] = JsonSerializer.SerializeToElement(s.StrokeWidthPixels);
                if (stroke.A < 0.999f) props["stroke-opacity"] = JsonSerializer.SerializeToElement(stroke.A);
            }
            if (s.Fill is { } fill)
            {
                props["fill"] = JsonSerializer.SerializeToElement(fill.ToHex()[..7]);
                props["fill-opacity"] = JsonSerializer.SerializeToElement(fill.A);
            }
            features.Add(new GeoJsonFeature
            {
                Geometry = geometry,
                Properties = props,
                Id = s.Id is null ? null : JsonSerializer.SerializeToElement(s.Id),
            });
        }
        return new GeoJsonDocument { Type = "FeatureCollection", Features = features };
    }

    private static GeoJsonGeometry? ToGeometry(MapShape s)
    {
        IReadOnlyList<GeoPosition> Ring(IReadOnlyList<MPoint> pts, bool close)
        {
            var list = new List<GeoPosition>(pts.Count + 1);
            for (var i = 0; i < pts.Count; i++)
                list.Add(GeoPosition.FromMercator(pts[i],
                    s.Elevations is { } e && i < e.Count ? e[i] : null));
            // A GeoJSON linear ring has to close on itself; this renderer's rings do not.
            if (close && list.Count > 2 &&
                (Math.Abs(list[0].Lon - list[^1].Lon) > 1e-12 || Math.Abs(list[0].Lat - list[^1].Lat) > 1e-12))
                list.Add(list[0]);
            return list;
        }

        switch (s.Kind)
        {
            case ShapeKind.Point:
                if (s.Points.Count == 0) return null;
                return new GeoJsonGeometry
                {
                    Type = GeoJsonGeometryType.Point,
                    Coordinates = [[Ring([s.Points[0]], close: false)]],
                };
            case ShapeKind.Polyline:
                if (s.Points.Count < 2) return null;
                return new GeoJsonGeometry
                {
                    Type = GeoJsonGeometryType.LineString,
                    Coordinates = [[Ring(s.Points, close: false)]],
                };
            default:
            {
                // A circle and a rectangle have no GeoJSON of their own: both are written as the
                // ring they are drawn as, which is what every other reader will understand.
                var outline = s.OutlinePoints();
                if (outline.Count < 3) return null;
                var rings = new List<IReadOnlyList<GeoPosition>> { Ring(outline, close: true) };
                foreach (var h in s.Holes) if (h.Count >= 3) rings.Add(Ring(h, close: true));
                return new GeoJsonGeometry { Type = GeoJsonGeometryType.Polygon, Coordinates = [rings] };
            }
        }
    }

    public string ToJson(bool indented = true)
    {
        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = indented }))
        {
            w.WriteStartObject();
            w.WriteString("type", Type);
            WriteBbox(w, BoundingBox);
            if (Type == "FeatureCollection")
            {
                w.WriteStartArray("features");
                foreach (var f in Features) WriteFeature(w, f);
                w.WriteEndArray();
            }
            else if (Type == "Feature" && Features.Count > 0)
            {
                WriteFeatureBody(w, Features[0]);
            }
            else if (Geometry is not null)
            {
                WriteGeometryBody(w, Geometry);
            }
            WriteForeign(w, Foreign);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteFeature(Utf8JsonWriter w, GeoJsonFeature f)
    {
        w.WriteStartObject();
        w.WriteString("type", "Feature");
        WriteFeatureBody(w, f);
        w.WriteEndObject();
    }

    private static void WriteFeatureBody(Utf8JsonWriter w, GeoJsonFeature f)
    {
        WriteBbox(w, f.BoundingBox);
        if (f.Id is { } id) { w.WritePropertyName("id"); id.WriteTo(w); }
        w.WritePropertyName("geometry");
        if (f.Geometry is null) w.WriteNullValue();
        else { w.WriteStartObject(); WriteGeometryBody(w, f.Geometry); w.WriteEndObject(); }
        w.WritePropertyName("properties");
        if (f.Properties is null) w.WriteNullValue();
        else
        {
            w.WriteStartObject();
            foreach (var kv in f.Properties) { w.WritePropertyName(kv.Key); kv.Value.WriteTo(w); }
            w.WriteEndObject();
        }
        WriteForeign(w, f.Foreign);
    }

    private static void WriteGeometryBody(Utf8JsonWriter w, GeoJsonGeometry g)
    {
        w.WriteString("type", g.Type.ToString());
        WriteBbox(w, g.BoundingBox);
        if (g.Type == GeoJsonGeometryType.GeometryCollection)
        {
            w.WriteStartArray("geometries");
            foreach (var child in g.Geometries) { w.WriteStartObject(); WriteGeometryBody(w, child); w.WriteEndObject(); }
            w.WriteEndArray();
        }
        else
        {
            w.WritePropertyName("coordinates");
            switch (g.Type)
            {
                case GeoJsonGeometryType.Point:
                    WritePosition(w, First(g)); break;
                case GeoJsonGeometryType.MultiPoint:
                case GeoJsonGeometryType.LineString:
                    WriteRing(w, Ring0(g)); break;
                case GeoJsonGeometryType.MultiLineString:
                case GeoJsonGeometryType.Polygon:
                    WriteRings(w, g.Coordinates.Count > 0 ? g.Coordinates[0] : []); break;
                case GeoJsonGeometryType.MultiPolygon:
                    w.WriteStartArray();
                    foreach (var poly in g.Coordinates) WriteRings(w, poly);
                    w.WriteEndArray();
                    break;
            }
        }
        WriteForeign(w, g.Foreign);
    }

    private static IReadOnlyList<GeoPosition> Ring0(GeoJsonGeometry g)
        => g.Coordinates.Count > 0 && g.Coordinates[0].Count > 0 ? g.Coordinates[0][0] : [];

    private static GeoPosition? First(GeoJsonGeometry g)
    {
        var r = Ring0(g);
        return r.Count > 0 ? r[0] : null;
    }

    private static void WritePosition(Utf8JsonWriter w, GeoPosition? p)
    {
        if (p is null) { w.WriteStartArray(); w.WriteEndArray(); return; }
        w.WriteStartArray();
        w.WriteRawValue(GeoJson.Number(p.Value.Lon));
        w.WriteRawValue(GeoJson.Number(p.Value.Lat));
        if (p.Value.Altitude is { } a) w.WriteRawValue(GeoJson.Number(a));
        w.WriteEndArray();
    }

    private static void WriteRing(Utf8JsonWriter w, IReadOnlyList<GeoPosition> ring)
    {
        w.WriteStartArray();
        foreach (var p in ring) WritePosition(w, p);
        w.WriteEndArray();
    }

    private static void WriteRings(Utf8JsonWriter w, IReadOnlyList<IReadOnlyList<GeoPosition>> rings)
    {
        w.WriteStartArray();
        foreach (var r in rings) WriteRing(w, r);
        w.WriteEndArray();
    }

    private static void WriteBbox(Utf8JsonWriter w, double[]? bbox)
    {
        if (bbox is null) return;
        w.WriteStartArray("bbox");
        foreach (var v in bbox) w.WriteRawValue(GeoJson.Number(v));
        w.WriteEndArray();
    }

    private static void WriteForeign(Utf8JsonWriter w, IReadOnlyDictionary<string, JsonElement>? foreign)
    {
        if (foreign is null) return;
        foreach (var kv in foreign) { w.WritePropertyName(kv.Key); kv.Value.WriteTo(w); }
    }
}
