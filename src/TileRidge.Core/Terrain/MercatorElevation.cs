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
    ///
    /// <para><paramref name="unitScale"/> is <see cref="TileRidge.Geo.MapBody.UnitScale"/>, and
    /// is 1 for the earth. The map space is the same size for every body - see
    /// <see cref="TileRidge.Geo.MapBody"/> for why - so a smaller world packs more of its own
    /// metres into the same span, and this is the only place that difference enters. Leave it at
    /// the default and every call reads exactly as it did before planets existed.</para>
    /// </summary>
    public static double UnitsPerMetre(double worldY, double unitScale = 1.0)
        => Math.Cosh(Math.Clamp(worldY, -2.5e7, 2.5e7) / EarthRadius) * unitScale;

    /// <summary>Latitude in degrees for a Web Mercator northing.</summary>
    /// <remarks>
    /// No body scale here, and that is not an omission: the projection is a pure mapping between
    /// a northing and a latitude on a unit sphere, so it is the same arithmetic on every world.
    /// </remarks>
    public static double LatitudeDegrees(double worldY)
        => Math.Atan(Math.Sinh(worldY / EarthRadius)) * 180.0 / Math.PI;
}
