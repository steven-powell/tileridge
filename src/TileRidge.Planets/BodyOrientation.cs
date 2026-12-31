using System.Numerics;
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

    /// <summary>
    /// The rotation that turns a body-fixed sphere to this orientation, for drawing it directly
    /// rather than through a map camera.
    ///
    /// <para>Apply it to <see cref="BodyTexture.UnitSphere"/>'s positions - whose frame is +X at
    /// longitude zero on the equator, +Y at ninety east, +Z through the north pole - and the
    /// result is in view space: <b>+X right, +Y up, -Z towards the viewer</b>, the convention
    /// every graphics API agrees on. Scale by the body's radius and translate to where it goes.</para>
    ///
    /// <para>Three turns, in this order and no other. Longitude about the pole brings the
    /// sub-observer meridian round to face front; latitude tips that meridian up or down;
    /// the position angle spins the whole thing about the line of sight. Reordering them is not
    /// a different convention, it is a different planet - rotations do not commute, and the
    /// result still looks like a world.</para>
    /// </summary>
    public Matrix4x4 ToViewRotation()
    {
        // Bring the sub-observer longitude to the front: a turn about the body's own pole.
        var spin = Matrix4x4.CreateRotationZ((float)(-SubObserverLongitude * Math.PI / 180.0));
        // Tip the pole away from the viewer by the sub-observer latitude, about the body's +Y
        // (ninety east), which after the spin is the axis pointing to the viewer's right.
        var tilt = Matrix4x4.CreateRotationY((float)(SubObserverLatitude * Math.PI / 180.0));
        // Hand the body-fixed axes to the viewer's: +Z (north) becomes up, +X (lon 0) becomes
        // the way the viewer is looking, which is -Z.
        var toView = new Matrix4x4(
            0, 0, -1, 0,
            1, 0, 0, 0,
            0, 1, 0, 0,
            0, 0, 0, 1);
        // And the position angle, anticlockwise from up, about the line of sight.
        var pa = Matrix4x4.CreateRotationZ((float)(PolePositionAngle * Math.PI / 180.0));
        return spin * tilt * toView * pa;
    }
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
    /// Sets the resolution so the drawn disc is <paramref name="fraction"/> of the shorter side
    /// of the frame, and leaves the camera pointing where it is.
    ///
    /// <para><b>A sphere is not as wide as its own radius suggests.</b> A perspective camera at a
    /// finite distance sees less than a hemisphere: the limb is where the line of sight is
    /// tangent, at an angle of asin(R / (d + R)) from the axis, not at R / d. Ignoring that - and
    /// the first version of this did - frames every body too small, and the error grows the
    /// closer the camera is. So the resolution is solved from the limb angle rather than from
    /// the radius, which also makes <see cref="ApparentDiameterPixels"/> agree with what Shoot
    /// measures off a rendered frame rather than only with itself.</para>
    /// </summary>
    public static void Fit(TileRidgeEngine engine, double fraction = 0.8)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var camera = engine.Camera;
        var frame = Math.Min(camera.Width, camera.Height);
        // The control has no size until it has been laid out, and a window's Opened fires before
        // that: fitting then divides by a frame one pixel wide and leaves the body a dot.
        if (frame <= 2) return;

        var wanted = frame * Math.Clamp(fraction, 0.05, 1.0) * 0.5;
        var radius = camera.GlobeRadiusUnits;
        if (radius <= 0) return;

        // The eye sits back from the view centre by k * resolution, where k is half the frame
        // height over the tangent of half the field of view. The drawn limb is then
        // k * tan(asin(R / (k * resolution + R))) pixels from the middle, and this is that,
        // turned round.
        var k = camera.Height * 0.5 / Math.Tan(camera.FieldOfView * Math.PI / 360.0);
        if (k <= 0) return;
        var sin = Math.Sin(Math.Atan(wanted / k));
        if (sin <= 0) return;
        camera.Resolution = radius * (1.0 / sin - 1.0) / k;
    }

    /// <summary>
    /// How wide the body is actually drawn, in pixels, at the camera as it stands - the limb
    /// taken into account, not the radius over the distance.
    ///
    /// <para>A planetarium uses this to decide whether a moon is worth a sphere at all, and the
    /// difference matters most exactly where that decision is made: at ten pixels across, a body
    /// close enough for the limb to bite is being asked about because it is nearly too small to
    /// draw.</para>
    /// </summary>
    public static double ApparentDiameterPixels(TileRidgeEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var camera = engine.Camera;
        if (camera.Resolution <= 0 || camera.Height <= 0) return 0;
        var radius = camera.GlobeRadiusUnits;
        var k = camera.Height * 0.5 / Math.Tan(camera.FieldOfView * Math.PI / 360.0);
        var distance = k * camera.Resolution;
        var ratio = radius / (distance + radius);
        return 2 * k * Math.Tan(Math.Asin(Math.Clamp(ratio, -1.0, 1.0)));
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
