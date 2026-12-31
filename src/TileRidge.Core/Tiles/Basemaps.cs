using BruTile;
using BruTile.Predefined;
using BruTile.Web;

namespace TileRidge.Tiles;

/// <summary>
/// Ready-made raster sources that need no API key.
///
/// All of them are 256-pixel EPSG:3857 quadtrees with OSM row order, which is what the tile
/// selector assumes. Bing and HERE imagery are deliberately absent: both require a key.
/// </summary>
public static class Basemaps
{
    public const string DefaultUserAgent = "TileRidge/0.1 (+https://github.com/steven-powell/tileridge)";

    private const string EsriHost = "https://server.arcgisonline.com/ArcGIS/rest/services";

    private const string CanadaHost =
        "https://maps-cartes.services.geo.ca/server2_serveur2/rest/services/BaseMaps";
    private const string UsgsHost = "https://basemap.nationalmap.gov/arcgis/rest/services";

    /// <summary>
    /// Attribution for <see cref="CanadaBaseMap"/> and <see cref="CanadaBaseMapLabels"/>, taken
    /// verbatim from the services' own <c>copyrightText</c>.
    /// </summary>
    public const string CanadaBaseMapAttribution =
        "(c) His Majesty the King in Right of Canada, as represented by the Minister of " +
        "Natural Resources Canada";

    /// <summary>
    /// Attribution for <see cref="Sentinel2Cloudless"/>, taken verbatim from the layer's own
    /// WMTS abstract. The wording is required by the licence, so do not paraphrase it.
    /// </summary>
    public const string Sentinel2CloudlessAttribution =
        "EOxCloudless https://cloudless.eox.at by EOX IT Services GmbH " +
        "(Contains modified Copernicus Sentinel data 2016)";

    /// <summary>Attribution for <see cref="UsgsImagery"/>, from the service's own copyrightText.</summary>
    public const string UsgsImageryAttribution = "USDA, USGS The National Map: Orthoimagery";

    /// <summary>Attribution for <see cref="UsgsTopo"/>, from the service's own copyrightText.</summary>
    public const string UsgsTopoAttribution = "USGS The National Map";

    /// <summary>Attribution for <see cref="EsriWorldImagery"/>. Display it wherever the imagery is shown.</summary>
    public const string EsriWorldImageryAttribution =
        "Source: Esri, Vantor, Earthstar Geographics, and the GIS User Community";

    /// <summary>Attribution for <see cref="EsriWorldTransportation"/>. Display it wherever the roads are shown.</summary>
    public const string EsriWorldTransportationAttribution =
        "Esri, HERE, Garmin, (c) OpenStreetMap contributors";

    /// <summary>
    /// Esri World Imagery: aerial and satellite photography, keyless.
    ///
    /// Coverage is not uniform. Outside it the service returns a grey "Map data not yet available"
    /// JPEG with a 200 status, so the source is wrapped in a <see cref="PlaceholderTileFilter"/>
    /// that rejects it; the renderer then falls back to a coarser tile that does have imagery.
    /// </summary>
    /// <param name="rejectPlaceholders">
    /// Leave on. Turning it off lets the grey "no data" tile through as if it were imagery, which
    /// is only useful for proving that the filter is doing something.
    /// </param>
    public static ITileByteSource EsriWorldImagery(
        string userAgent = DefaultUserAgent, HttpClient? httpClient = null, int maxZoomLevel = 21,
        bool rejectPlaceholders = true)
    {
        var schema = new GlobalSphericalMercator("jpg", YAxis.OSM, 0, maxZoomLevel, "EsriWorldImagery");
        var source = new HttpTileSource(schema,
            $"{EsriHost}/World_Imagery/MapServer/tile/{{z}}/{{y}}/{{x}}",
            name: "Esri World Imagery");
        var bytes = new BruTileByteSource(source, httpClient, userAgent);
        return rejectPlaceholders
            ? new PlaceholderTileFilter(bytes, PlaceholderTileFilter.EsriNoDataJpeg)
            : bytes;
    }

