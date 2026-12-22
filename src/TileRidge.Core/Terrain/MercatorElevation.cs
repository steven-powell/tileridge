namespace TileRidge.Terrain;

/// <summary>Converting real elevations into the stretched vertical scale of EPSG:3857.</summary>
public static class MercatorElevation
{
    public const double EarthRadius = 6378137.0;

    /// <summary>
    /// How many projected map units represent one real metre of height at a given northing.
    ///
    /// Web Mercator stretches horizontal distance by 1/cos(latitude), so a height left in true
    /// metres is drawn too short by exactly that factor: at Mount Rainier relief would show at
    /// about 68% of its real steepness, and the error grows towards the poles.
    /// </summary>
    public static double UnitsPerMetre(double worldY)
        => Math.Cosh(Math.Clamp(worldY, -2.5e7, 2.5e7) / EarthRadius);

    /// <summary>Latitude in degrees for a Web Mercator northing.</summary>
    public static double LatitudeDegrees(double worldY)
        => Math.Atan(Math.Sinh(worldY / EarthRadius)) * 180.0 / Math.PI;
}
