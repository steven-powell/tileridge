using Mapsui;
using TileRidge.Terrain;

namespace TileRidge.Scene;

/// <summary>What a shape is, which decides how its points are read.</summary>
public enum ShapeKind
{
    /// <summary>An open run of points. Only the outline is drawn.</summary>
    Polyline,
    /// <summary>A closed ring, optionally with holes. Filled, outlined, or both.</summary>
    Polygon,
    /// <summary>One centre point and a radius in metres.</summary>
    Circle,
    /// <summary>Two opposite corners, in map coordinates.</summary>
    Rectangle,
    /// <summary>
    /// A single position, drawn as a small disc a few pixels across. This is what a GeoJSON
    /// Point becomes; a labelled pin that stands up off the ground is a <see cref="MapMarker"/>.
    /// </summary>
    Point,
}

/// <summary>
/// A colour with an alpha, 0 to 1 each. 1 is solid, 0 is invisible.
///
/// <para>A translucent shape is drawn with the depth buffer read but not written, so it never
/// hides what is behind it and two of them do not blot each other out. What that costs is exact
/// ordering between two translucent shapes that overlap and are at different heights: they blend
/// in the order they were added, not in the order the camera sees them.</para>
/// </summary>
public readonly record struct ShapeColour(float R, float G, float B, float A = 1f)
{
    public static ShapeColour FromBytes(byte r, byte g, byte b, byte a = 255)
        => new(r / 255f, g / 255f, b / 255f, a / 255f);

    /// <summary>Reads <c>#rgb</c>, <c>#rrggbb</c> or <c>#rrggbbaa</c>. Returns null for anything else.</summary>
    public static ShapeColour? TryParse(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var s = hex.Trim();
        if (s.StartsWith('#')) s = s[1..];
        static int H(char c) => c is >= '0' and <= '9' ? c - '0'
            : c is >= 'a' and <= 'f' ? c - 'a' + 10
            : c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;
        foreach (var c in s) if (H(c) < 0) return null;
        return s.Length switch
        {
            3 => FromBytes((byte)(H(s[0]) * 17), (byte)(H(s[1]) * 17), (byte)(H(s[2]) * 17)),
            6 => FromBytes((byte)(H(s[0]) * 16 + H(s[1])), (byte)(H(s[2]) * 16 + H(s[3])), (byte)(H(s[4]) * 16 + H(s[5]))),
            8 => FromBytes((byte)(H(s[0]) * 16 + H(s[1])), (byte)(H(s[2]) * 16 + H(s[3])),
                           (byte)(H(s[4]) * 16 + H(s[5])), (byte)(H(s[6]) * 16 + H(s[7]))),
            _ => null,
        };
    }

    public string ToHex() => A >= 0.999f
        ? $"#{(int)(R * 255):x2}{(int)(G * 255):x2}{(int)(B * 255):x2}"
        : $"#{(int)(R * 255):x2}{(int)(G * 255):x2}{(int)(B * 255):x2}{(int)(A * 255):x2}";
}

/// <summary>
/// Something drawn on the map that is not a tile: a line, a ring, a circle or a rectangle.
///
/// Coordinates are world Web Mercator, the same as <see cref="MapMarker"/> and the camera, so a
/// caller holding latitude and longitude goes through <see cref="TileRidge.Geo.MapShapes"/>, which converts.
///
/// A shape is draped on the ground: its outline and its fill follow the terrain rather than
/// cutting through it. <see cref="HeightMetres"/> lifts it clear of the surface, and
/// <see cref="ExtrudeMetres"/> turns a ring into a solid, which is how a fence or a zone wall is
/// drawn.
/// </summary>
public sealed class MapShape
{
    /// <summary>Caller's own name for it. Not required, and not required to be unique.</summary>
    public string? Id { get; init; }

    public ShapeKind Kind { get; init; } = ShapeKind.Polyline;

    /// <summary>
    /// The outline, in world Mercator. A circle holds one point and reads
    /// <see cref="RadiusMetres"/>; a rectangle holds two opposite corners.
    /// </summary>
    public IReadOnlyList<MPoint> Points { get; init; } = [];

    /// <summary>Rings cut out of a polygon. Ignored by every other kind.</summary>
    public IReadOnlyList<IReadOnlyList<MPoint>> Holes { get; init; } = [];

    public double RadiusMetres { get; init; }

