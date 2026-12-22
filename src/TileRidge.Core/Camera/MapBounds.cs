using TileRidge.Geo;

namespace TileRidge.Camera;

/// <summary>
/// A rectangle of the world the map is held inside: one city, one region, one site.
///
/// Given in longitude and latitude because that is what a person has to hand, and converted to
/// projected metres once, here, rather than at every place that compares against it.
/// </summary>
/// <param name="MinLongitude">West edge, degrees.</param>
/// <param name="MinLatitude">South edge, degrees.</param>
/// <param name="MaxLongitude">East edge, degrees.</param>
/// <param name="MaxLatitude">North edge, degrees.</param>
public readonly record struct MapBounds(
    double MinLongitude, double MinLatitude, double MaxLongitude, double MaxLatitude)
{
    /// <summary>A square of the given width centred on a point, which is usually what a city wants.</summary>
    /// <param name="longitude">Centre longitude, degrees.</param>
    /// <param name="latitude">Centre latitude, degrees.</param>
    /// <param name="kilometres">Width and height of the square, in kilometres.</param>
    public static MapBounds Around(double longitude, double latitude, double kilometres)
    {
        var halfLat = kilometres / 2.0 / 111.32;
        // Degrees of longitude shrink towards the poles, so the east-west half-width is widened
        // by 1/cos(latitude) to keep the square square on the ground.
        var cos = Math.Max(Math.Cos(latitude * Math.PI / 180.0), 1e-6);
        var halfLon = halfLat / cos;
        return new MapBounds(longitude - halfLon, latitude - halfLat, longitude + halfLon, latitude + halfLat);
    }

    /// <summary>The same rectangle in projected metres, ordered so min is always below max.</summary>
    public (double MinX, double MinY, double MaxX, double MaxY) ToProjected()
    {
        var a = GeoJson.ToMercator(MinLongitude, MinLatitude);
        var b = GeoJson.ToMercator(MaxLongitude, MaxLatitude);
        return (Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
    }

    /// <summary>True where this rectangle and the given projected one share any area at all.</summary>
    public bool Intersects(double minX, double minY, double maxX, double maxY)
    {
        var (x0, y0, x1, y1) = ToProjected();
        return maxX > x0 && minX < x1 && maxY > y0 && minY < y1;
    }
}