    /// <summary>
    /// Esri World Transportation: roads, rail and their labels on a transparent background,
    /// meant to be drawn over imagery. PNG32 with real alpha — about 85% of a typical tile is
    /// fully clear — so it composites without hiding the basemap.
    ///
    /// The service stops at level 19: past that it returns fully transparent tiles rather than
    /// finer ones, so the schema caps there and deeper views stretch the level-19 roads instead
    /// of losing them.
    /// </summary>
    public static ITileByteSource EsriWorldTransportation(
        string userAgent = DefaultUserAgent, HttpClient? httpClient = null, int maxZoomLevel = 19)
    {
        var schema = new GlobalSphericalMercator("png", YAxis.OSM, 0, maxZoomLevel, "EsriWorldTransportation");
        var source = new HttpTileSource(schema,
            $"{EsriHost}/Reference/World_Transportation/MapServer/tile/{{z}}/{{y}}/{{x}}",
            name: "Esri World Transportation");
        return new BruTileByteSource(source, httpClient, userAgent);
    }

    /// <summary>
    /// Esri World Boundaries and Places: place names and administrative boundaries, transparent.
    /// Pairs with <see cref="EsriWorldTransportation"/> when labels are wanted as well as roads.
    /// Also stops at level 19.
    /// </summary>
    public static ITileByteSource EsriWorldBoundariesAndPlaces(
        string userAgent = DefaultUserAgent, HttpClient? httpClient = null, int maxZoomLevel = 19)
    {
        var schema = new GlobalSphericalMercator("png", YAxis.OSM, 0, maxZoomLevel, "EsriWorldBoundariesAndPlaces");
        var source = new HttpTileSource(schema,
            $"{EsriHost}/Reference/World_Boundaries_and_Places/MapServer/tile/{{z}}/{{y}}/{{x}}",
            name: "Esri World Boundaries and Places");
        return new BruTileByteSource(source, httpClient, userAgent);
    }

    /// <summary>
    /// Sentinel-2 cloudless 2016 by EOX: global, keyless aerial imagery, free of charge and free
    /// of a non-commercial restriction.
    ///
    /// EOX publishes a layer per year. Only this one — the unyeared <c>s2cloudless_3857</c>,
    /// titled "Sentinel-2 cloudless layer for 2016" — is CC BY 4.0; every layer from 2018 on
    /// declares CC BY-NC-SA 4.0 and may not be used commercially. Both facts come from the
    /// service's own WMTS capabilities, not from documentation about it.
    ///
    /// It is a cloud-free mosaic of 10 m Sentinel-2 data, so it stops being sharper somewhere
    /// around level 14 and the deeper levels are upsampled. Against Esri's aerial it is visibly
    /// softer; what it is not is licence-encumbered.
    ///
    /// Show <see cref="Sentinel2CloudlessAttribution"/> wherever it is drawn.
    /// </summary>
    public static ITileByteSource Sentinel2Cloudless(
        string userAgent = DefaultUserAgent, HttpClient? httpClient = null, int maxZoomLevel = 18)
    {
        var schema = new GlobalSphericalMercator("jpg", YAxis.OSM, 0, maxZoomLevel, "s2cloudless");
        var source = new HttpTileSource(schema,
            "https://tiles.maps.eox.at/wmts/1.0.0/s2cloudless_3857/default/g/{z}/{y}/{x}.jpg",
            name: "Sentinel-2 cloudless 2016 (EOX)");
        return new BruTileByteSource(source, httpClient, userAgent);
    }

    /// <summary>
    /// Attribution for <see cref="NasaBlackMarble"/>, in the words NASA itself asks for.
    /// </summary>
    public const string NasaBlackMarbleAttribution =
        "We acknowledge the use of imagery provided by services from NASA's Global Imagery "
        + "Browse Services (GIBS), part of NASA's Earth Science Data and Information System (ESDIS).";

