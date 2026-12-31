using TileRidge.Geo;
using TileRidge.Tiles;

namespace TileRidge.Planets;

/// <summary>Where a body's imagery comes from, and what it looks like when it gets here.</summary>
/// <param name="Label">What to call this view of the body, for a picker.</param>
/// <param name="Layer">The service's own name for the product.</param>
/// <param name="Extension">The image format the service serves this layer as; a guess here is a 404.</param>
/// <param name="MaxLevel">
/// The deepest level the service publishes, read from that layer's WMTS capabilities. Trek
/// answers 200 with a blank tile outside a layer's grid, so a level guessed too deep shows up as
/// black ground rather than as an error.
/// </param>
/// <param name="Attribution">Who to credit. Always shown; these services are free, not unowned.</param>
public sealed record PlanetaryLayer(
    string Label,
    string Layer,
    string Extension,
    int MaxLevel,
    string Attribution);

/// <summary>
/// A world with imagery: how big it is, what it is called, and which mosaics are published for it.
///
/// <para>Radii are IAU mean radii in metres. Spheres throughout, like Web Mercator's earth: the
/// flattening of these bodies is far below what any of these global mosaics resolves.</para>
/// </summary>
/// <param name="Name">The body's name.</param>
/// <param name="TrekName">What NASA's Solar System Treks calls it in a URL.</param>
/// <param name="RadiusMetres">IAU mean radius.</param>
/// <param name="RotationHours">
/// Sidereal rotation period, for a demo that wants the body to turn at the right rate. Negative
/// where the body turns the other way, as Venus does.
/// </param>
/// <param name="CapColour">
/// What to paint over the holes Web Mercator leaves at the poles, as red, green and blue in
/// 0..1. See <see cref="TileRidge.Camera.GlobeOptions.CapColour"/>: the holes are the same 0.19%
/// of the sphere they are on the earth, and this is the colour of what is actually there - ice
/// on Mars, grey regolith on the Moon, cloud on Venus.
/// </param>
/// <param name="Layers">Published mosaics, best first.</param>
public sealed record PlanetaryBody(
    string Name,
    string TrekName,
    double RadiusMetres,
    double RotationHours,
    (float R, float G, float B) CapColour,
    IReadOnlyList<PlanetaryLayer> Layers)
{
    /// <summary>This body as the engine's <see cref="MapBody"/>.</summary>
    public MapBody AsMapBody() => new(Name, RadiusMetres);

    /// <summary>
    /// A tile source for one of this body's layers, already reprojected into the engine's own
    /// Mercator pyramid. Hand the result straight to <c>engine.SetBasemap</c>.
    /// </summary>
    public ITileByteSource CreateSource(PlanetaryLayer layer, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        var trek = new TrekTileSource(TrekName, layer.Layer, layer.Extension, layer.MaxLevel, httpClient);
        return new EquirectangularSource(
            trek,
            $"{Name} - {layer.Label}",
            sourceMaxLevel: layer.MaxLevel,
            maxLevel: EquirectangularSource.MercatorLevelFor(layer.MaxLevel));
    }

    /// <summary>The first layer, which is the one a picker should start on.</summary>
    public PlanetaryLayer Default => Layers[0];

    public override string ToString() => Name;
}

/// <summary>
/// The worlds TileRidge knows about, with the layers that were verified to serve tiles.
///
/// <para>Every layer name, image format and maximum level here was read from that layer's own
/// WMTS capabilities rather than assumed, because all three fail silently: a wrong name or format
/// gives a 404 the loader records as a permanently absent tile, and a level past the end gives a
/// blank tile with a 200 beside it.</para>
///
/// <para>Jupiter, Saturn, Uranus and Neptune are absent because there is nothing to put here:
/// they have no surface to map and no tile service publishes them. That is not a gap in a
/// planetarium, though - a gas giant is a single cloud-top picture, which is exactly the shape
/// <see cref="BodyTexture"/> hands back, so one can be drawn from any equirectangular image
/// without a catalogue entry at all.</para>
///
/// <para>Callisto, Triton and Pluto have no Trek service; Europa and Ganymede do, and are here.</para>
/// </summary>
public static class PlanetaryBodies
{
    private const string Nasa = "NASA Solar System Treks";
    private const string Usgs = "NASA/USGS Astrogeology, via NASA Solar System Treks";

    public static readonly PlanetaryBody Moon = new(
        "Moon", "Moon", 1_737_400, 655.72, (0.55f, 0.55f, 0.57f),
        [
            new("LRO Wide Angle Camera", "LRO_WAC_Mosaic_Global_303ppd_v02", "jpg", 8, $"LRO WAC mosaic - {Usgs}"),
            new("LOLA relief", "LRO_LOLA_DEM_Global_128ppd_v04", "png", 5, $"LOLA elevation - {Usgs}"),
        ]);

