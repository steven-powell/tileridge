using TileRidge.Camera;
using TileRidge.Geo;

namespace TileRidge.Planets;

/// <summary>
/// Which way a body is facing, as an astronomy program already knows it.
///
/// <para>Deliberately an <b>input</b> rather than something this library works out. The IAU
/// rotation elements are published per body and change with every report; an ephemeris that gets
/// them slightly wrong is a planetarium showing the wrong face of Mars, and two programs each
/// computing them separately is two chances to disagree silently. Whatever already knows where
/// the planets are knows this too - pass it in.</para>
///
/// <para>The three numbers are the standard ones from a planetary ephemeris, and they are enough:
/// where the observer is over the body, and which way its north pole points on the sky.</para>
/// </summary>
/// <param name="SubObserverLongitude">
/// The longitude facing the observer, east-positive, in degrees. For an earth-based view this is
/// the sub-Earth longitude.
/// </param>
/// <param name="SubObserverLatitude">The latitude facing the observer, in degrees.</param>
/// <param name="PolePositionAngle">
/// How far the body's north pole is rotated from "up" on the screen, in degrees, measured the way
/// a position angle is - anticlockwise from north. Zero leaves the pole at the top of the frame.
/// </param>
public readonly record struct BodyOrientation(
    double SubObserverLongitude,
    double SubObserverLatitude,
    double PolePositionAngle = 0)
{
    /// <summary>The pole straight up and the prime meridian facing you, which is a fine default.</summary>
    public static readonly BodyOrientation Front = new(0, 0, 0);
}

/// <summary>Turning a body to face the observer, and framing it.</summary>
public static class BodyView
{
    /// <summary>
    /// Points the camera at the face of the body an observer would see.
    ///
    /// <para>On a globe the view centre <i>is</i> the point facing the camera, which is what makes
    /// this three assignments rather than a rotation: the sub-observer longitude and latitude are
    /// the centre, and the position angle is the bearing.</para>
    ///
    /// <para><b>The bearing is negated, and that is not a slip.</b> <see cref="MapCamera.Bearing"/>
    /// rotates the <i>map</i> clockwise, which turns the <i>view</i> anticlockwise - bearing 90
    /// faces west. A position angle is measured anticlockwise from north on the sky, so the two
    /// run opposite ways and one of them has to be turned round.</para>
    /// </summary>
    public static void Face(TileRidgeEngine engine, BodyOrientation orientation)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var centre = GeoJson.ToMercator(
            Wrap(orientation.SubObserverLongitude),
            Math.Clamp(orientation.SubObserverLatitude, -85.0, 85.0));
        engine.Camera.CenterX = centre.X;
        engine.Camera.CenterY = centre.Y;
        engine.Camera.Bearing = -orientation.PolePositionAngle;
    }

    /// <summary>
    /// Sets the resolution so the body fills <paramref name="fraction"/> of the shorter side of
    /// the frame, and leaves the camera where it is pointing.
    ///
    /// <para>No search and nothing to settle: the sphere's radius in map units is
    /// <see cref="MapCamera.GlobeRadiusUnits"/> and the camera's resolution is map units a pixel,
    /// so the one follows from the other. Use <see cref="MapCamera.GlobeRadiusUnits"/> rather
    /// than the earth's radius, or every body but the earth comes out the wrong size.</para>
    /// </summary>
    public static void Fit(TileRidgeEngine engine, double fraction = 0.8)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var camera = engine.Camera;
        var frame = Math.Min(camera.Width, camera.Height);
        if (frame <= 2) return;
        var wanted = frame * Math.Clamp(fraction, 0.05, 1.0) * 0.5;
        camera.Resolution = camera.GlobeRadiusUnits / wanted;
    }

    /// <summary>
    /// How wide the body would be on screen, in pixels, at the camera's current resolution.
    /// A planetarium uses this to decide whether a moon is worth drawing as a sphere at all.
    /// </summary>
    public static double ApparentDiameterPixels(TileRidgeEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var camera = engine.Camera;
        return camera.Resolution <= 0 ? 0 : 2 * camera.GlobeRadiusUnits / camera.Resolution;
    }

    private static double Wrap(double longitude)
    {
        // An ephemeris may hand back 0..360 or -180..180, and both are ordinary. Accept either
        // rather than make the caller remember which this one wanted.
        var wrapped = (longitude + 180.0) % 360.0;
        if (wrapped < 0) wrapped += 360.0;
        return wrapped - 180.0;
    }
}