    /// <summary>
    /// NASA's Black Marble: the earth's artificial light at night, measured by the VIIRS
    /// day/night band aboard Suomi NPP. Cities, roads, gas flares and fishing fleets.
    ///
    /// Give it to <see cref="TileRidgeEngine.SetNightLightsSource"/>, which draws it only where
    /// the sun has set. It is imagery of light rather than of ground, so it is additive: the
    /// black of the open ocean is the real absence of light, not a transparent hole.
    ///
    /// Two limits. It stops at level 8, about 600 m a pixel, which is coarse for a city and
    /// ample for a planet - the layer exists to show where the cities are from space, and a
    /// deeper zoom simply resamples it. And it is a composite of a particular night in 2016
    /// rather than tonight: a settlement built since then is dark, and the date is fixed in the
    /// path for that reason.
    ///
    /// Free and open, like everything NASA publishes. Show
    /// <see cref="NasaBlackMarbleAttribution"/> wherever it is drawn.
    /// </summary>
    public static ITileByteSource NasaBlackMarble(
        string userAgent = DefaultUserAgent, HttpClient? httpClient = null)
    {
        var schema = new GlobalSphericalMercator("png", YAxis.OSM, 0, 8, "blackmarble");
        // GIBS orders its path {z}/{y}/{x}, row before column, which is the WMTS convention and
        // the reverse of the slippy-map one most of these services use.
        var source = new HttpTileSource(schema,
            "https://gibs.earthdata.nasa.gov/wmts/epsg3857/best/VIIRS_Black_Marble/default/"
            + "2016-01-01/GoogleMapsCompatible_Level8/{z}/{y}/{x}.png",
            name: "VIIRS Black Marble (NASA GIBS)");
        return new BruTileByteSource(source, httpClient, userAgent);
    }

    /// <summary>
    /// The Canada Base Map - Transportation, from Natural Resources Canada: roads, hydrography and
    /// terrain colouring for Canada, under the Open Government Licence - Canada.
    ///
    /// Canada's better-known basemap services are published in EPSG:3978, Canada Atlas Lambert,
    /// whose WMTS offers one tile matrix set and no Web Mercator — unusable here, and unusable
    /// quietly, because requesting it as a Mercator tile returns HTTP 200 and a fully transparent
    /// image. This is the sibling service published in EPSG:3857: verified to be a 256-pixel
    /// quadtree with the standard origin and top resolution, which is exactly what the tile
    /// selector expects.
    ///
    /// Two limits are worth knowing. It stops at level 15 — about 4.8 m per pixel at the equator,
    /// so a street-level view stretches level 15 rather than getting sharper.
    ///
    /// And it is Canadian cartography, which does not mean a hard border. The coarse levels cover
    /// the world: over Mount Rainier, in Washington State, it serves real cartography to level 11
    /// and answers 404 from level 12, while inside Canada it goes to 15. So the depth you get
    /// varies by place, and the schema's declared range cannot express that. A 404 is the good
    /// kind of failure, since the renderer treats it as permanent and falls back to a coarser
    /// tile rather than drawing a hole — but it still costs one request per absent tile.
    ///
    /// Labels are a separate layer: see <see cref="CanadaBaseMapLabels"/>.
    /// </summary>
    public static ITileByteSource CanadaBaseMap(
        string userAgent = DefaultUserAgent, HttpClient? httpClient = null, int maxZoomLevel = 15)
    {
        var schema = new GlobalSphericalMercator("jpg", YAxis.OSM, 0, maxZoomLevel, "CanadaBaseMap");
        var source = new HttpTileSource(schema,
            $"{CanadaHost}/CBMT_CBCT_GEOM_3857/MapServer/tile/{{z}}/{{y}}/{{x}}",
            name: "Canada Base Map - Transportation");
        return new BruTileByteSource(source, httpClient, userAgent);
    }