    public static readonly PlanetaryBody Mars = new(
        "Mars", "Mars", 3_389_500, 24.6229, (0.93f, 0.93f, 0.95f),
        [
            new("Viking colour mosaic", "Mars_Viking_MDIM21_ClrMosaic_global_232m", "jpg", 7, $"Viking MDIM 2.1 - {Usgs}"),
            new("MOLA coloured relief", "Mars_MGS_MOLA_ClrShade_merge_global_463m", "jpg", 7, $"MGS MOLA - {Usgs}"),
        ]);

    public static readonly PlanetaryBody Mercury = new(
        "Mercury", "Mercury", 2_439_700, 1407.6, (0.52f, 0.51f, 0.50f),
        [
            new("MESSENGER basemap", "Mercury_MESSENGER_MDIS_Basemap_BDR_Mosaic_Global_166m", "jpg", 7, $"MESSENGER MDIS - {Usgs}"),
        ]);

    public static readonly PlanetaryBody Venus = new(
        "Venus", "Venus", 6_051_800, -5832.5, (0.78f, 0.72f, 0.56f),
        [
            new("Magellan radar", "Venus_Magellan_LeftLook_mosaic_global_75m", "png", 10, $"Magellan SAR - {Usgs}"),
        ]);

    public static readonly PlanetaryBody Io = new(
        "Io", "Io", 1_821_600, 42.46, (0.85f, 0.78f, 0.45f),
        [
            new("Galileo colour mosaic", "Io_Galileo_SSI_Global_Mosaic_ClrMerge_1km", "png", 4, $"Galileo SSI - {Usgs}"),
        ]);

    public static readonly PlanetaryBody Europa = new(
        "Europa", "Europa", 1_560_800, 85.228, (0.88f, 0.86f, 0.82f),
        [
            new("Voyager/Galileo mosaic", "Europa_Voyager_GalileoSSI_global_mosaic_500m", "png", 5, $"Voyager and Galileo SSI - {Usgs}"),
        ]);

    public static readonly PlanetaryBody Ganymede = new(
        "Ganymede", "Ganymede", 2_631_200, 171.71, (0.72f, 0.70f, 0.68f),
        [
            new("Voyager/Galileo colour", "Ganymede_Voyager_GalileoSSI_Global_ClrMosaic_1435m", "png", 4, $"Voyager and Galileo SSI - {Usgs}"),
        ]);

    public static readonly PlanetaryBody Titan = new(
        "Titan", "Titan", 2_574_730, 382.68, (0.80f, 0.66f, 0.40f),
        [
            new("Cassini colour ratio", "Titan_global_32ppd_ColorRatio_v2", "png", 4, $"Cassini ISS - {Usgs}"),
        ]);

    public static readonly PlanetaryBody Enceladus = new(
        "Enceladus", "Enceladus", 252_100, 32.885, (0.92f, 0.94f, 0.96f),
        [
            new("Cassini mosaic", "Enceladus_Cassini_mosaic_global_110m", "png", 5, $"Cassini ISS - {Usgs}"),
        ]);

    public static readonly PlanetaryBody Ceres = new(
        "Ceres", "Ceres", 469_730, 9.074, (0.42f, 0.41f, 0.40f),
        [
            new("Dawn coloured relief", "Ceres_Dawn_FC_HAMO_ClrShade_DLR_Global_60ppd_Oct2016", "jpg", 5, $"Dawn Framing Camera - {Nasa}"),
        ]);

    public static readonly PlanetaryBody Vesta = new(
        "Vesta", "Vesta", 262_700, 5.342, (0.52f, 0.50f, 0.47f),
        [
            new("Dawn mosaic", "Vesta_Dawn_FC_HAMO_Mosaic_Global_74ppd", "jpg", 6, $"Dawn Framing Camera - {Nasa}"),
        ]);

    public static readonly PlanetaryBody Phobos = new(
        "Phobos", "Phobos", 11_100, 7.653, (0.40f, 0.38f, 0.36f),
        [
            new("Viking mosaic", "Phobos_Viking_Mosaic_40ppd_DLRcontrol", "jpg", 5, $"Viking - {Usgs}"),
        ]);

    /// <summary>Everything, roughly outward from the sun and then by size.</summary>
    public static readonly IReadOnlyList<PlanetaryBody> All =
        [Mercury, Venus, Moon, Mars, Phobos, Vesta, Ceres, Io, Europa, Ganymede, Titan, Enceladus];

    /// <summary>Finds a body by name, ignoring case. Null if there is none.</summary>
    public static PlanetaryBody? Find(string name)
        => All.FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase));
}
