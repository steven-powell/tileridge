namespace TileRidge.Camera;

/// <summary>
/// Eases the camera between states, so switching perspective reads as a move rather than a cut.
/// Driven from the render loop; <see cref="Update"/> reports whether another frame is needed.
/// </summary>
public sealed class CameraAnimator
{
    private readonly record struct Target(
        double CenterX, double CenterY, double Resolution, double Bearing, double Pitch, ProjectionMode Projection);

    private Target _from;
    private Target _to;
    private double _elapsed;
    private double _duration;
    private bool _active;

    public bool IsAnimating => _active;

    /// <summary>Animates to the given state. A duration of zero applies it immediately.</summary>
    public void AnimateTo(MapCamera camera, double? centerX = null, double? centerY = null,
        double? resolution = null, double? bearing = null, double? pitch = null,
        ProjectionMode? projection = null, double durationSeconds = 0.4)
    {
        var to = new Target(
            centerX ?? camera.CenterX,
            centerY ?? camera.CenterY,
            resolution ?? camera.Resolution,
            bearing ?? camera.Bearing,
            Math.Clamp(pitch ?? camera.Pitch, 0, camera.MaxPitch),
            projection ?? camera.Projection);

        if (durationSeconds <= 0)
        {
            ApplyTo(camera, to);
            _active = false;
            return;
        }

        // Orthographic cannot show an intermediate tilt, so switch to perspective for the move and
        // land on the requested projection at the end.
        if (camera.Projection == ProjectionMode.Orthographic && to.Pitch > 0)
            camera.Projection = ProjectionMode.Perspective;

        _from = Capture(camera);
        _to = to;
        _duration = durationSeconds;
        _elapsed = 0;
        _active = true;
    }

    public void AnimateTo(MapCamera camera, MapPerspective perspective, double durationSeconds = 0.4)
    {
        var (pitch, projection) = perspective.Settings();
        if (pitch > camera.MaxPitch) camera.MaxPitch = pitch;
        AnimateTo(camera, pitch: pitch, projection: projection, durationSeconds: durationSeconds);
    }

    /// <summary>Advances the animation. Returns true while more frames are needed.</summary>
    public bool Update(MapCamera camera, double deltaSeconds)
    {
        if (!_active) return false;

        _elapsed += deltaSeconds;
        var t = Math.Clamp(_elapsed / _duration, 0, 1);
        var e = EaseInOutCubic(t);

        camera.CenterX = Lerp(_from.CenterX, _to.CenterX, e);
        camera.CenterY = Lerp(_from.CenterY, _to.CenterY, e);
        // Resolution is geometric: interpolate in log space or the zoom appears to accelerate.
        camera.Resolution = Math.Exp(Lerp(Math.Log(_from.Resolution), Math.Log(_to.Resolution), e));
        camera.Bearing = Lerp(_from.Bearing, _from.Bearing + ShortestTurn(_from.Bearing, _to.Bearing), e);
        camera.Pitch = Lerp(_from.Pitch, _to.Pitch, e);

        if (t >= 1)
        {
            ApplyTo(camera, _to);
            _active = false;
            return false;
        }
        return true;
    }

    public void Cancel() => _active = false;

    private static Target Capture(MapCamera c) =>
        new(c.CenterX, c.CenterY, c.Resolution, c.Bearing, c.Pitch, c.Projection);

    private static void ApplyTo(MapCamera c, Target t)
    {
        c.CenterX = t.CenterX; c.CenterY = t.CenterY; c.Resolution = t.Resolution;
        c.Bearing = t.Bearing; c.Projection = t.Projection; c.Pitch = t.Pitch;
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
    private static double EaseInOutCubic(double t) => t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;

    /// <summary>Turns the short way round, so 350 to 10 degrees is +20 rather than -340.</summary>
    private static double ShortestTurn(double from, double to)
    {
        var diff = (to - from) % 360.0;
        if (diff > 180) diff -= 360;
        if (diff < -180) diff += 360;
        return diff;
    }
}