    /// <summary>
    /// Place names and road numbers for <see cref="CanadaBaseMap"/>, on a transparent background.
    ///
    /// NRCan ships the geometry and the lettering as separate services, which suits this renderer:
    /// the labels go in the overlay slot over the geometry. They share one quadtree, so tile
    /// selection is identical for both. English labels; <paramref name="french"/> switches to the
    /// French service.
    /// </summary>
    public static ITileByteSource CanadaBaseMapLabels(
        string userAgent = DefaultUserAgent, HttpClient? httpClient = null, int maxZoomLevel = 15,
        bool french = false)
    {
        var service = french ? "CBCT_TXT_3857" : "CBMT_TXT_3857";
        var schema = new GlobalSphericalMercator("png", YAxis.OSM, 0, maxZoomLevel, service);
        var source = new HttpTileSource(schema,
            $"{CanadaHost}/{service}/MapServer/tile/{{z}}/{{y}}/{{x}}",
            name: french ? "Canada Base Map labels (French)" : "Canada Base Map labels");
        return new BruTileByteSource(source, httpClient, userAgent);
    }

    /// <summary>
    /// USGS imagery for the United States: a work of the US federal government, so in the public
    /// domain, keyless and free of attribution requirements — though
    /// <see cref="UsgsImageryAttribution"/> is good manners.
    ///
    /// How it fails outside the United States depends on where you are, which is why the
    /// placeholder filter is needed as well as the 404 handling. Measured:
    ///
    /// <list type="bullet">
    /// <item>The coarse levels carry real world imagery everywhere — Amsterdam and Ottawa both
    /// answer 200 with about 16 KB at levels 5 and 8.</item>
    /// <item>Over Canada it answers HTTP 200 with a byte-identical pure white JPEG (2,419 bytes)
    /// to level 12, which would otherwise be cached and drawn as white over the whole country,
    /// so it is rejected by hash.</item>
    /// <item>Over Europe there is no white stage: Amsterdam answers 404 from level 10.</item>
    /// </list>
    ///
    /// A 404 needs no filter — the loader treats it as permanent and falls back to a coarser
    /// tile. Coverage stops at level 16 despite the service advertising 23.
    /// </summary>
    /// <param name="rejectPlaceholders">
    /// Leave on. Off, the blank tiles are drawn as if they were imagery.
    /// </param>
    public static ITileByteSource UsgsImagery(
        string userAgent = DefaultUserAgent, HttpClient? httpClient = null, int maxZoomLevel = 16,
        bool rejectPlaceholders = true)
    {
        var schema = new GlobalSphericalMercator("jpg", YAxis.OSM, 0, maxZoomLevel, "USGSImageryOnly");
        var source = new HttpTileSource(schema,
            $"{UsgsHost}/USGSImageryOnly/MapServer/tile/{{z}}/{{y}}/{{x}}",
            name: "USGS Imagery");
        var bytes = new BruTileByteSource(source, httpClient, userAgent);
        return rejectPlaceholders
            ? new PlaceholderTileFilter(bytes, PlaceholderTileFilter.UsgsNoDataJpeg)
            : bytes;
    }

    /// <summary>
    /// The USGS topographic basemap: public domain, keyless, and a free stand-in for Esri's
    /// topographic layer.
    ///
    /// Unlike <see cref="UsgsImagery"/> it is not blank outside the United States. Measured over
    /// Ottawa, Yellowknife and Vancouver it draws real cartography to level 12 and answers 404
    /// from level 13, so it needs no placeholder filter — a 404 already falls back to a coarser
    /// tile. United States coverage runs to level 16.
    /// </summary>
    public static ITileByteSource UsgsTopo(
        string userAgent = DefaultUserAgent, HttpClient? httpClient = null, int maxZoomLevel = 16)
    {
        var schema = new GlobalSphericalMercator("jpg", YAxis.OSM, 0, maxZoomLevel, "USGSTopo");
        var source = new HttpTileSource(schema,
            $"{UsgsHost}/USGSTopo/MapServer/tile/{{z}}/{{y}}/{{x}}",
            name: "USGS Topographic");
        return new BruTileByteSource(source, httpClient, userAgent);
    }
}

