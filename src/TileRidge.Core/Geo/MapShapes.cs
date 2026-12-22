using Mapsui;
using TileRidge.Scene;

namespace TileRidge.Geo;

/// <summary>
/// Shortcuts for building shapes from latitude and longitude, and for reading and writing them.
///
/// The renderer works in world Web Mercator, which is the right thing for it and the wrong thing
/// for a caller, who has degrees. Everything here takes degrees — latitude first, as people write
/// them — and converts.
/// </summary>
public static class MapShapes
{
    /// <summary>A line through the given points, latitude and longitude in degrees.</summary>
    public static MapShape Line(IEnumerable<(double Lat, double Lon)> points,
                                ShapeColour? colour = null, double widthPixels = 3, string? id = null)
        => new()
        {
            Id = id,
            Kind = ShapeKind.Polyline,
            Points = points.Select(p => GeoJson.ToMercator(p.Lon, p.Lat)).ToList(),
            Stroke = colour ?? new ShapeColour(0.95f, 0.30f, 0.25f),
            StrokeWidthPixels = widthPixels,
        };

    /// <summary>A closed ring, optionally filled.</summary>
    public static MapShape Polygon(IEnumerable<(double Lat, double Lon)> ring,
                                   ShapeColour? stroke = null, ShapeColour? fill = null,
                                   double widthPixels = 2, string? id = null)
        => new()
        {
            Id = id,
            Kind = ShapeKind.Polygon,
            Points = ring.Select(p => GeoJson.ToMercator(p.Lon, p.Lat)).ToList(),
            Stroke = stroke ?? new ShapeColour(0.95f, 0.30f, 0.25f),
            Fill = fill,
            StrokeWidthPixels = widthPixels,
        };

    /// <summary>A circle of a radius in metres on the ground, about a point.</summary>
    public static MapShape Circle(double lat, double lon, double radiusMetres,
                                  ShapeColour? stroke = null, ShapeColour? fill = null,
                                  double widthPixels = 2, string? id = null)
        => new()
        {
            Id = id,
            Kind = ShapeKind.Circle,
            Points = [GeoJson.ToMercator(lon, lat)],
            RadiusMetres = radiusMetres,
            Stroke = stroke ?? new ShapeColour(0.3f, 0.75f, 1f),
            Fill = fill,
            StrokeWidthPixels = widthPixels,
        };

    /// <summary>An axis-aligned rectangle between two corners. Axis-aligned in the map's axes, not the screen's.</summary>
    public static MapShape Rectangle(double lat1, double lon1, double lat2, double lon2,
                                     ShapeColour? stroke = null, ShapeColour? fill = null,
                                     double widthPixels = 2, string? id = null)
        => new()
        {
            Id = id,
            Kind = ShapeKind.Rectangle,
            Points = [GeoJson.ToMercator(lon1, lat1), GeoJson.ToMercator(lon2, lat2)],
            Stroke = stroke ?? new ShapeColour(0.3f, 0.9f, 0.45f),
            Fill = fill,
            StrokeWidthPixels = widthPixels,
        };

    /// <summary>A dot a few pixels across.</summary>
    public static MapShape Point(double lat, double lon, ShapeColour? colour = null,
                                 double sizePixels = 4, string? id = null)
        => new()
        {
            Id = id,
            Kind = ShapeKind.Point,
            Points = [GeoJson.ToMercator(lon, lat)],
            Stroke = colour ?? new ShapeColour(1f, 0.8f, 0.2f),
            StrokeWidthPixels = sizePixels,
        };

    /// <summary>The latitude and longitude of a shape's points, in degrees.</summary>
    public static IEnumerable<(double Lat, double Lon)> LatLon(this MapShape shape)
    {
        foreach (var p in shape.Points)
        {
            var (lon, lat) = GeoJson.ToLonLat(p.X, p.Y);
            yield return (lat, lon);
        }
    }
}

/// <summary>The formats a drawn path can be saved as and loaded from.</summary>
public enum ShapeFormat { GeoJson, Gpx }

/// <summary>
/// Reading and writing a file of shapes, choosing the format from what is in it.
///
/// Sniffing beats trusting the extension: a <c>.json</c> holding GPX and a <c>.txt</c> holding
/// GeoJSON both turn up, and the first character settles it without reading the whole file.
/// </summary>
public static class ShapeFile
{
    public static ShapeFormat Detect(string text)
    {
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) continue;
            return c == '<' ? ShapeFormat.Gpx : ShapeFormat.GeoJson;
        }
        return ShapeFormat.GeoJson;
    }

    /// <summary>Reads shapes from text in either format.</summary>
    public static IReadOnlyList<MapShape> Read(string text)
        => Detect(text) == ShapeFormat.Gpx ? Gpx.ReadShapes(text) : GeoJson.ReadShapes(text);

    public static string Write(IEnumerable<MapShape> shapes, ShapeFormat format)
        => format == ShapeFormat.Gpx ? Gpx.Write(shapes) : GeoJson.Write(shapes);

    /// <summary>The format a file name asks for, defaulting to GeoJSON.</summary>
    public static ShapeFormat FormatFor(string path)
        => Path.GetExtension(path).Equals(".gpx", StringComparison.OrdinalIgnoreCase)
            ? ShapeFormat.Gpx : ShapeFormat.GeoJson;

    public static IReadOnlyList<MapShape> Load(string path) => Read(File.ReadAllText(path));

    public static void Save(string path, IEnumerable<MapShape> shapes)
        => File.WriteAllText(path, Write(shapes, FormatFor(path)));
}
