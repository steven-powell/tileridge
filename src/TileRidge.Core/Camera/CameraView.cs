using Mapsui;
using TileRidge.Geo;

namespace TileRidge.Camera;

/// <summary>
/// Where the camera is, as a value rather than as the live object.
///
/// An application that draws its own things over the map - a floor plan, a camera's field of
/// view, a label it positions itself - has to know when the map moved and where it moved to.
/// Reading <see cref="MapCamera"/> gives it the first half; this gives it both, because it is
/// what <see cref="TileRidgeEngine.ViewChanged"/> hands over, and because being a value it can
/// be kept and compared without the camera changing underneath it.
/// </summary>
public readonly record struct CameraView(
    /// <summary>Centre of the view, in world Web Mercator.</summary>
    double CenterX, double CenterY,
    /// <summary>Map units per pixel. Smaller is closer in.</summary>
    double Resolution,
    /// <summary>Which way the camera faces, degrees clockwise from north.</summary>
    double BearingDegrees,
    /// <summary>Tilt from straight down, in degrees. Zero is a paper map.</summary>
    double PitchDegrees,
    /// <summary>The viewport, in pixels.</summary>
    double WidthPixels, double HeightPixels)
{
    /// <summary>The centre, as longitude and latitude.</summary>
    public (double Lon, double Lat) CentreLonLat => GeoJson.ToLonLat(CenterX, CenterY);

    /// <summary>The centre, as a point in world Mercator.</summary>
    public MPoint Centre => new(CenterX, CenterY);

    /// <summary>Metres on the ground to a pixel at the centre of the view.</summary>
    public double MetresPerPixel => Resolution / TileRidge.Terrain.MercatorElevation.UnitsPerMetre(CenterY);

    public static CameraView Of(MapCamera camera) => new(
        camera.CenterX, camera.CenterY, camera.Resolution,
        camera.Bearing, camera.Pitch, camera.Width, camera.Height);

    /// <summary>
    /// Whether two views differ by enough to be worth telling anyone about.
    ///
    /// An animation moves the camera by a fraction of a pixel on some frames, and a listener
    /// that redraws its own overlay on every one of those is doing work for nothing. The
    /// thresholds are in the units a caller would notice: a tenth of a pixel of pan, a thousandth
    /// of the scale, a hundredth of a degree.
    /// </summary>
    public bool DiffersFrom(in CameraView other)
        => Math.Abs(CenterX - other.CenterX) > Resolution * 0.1
        || Math.Abs(CenterY - other.CenterY) > Resolution * 0.1
        || Math.Abs(Resolution - other.Resolution) > other.Resolution * 1e-3
        || Math.Abs(BearingDegrees - other.BearingDegrees) > 0.01
        || Math.Abs(PitchDegrees - other.PitchDegrees) > 0.01
        || Math.Abs(WidthPixels - other.WidthPixels) > 0.5
        || Math.Abs(HeightPixels - other.HeightPixels) > 0.5;
}
