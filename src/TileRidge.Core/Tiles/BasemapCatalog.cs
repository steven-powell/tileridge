using TileRidge.Interop;

namespace TileRidge.Tiles;

/// <summary>
/// One basemap a host can offer: how to build it, what to say about it, and how brightly to
/// shade the ground under it.
/// </summary>
/// <param name="Key">
/// The short name a command line or a query string uses. Stable: it goes in launchers and in
/// saved commands, so renaming one breaks somebody's script.
/// </param>
/// <param name="Label">What a human picks from a list.</param>
/// <param name="Make">Builds the source, given the user agent to identify the caller with.</param>
/// <param name="Attribution">Must be shown wherever this draws.</param>
/// <param name="Shade">
/// Hillshade strength that suits this basemap, 0 to 1. Aerial photography already carries the
/// sun's own shadows, so shading it again double-darkens every slope; the flat-coloured
/// basemaps carry no lighting at all and gain the most.
/// </param>
/// <param name="MakeOverlay">Roads and labels to draw over it, where a suitable service exists.</param>
/// <param name="OverlayAttribution">Attribution for that overlay, if it differs.</param>
/// <param name="OverlayIsFree">
/// Whether the overlay carries the same free licence as the basemap. False means the only
/// lettering available for it comes under someone's terms of use — which is also why it decides
/// whether the overlay may be cached: a free basemap can carry an overlay that may not be.
/// </param>
/// <param name="DiskCacheAllowed">
/// Whether tiles from this basemap may be kept on disk between runs. False for the Esri
/// services, whose terms of use reserve caching: see the licence table in the README. Every copy
/// of the list got this right; it is here so that there is one place to get it right.
///
/// This governs the basemap alone. A free basemap whose only available lettering is Esri's —
/// Sentinel-2 and USGS Imagery both — may be cached while its overlay may not, so the overlay
/// goes by <see cref="BasemapChoice.OverlayIsFree"/> instead.
/// </param>
/// <param name="CacheExpiry">How long a cached tile stays fresh, where caching is allowed.</param>
public readonly record struct BasemapChoice(
    string Key,
    string Label,
    Func<string, ITileByteSource> Make,
    string Attribution,
    double Shade,
    Func<string, ITileByteSource>? MakeOverlay,
    string OverlayAttribution,
    bool OverlayIsFree,
    bool DiskCacheAllowed,
    TimeSpan? CacheExpiry);

/// <summary>
/// The basemaps every host offers, in one place.
///
/// This list used to be written out separately in the Avalonia panel, the WPF window, both web
/// heads and the video renderer. Five copies of the same table drift, and had: the two web heads
/// offered five of the seven basemaps, and the video renderer offered five different ones under
/// its own set of names. The shading strength travels with the basemap and the renderer's copy
/// carried none of it, so every video came out with no relief shading at all whatever it was
/// drawing.
///
/// Each host still decides how to wrap a source — the desktop panels reuse one disk cache per
/// source so the counters keep counting, a browser has no disk to cache to — but what the
/// choices are, what they are called, what must be credited and how hard to shade them is
/// settled here.
/// </summary>
public static class BasemapCatalog
{
    /// <summary>Free sources first, and the default first of all.</summary>
    public static IReadOnlyList<BasemapChoice> All { get; } = new BasemapChoice[]
    {
        new("sentinel", "Sentinel-2 aerial · world · free",
            ua => Basemaps.Sentinel2Cloudless(ua),
            Basemaps.Sentinel2CloudlessAttribution, 0.0,
            ua => Basemaps.EsriWorldTransportation(ua),
            Basemaps.EsriWorldTransportationAttribution, false,
            DiskCacheAllowed: true, CacheExpiry: null),

        new("osm", "OpenStreetMap · world · free",
            ua => MapsuiInterop.OpenStreetMapSource(ua),
            "(c) OpenStreetMap contributors", 0.7,
            null, "", false,
            DiskCacheAllowed: true, CacheExpiry: TimeSpan.FromDays(30)),

        // NRCan ships Canadian lettering as a separate service on the same quadtree, which is
        // exactly what the overlay slot wants, and under the same open licence.
        new("canada", "Canada NRCan · Canada · free",
            ua => Basemaps.CanadaBaseMap(ua),
            Basemaps.CanadaBaseMapAttribution, 0.5,
            ua => Basemaps.CanadaBaseMapLabels(ua),
            Basemaps.CanadaBaseMapAttribution, true,
            DiskCacheAllowed: true, CacheExpiry: TimeSpan.FromDays(30)),

        new("topo", "USGS Topo · US, z12 world · free",
            ua => Basemaps.UsgsTopo(ua),
            Basemaps.UsgsTopoAttribution, 0.6,
            null, "", false,
            DiskCacheAllowed: true, CacheExpiry: null),

        new("usgs", "USGS Imagery · US only · free",
            ua => Basemaps.UsgsImagery(ua),
            Basemaps.UsgsImageryAttribution, 0.0,
            ua => Basemaps.EsriWorldTransportation(ua),
            Basemaps.EsriWorldTransportationAttribution, false,
            DiskCacheAllowed: true, CacheExpiry: null),

        // Esri stays selectable, but nothing reaches it unless you pick it, and nothing it
        // serves is written to disk.
        new("esri", "Esri aerial · world · Esri terms",
            ua => Basemaps.EsriWorldImagery(ua),
            Basemaps.EsriWorldImageryAttribution, 0.0,
            ua => Basemaps.EsriWorldTransportation(ua),
            Basemaps.EsriWorldTransportationAttribution, false,
            DiskCacheAllowed: false, CacheExpiry: null),

        new("esri-topo", "Esri topo · world · Esri terms",
            ua => BruTile.Predefined.KnownTileSources
                    .Create(BruTile.Predefined.KnownTileSource.EsriWorldTopo)
                    .ToByteSource(userAgent: ua),
            "Esri, and the GIS User Community", 0.6,
            null, "", false,
            DiskCacheAllowed: false, CacheExpiry: null),
    };

    /// <summary>The names a command line may use, for an error message that lists them.</summary>
    public static string Keys => string.Join(", ", All.Select(c => c.Key));

    /// <summary>Finds a basemap by its key, case ignored.</summary>
    public static BasemapChoice? Find(string key)
    {
        foreach (var choice in All)
            if (string.Equals(choice.Key, key, StringComparison.OrdinalIgnoreCase))
                return choice;
        return null;
    }
}
