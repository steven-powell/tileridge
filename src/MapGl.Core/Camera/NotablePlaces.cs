using Mapsui;

namespace MapGl.Camera;

/// <summary>Somewhere worth pointing the camera, with a sensible zoom for it.</summary>
public readonly record struct Place(string Name, double Longitude, double Latitude, double Resolution)
{
    /// <summary>Centre in EPSG:3857, which is what the camera uses.</summary>
    public (double X, double Y) Center => (
        Longitude / 180.0 * 20037508.342789244,
        Math.Log(Math.Tan((90 + Latitude) * Math.PI / 360.0)) * 20037508.342789244 / Math.PI);
}

/// <summary>
/// A short list of places that show the renderer off, shared by every sample so they agree.
///
/// Each coordinate was checked against the elevation dataset rather than taken on trust: the
/// height read at the point is within a few percent of the published figure, which is the kind
/// of mistake a transposed digit would make obvious.
/// </summary>
public static class NotablePlaces
{
    public static readonly Place[] Canada =
    [
        // Moraine Lake, Banff — reads 1920 m against 1885 m published.
        new("Moraine Lake", -116.1860, 51.3217, 12),
        // Peyto Lake, Banff — 1882 m against 1860 m.
        new("Peyto Lake", -116.5167, 51.7167, 12),
        // Mount Robson, the highest in the Canadian Rockies — 3743 m against 3954 m, the
        // difference being level-12 smoothing across a sharp summit.
        new("Mount Robson", -119.1561, 53.1069, 24),
        // Mount Logan, the highest in Canada — 5943 m against 5959 m.
        new("Mount Logan", -140.4055, 60.5672, 40),
        // Gros Morne, Newfoundland — 687 m against 806 m, again a smoothed summit.
        new("Gros Morne", -57.7600, 49.5950, 20),
        // Niagara Falls — 157 m against 170 m. Flat, but everyone knows it.
        new("Niagara Falls", -79.0750, 43.0779, 2),
    ];

    public static readonly Place[] Elsewhere =
    [
        new("Rainier", -121.7603, 46.8523, 24),
        new("Alps", 7.4200, 45.9800, 40),
        new("Grand Canyon", -112.1000, 36.1000, 30),
        new("New York", -73.9855, 40.7580, 2),
        new("Amsterdam", 4.9041, 52.3676, 19.1),
        // The centre of the baked district, at a resolution that shows the 3D buildings with the
        // traffic still large enough to see: about 0.49 m per pixel once Mercator's stretch at
        // this latitude is taken into account.
        new("Amsterdam 3D", 4.8965, 52.36825, 0.8),
    ];

    /// <summary>Everything, the Canadian places first.</summary>
    public static IEnumerable<Place> All => Canada.Concat(Elsewhere);
}
