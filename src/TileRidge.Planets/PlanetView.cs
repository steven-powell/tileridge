using TileRidge.Camera;

namespace TileRidge.Planets;

/// <summary>
/// Points an engine at another world: the right size, the right imagery, the right polar colour,
/// and everything that only exists on the earth switched off.
///
/// <para>One call rather than a dozen, because the dozen have to agree. A body whose radius is
/// set but whose globe band is not comes round at the wrong distance; a body with the earth's
/// building source still set asks OpenFreeMap for Martian streets on every pan.</para>
/// </summary>
public static class PlanetView
{
    /// <summary>
    /// Shows <paramref name="body"/> in <paramref name="engine"/>, with <paramref name="layer"/>
    /// painted on it, or the body's first layer if none is named.
    /// </summary>
    /// <returns>What to credit for the imagery now on screen.</returns>
    public static string Show(
        TileRidgeEngine engine,
        PlanetaryBody body,
        PlanetaryLayer? layer = null,
        HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(body);
        var chosen = layer ?? body.Default;

        engine.Body = body.AsMapBody();
        engine.SetTileSource(body.CreateSource(chosen, httpClient));

        // Nothing but the earth has any of these, and each one of them would keep asking an
        // earth service for tiles of a place that is not on the earth.
        engine.SetBuildingSource(null);
        engine.SetOverlaySource(null);
        engine.SetNightLightsSource(null);
        engine.BuildingTiles.Clear();
        engine.Roads.Enabled = false;
        engine.Water.Enabled = false;
        engine.Trees.Enabled = false;
        engine.Weather.Kind = Scene.WeatherKind.None;
        engine.DataLayers.Show(null);
        engine.SetTerrainEnabled(false);

        ScaleGlobeTo(engine.Globe, body);
        engine.Globe.CapColour = body.CapColour;
        engine.Globe.Enabled = true;

        return chosen.Attribution;
    }

    /// <summary>
    /// Moves the globe's resolution band to suit a body of this size, leaving the earth's own
    /// defaults meaning exactly what they always did.
    ///
    /// <para>The band is in <i>ground metres a pixel</i>, and the earth's 2,000 to 8,000 is
    /// really a statement about apparent size: a planet starts rolling up when it is a few
    /// thousand pixels across and is a full sphere when it fits the frame. Keep those numbers on
    /// the Moon and the body would be a quarter of the size before it curved at all; on
    /// Enceladus, a hundred and fiftieth. Scaling the band by the radius makes every world come
    /// round at the same point on the wheel.</para>
    /// </summary>
    public static void ScaleGlobeTo(GlobeOptions globe, PlanetaryBody body)
    {
        ArgumentNullException.ThrowIfNull(globe);
        ArgumentNullException.ThrowIfNull(body);
        var scale = body.RadiusMetres / Geo.MapBody.Earth.RadiusMetres;
        globe.StartResolution = 2000.0 * scale;
        globe.FullResolution = 8000.0 * scale;
    }
}
