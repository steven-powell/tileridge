namespace TileRidge.Geo;

/// <summary>
/// The world a map is of: its name and how big it is.
///
/// <para>Everything else in the engine works in map units, and those are deliberately the
/// <i>same size whatever the body is</i>. A Web Mercator world is 2 pi R across however large R
/// happens to be, so if the map space were scaled per body then every resolution, every zoom
/// band and the globe's own radius would move together and nothing on screen would differ - the
/// Moon would simply be a differently painted Earth. Keeping the map space fixed means a tile
/// pyramid, a camera, a globe warp and three backends carry over to another planet without a
/// line of change.</para>
///
/// <para>What a body does change is the conversion between map units and <i>real metres</i>.
/// The Moon's circumference is a little over a quarter of the earth's, so one lunar metre is
/// about 3.67 map units where an earth metre is one. That single scalar is
/// <see cref="UnitScale"/>, and feeding it through <see cref="TileRidge.Terrain.MercatorElevation.UnitsPerMetre"/>
/// is what makes a scale bar, a camera height, an elevation and the globe's own resolution band
/// all come out in the body's true metres rather than in the earth's.</para>
/// </summary>
/// <param name="Name">What to call it, for readouts and attribution.</param>
/// <param name="RadiusMetres">
/// The body's mean radius. Spheres throughout, as Web Mercator treats the earth: the flattening
/// that matters for geodesy is far below what a global mosaic resolves, and a tile schema has no
/// way to express it anyway.
/// </param>
public sealed record MapBody(string Name, double RadiusMetres)
{
    /// <summary>The earth, as Web Mercator has it: a sphere of 6,378,137 m.</summary>
    public static readonly MapBody Earth = new("Earth", 6378137.0);

    /// <summary>
    /// How many map units one real metre of this body occupies at its equator: 1 for the earth,
    /// larger for anything smaller.
    ///
    /// <para>This is a ratio of radii and not a unit conversion by mistake. The map is 2 pi
    /// R_earth units around for every body, and the body is 2 pi R metres around, so a metre
    /// takes R_earth / R of them.</para>
    /// </summary>
    public double UnitScale => Earth.RadiusMetres / RadiusMetres;

    /// <summary>How far round the body's equator, in its own metres.</summary>
    public double CircumferenceMetres => 2 * Math.PI * RadiusMetres;

    public override string ToString() => $"{Name} (r={RadiusMetres / 1000.0:N0} km)";
}
