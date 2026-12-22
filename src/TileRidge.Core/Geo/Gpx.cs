using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Mapsui;
using TileRidge.Scene;

namespace TileRidge.Geo;

/// <summary>
/// Reads and writes GPX 1.1, the format a GPS unit or a phone produces.
///
/// GeoJSON is this library's own format for drawn shapes; GPX is here because a recorded path is
/// what GPX is for, and because it carries two things GeoJSON has no place for: an elevation and
/// a timestamp on every point. Those are what turn a drawn line into a flight the camera can be
/// flown along.
///
/// All three of its containers are read — waypoints, routes and tracks — and a track's segments
/// are kept apart rather than run together, because the gap between two segments is where the
/// recorder stopped and is not a line anyone drew.
///
/// The namespace is honoured but not insisted on: plenty of files in the wild declare none, and
/// refusing those would be pedantry rather than correctness.
/// </summary>
public static class Gpx
{
    public const string Namespace = "http://www.topografix.com/GPX/1/1";

    /// <summary>Everything drawable in a GPX file: waypoints as points, routes and track segments as lines.</summary>
    public static IReadOnlyList<MapShape> ReadShapes(string xml)
    {
        var doc = XDocument.Parse(xml);
        var root = doc.Root ?? throw new FormatException("empty GPX");
        var shapes = new List<MapShape>();

        foreach (var wpt in Children(root, "wpt"))
        {
            var p = ReadPoint(wpt);
            if (p is null) continue;
            shapes.Add(new MapShape
            {
                Kind = ShapeKind.Point,
                Id = Text(wpt, "name"),
                Points = [p.Value.Point],
                Elevations = p.Value.Elevation is null ? null : [p.Value.Elevation],
                Times = p.Value.Time is null ? null : [p.Value.Time],
                Stroke = new ShapeColour(1f, 0.75f, 0.1f),
                Properties = Describe(wpt),
            });
        }

        foreach (var rte in Children(root, "rte"))
            AddLine(shapes, Children(rte, "rtept"), Text(rte, "name"), Describe(rte),
                    new ShapeColour(0.2f, 0.65f, 1f));

        foreach (var trk in Children(root, "trk"))
        {
            var name = Text(trk, "name");
            var props = Describe(trk);
            foreach (var seg in Children(trk, "trkseg"))
                AddLine(shapes, Children(seg, "trkpt"), name, props, new ShapeColour(0.95f, 0.3f, 0.25f));
        }
        return shapes;
    }

    private static void AddLine(List<MapShape> into, IEnumerable<XElement> points, string? name,
                                IReadOnlyDictionary<string, object?>? props, ShapeColour colour)
    {
        var pts = new List<MPoint>();
        var elevations = new List<double?>();
        var times = new List<DateTimeOffset?>();
        foreach (var e in points)
        {
            var p = ReadPoint(e);
            if (p is null) continue;
            pts.Add(p.Value.Point);
            elevations.Add(p.Value.Elevation);
            times.Add(p.Value.Time);
        }
        if (pts.Count < 2) return;
        into.Add(new MapShape
        {
            Kind = ShapeKind.Polyline,
            Id = name,
            Points = pts,
            Elevations = elevations.Any(e => e is not null) ? elevations : null,
            Times = times.Any(t => t is not null) ? times : null,
            Stroke = colour,
            StrokeWidthPixels = 4,
            Properties = props,
        });
    }

    private static (MPoint Point, double? Elevation, DateTimeOffset? Time)? ReadPoint(XElement e)
    {
        var lat = e.Attribute("lat")?.Value;
        var lon = e.Attribute("lon")?.Value;
        if (lat is null || lon is null) return null;
        if (!double.TryParse(lat, NumberStyles.Float, CultureInfo.InvariantCulture, out var la) ||
            !double.TryParse(lon, NumberStyles.Float, CultureInfo.InvariantCulture, out var lo)) return null;

        double? ele = null;
        if (Text(e, "ele") is { } s &&
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) ele = v;

        DateTimeOffset? time = null;
        if (Text(e, "time") is { } t &&
            DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var dt)) time = dt;

        return (GeoJson.ToMercator(lo, la), ele, time);
    }

    /// <summary>Keeps the descriptive children, so a file that goes in says the same on the way out.</summary>
    private static IReadOnlyDictionary<string, object?>? Describe(XElement e)
    {
        Dictionary<string, object?>? d = null;
        foreach (var name in new[] { "name", "cmt", "desc", "src", "type", "sym" })
            if (Text(e, name) is { } v) (d ??= new())[name] = v;
        return d;
    }

    // Namespace-agnostic on purpose: see the class remarks.
    private static IEnumerable<XElement> Children(XElement parent, string local)
        => parent.Elements().Where(c => c.Name.LocalName == local);

    private static string? Text(XElement parent, string local)
        => Children(parent, local).FirstOrDefault()?.Value;

    /// <summary>
    /// Writes shapes as GPX: lines become tracks, points become waypoints.
    ///
    /// Elevation and time are written where the shape has them, so a path recorded here and a
    /// path recorded by a GPS unit are the same kind of file.
    /// </summary>
    public static string Write(IEnumerable<MapShape> shapes, string creator = "TileRidge")
    {
        XNamespace ns = Namespace;
        var root = new XElement(ns + "gpx",
            new XAttribute("version", "1.1"),
            new XAttribute("creator", creator));

        foreach (var s in shapes)
        {
            if (s.Kind == ShapeKind.Point)
            {
                if (s.Points.Count == 0) continue;
                root.Add(Point(ns + "wpt", s, 0));
                continue;
            }
            var outline = s.Kind == ShapeKind.Polyline ? s.Points : s.OutlinePoints();
            if (outline.Count < 2) continue;
            var seg = new XElement(ns + "trkseg");
            for (var i = 0; i < outline.Count; i++) seg.Add(Point(ns + "trkpt", s, i, outline));
            var trk = new XElement(ns + "trk");
            if (s.Id is { } id) trk.Add(new XElement(ns + "name", id));
            trk.Add(seg);
            root.Add(trk);
        }

        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), root);
        using var writer = new StringWriter();
        using (var xml = XmlWriter.Create(writer, new XmlWriterSettings { Indent = true }))
            doc.Save(xml);
        return writer.ToString();
    }

    private static XElement Point(XName name, MapShape s, int index, IReadOnlyList<MPoint>? pts = null)
    {
        var p = (pts ?? s.Points)[index];
        var (lon, lat) = GeoJson.ToLonLat(p.X, p.Y);
        var e = new XElement(name,
            new XAttribute("lat", lat.ToString("0.#########", CultureInfo.InvariantCulture)),
            new XAttribute("lon", lon.ToString("0.#########", CultureInfo.InvariantCulture)));
        XNamespace ns = name.Namespace;
        if (s.Elevations is { } els && index < els.Count && els[index] is { } ele)
            e.Add(new XElement(ns + "ele", ele.ToString("0.###", CultureInfo.InvariantCulture)));
        if (s.Times is { } times && index < times.Count && times[index] is { } t)
            e.Add(new XElement(ns + "time", t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)));
        if (index == 0 && s.Id is { } id && name.LocalName == "wpt")
            e.Add(new XElement(ns + "name", id));
        return e;
    }
}
