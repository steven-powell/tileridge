using Mapsui;
using TileRidge.Camera;
using TileRidge.Scene;
using TileRidge.Terrain;

namespace TileRidge.Geo;

/// <summary>
/// Turns the view a window is showing into a leg of a tour file.
///
/// Composing a flight by typing coordinates is the slow way round. A window already has a camera
/// pointed at something, and the thing that is hard to write down — a bearing of 213 degrees at
/// 1.6 metres a pixel over a particular corner of a city — is exactly what it already knows. So
/// the window writes the leg and the renderer reads it.
///
/// The leg is a Point, which the renderer flies as a hold: the camera stays where it was put and
/// turns if it is given a spin. A line between two recorded views is the other thing somebody
/// will want, and two Points are the honest way to record the ends of it.
///
/// The property names here are the ones the renderer parses, and a test flies a recorded leg to
/// check that what comes back is the camera that was recorded.
/// </summary>
public static class TourRecorder
{
    /// <summary>What the renderer calls each thing a leg can say. Written here, parsed there.</summary>
    public const string TitleKey = "title";
    public const string SecondsKey = "seconds";
    public const string PitchKey = "pitch";
    public const string BearingKey = "bearing";
    public const string ScaleKey = "metresPerPixel";
    public const string SpinKey = "spin";

    /// <summary>
    /// Records a camera as a leg that holds the view it is showing.
    /// </summary>
    /// <param name="id">A name for the leg, which becomes the feature's id.</param>
    /// <param name="camera">The camera to record.</param>
    /// <param name="seconds">How long the leg should last.</param>
    /// <param name="title">Words to letter across the frame, or null for none.</param>
    /// <param name="spinDegreesPerSecond">Turn on the spot while holding, or zero for still.</param>
    public static MapShape Leg(
        string id, MapCamera camera, double seconds = 6,
        string? title = null, double spinDegreesPerSecond = 0)
    {
        ArgumentNullException.ThrowIfNull(camera);

        // Metres rather than the Mercator units the camera holds: the two differ by
        // 1/cos(latitude), so a scale recorded over Oslo would frame Nairobi twice as close.
        var metresPerPixel = camera.Resolution / MercatorElevation.UnitsPerMetre(camera.CenterY);

        var properties = new Dictionary<string, object?>
        {
            ["name"] = id,
            [SecondsKey] = Round(seconds, 2),
            [PitchKey] = Round(camera.Pitch, 1),
            [BearingKey] = Round(((camera.Bearing % 360) + 360) % 360, 1),
            [ScaleKey] = Round(metresPerPixel, 4),
        };
        if (!string.IsNullOrWhiteSpace(title)) properties[TitleKey] = title;
        if (spinDegreesPerSecond != 0) properties[SpinKey] = Round(spinDegreesPerSecond, 2);

        return new MapShape
        {
            Id = id,
            Kind = ShapeKind.Point,
            Points = [new MPoint(camera.CenterX, camera.CenterY)],
            Properties = properties,
        };
    }

    /// <summary>
    /// Rounded, because a recorded file is meant to be opened and edited by hand and seventeen
    /// significant figures of bearing is noise.
    /// </summary>
    private static double Round(double value, int places) => Math.Round(value, places);
}