    /// <summary>Null draws no outline.</summary>
    public ShapeColour? Stroke { get; init; } = new(0.95f, 0.30f, 0.25f);

    /// <summary>
    /// Outline width in screen pixels. The ribbon is built in metres and rebuilt when the zoom
    /// changes materially, so a line stays about this wide however far out the camera goes.
    /// </summary>
    public double StrokeWidthPixels { get; init; } = 3;

    /// <summary>Set to hold the width in metres on the ground instead, ignoring the zoom.</summary>
    public double? StrokeWidthMetres { get; init; }

    /// <summary>Null leaves a ring, circle or rectangle unfilled. Meaningless on a polyline.</summary>
    public ShapeColour? Fill { get; init; }

    /// <summary>Metres above the ground, to lift a line clear of the surface it follows.</summary>
    public double HeightMetres { get; init; }

    /// <summary>Turns a closed shape into a solid of this height. Zero leaves it flat.</summary>
    public double ExtrudeMetres { get; init; }

    /// <summary>
    /// Whatever the caller wants to carry along. A shape read from GeoJSON keeps its properties
    /// here, so a file that goes in comes back out with everything it arrived with.
    /// </summary>
    public IReadOnlyDictionary<string, object?>? Properties { get; init; }

    /// <summary>Per-point elevation in metres, where the source had any. Length matches Points.</summary>
    public IReadOnlyList<double?>? Elevations { get; init; }

    /// <summary>Per-point timestamps, where the source had any. Length matches Points.</summary>
    public IReadOnlyList<DateTimeOffset?>? Times { get; init; }

    /// <summary>The points as they are actually drawn: a circle and a rectangle become rings here.</summary>
    /// <param name="pointRadiusUnits">
    /// Radius in map units for a <see cref="ShapeKind.Point"/>, and for a circle given no radius.
    /// A point has no size of its own: it is drawn a few pixels across, so the caller has to say
    /// how big a pixel currently is.
    /// </param>
    /// <param name="unitScale">
    /// <see cref="TileRidge.Geo.MapBody.UnitScale"/>, so a radius in metres means this body's
    /// metres. 1 on the earth, and leaving it out keeps every earlier call exactly as it was.
    /// </param>
    public IReadOnlyList<MPoint> OutlinePoints(
        int circleSegments = 64, double pointRadiusUnits = 0, double unitScale = 1.0)
    {
        switch (Kind)
        {
            case ShapeKind.Point:
            case ShapeKind.Circle:
            {
                if (Points.Count == 0) return [];
                var c = Points[0];
                if (Kind == ShapeKind.Point || RadiusMetres <= 0)
                {
                    if (pointRadiusUnits <= 0) return [c];
                    var disc = new MPoint[circleSegments];
                    for (var i = 0; i < circleSegments; i++)
                    {
                        var t = i * Math.PI * 2 / circleSegments;
                        disc[i] = new MPoint(c.X + Math.Cos(t) * pointRadiusUnits,
                                             c.Y + Math.Sin(t) * pointRadiusUnits);
                    }
                    return disc;
                }
                // Mercator stretches with latitude, so a circle of fixed ground radius is an
                // ellipse in map units unless the radius is converted where it stands.
                var units = MercatorElevation.UnitsPerMetre(c.Y, unitScale) * RadiusMetres;
                var ring = new MPoint[circleSegments];
                for (var i = 0; i < circleSegments; i++)
                {
                    var a = i * Math.PI * 2 / circleSegments;
                    ring[i] = new MPoint(c.X + Math.Cos(a) * units, c.Y + Math.Sin(a) * units);
                }
                return ring;
            }
            case ShapeKind.Rectangle:
            {
                if (Points.Count < 2) return [];
                double x0 = Math.Min(Points[0].X, Points[1].X), x1 = Math.Max(Points[0].X, Points[1].X);
                double y0 = Math.Min(Points[0].Y, Points[1].Y), y1 = Math.Max(Points[0].Y, Points[1].Y);
                return [new MPoint(x0, y0), new MPoint(x1, y0), new MPoint(x1, y1), new MPoint(x0, y1)];
            }
            default:
                return Points;
        }
    }

    /// <summary>True for the kinds that enclose an area, and so can be filled.</summary>
    public bool IsClosed => Kind is ShapeKind.Polygon or ShapeKind.Circle
                                 or ShapeKind.Rectangle or ShapeKind.Point;
}
