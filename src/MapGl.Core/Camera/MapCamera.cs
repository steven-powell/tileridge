using System.Numerics;

namespace MapGl.Camera;

/// <summary>How the ground plane is projected to the screen.</summary>
public enum ProjectionMode
{
    /// <summary>True 2D. Pixel-exact with Mapsui regardless of pitch (pitch is ignored).</summary>
    Orthographic,
    /// <summary>Perspective. At pitch 0 it is identical to orthographic on the ground plane.</summary>
    Perspective
}

/// <summary>
/// A map camera over the EPSG:3857 ground plane (z = 0, +Y north, +Z up).
///
/// State deliberately mirrors Mapsui's <c>Viewport</c> (centre, resolution, rotation) and adds
/// <see cref="Pitch"/> on top, so 2D is simply <c>Pitch = 0</c> on the same code path and the
/// Mapsui viewport stays round-trippable. Width/Height and Resolution use Mapsui's
/// device-independent-pixel convention; physical pixels are a separate concern of the renderer.
/// </summary>
public sealed class MapCamera
{
    private double _pitch;
    private double _maxPitch = 60;
    private double _fieldOfView = 45;

    /// <summary>Centre of the view on the ground, in projected metres (the camera's look-at point).</summary>
    public double CenterX { get; set; }
    public double CenterY { get; set; }

    /// <summary>Projected metres per device-independent pixel at the centre of the view.</summary>
    public double Resolution { get; set; } = 156543.033928;

    /// <summary>Map rotation (bearing) in degrees, clockwise. Matches Mapsui's <c>Viewport.Rotation</c>.</summary>
    public double Bearing { get; set; }

    /// <summary>Viewport size in device-independent pixels.</summary>
    public double Width { get; set; } = 1;
    public double Height { get; set; } = 1;

    public ProjectionMode Projection { get; set; } = ProjectionMode.Perspective;

    /// <summary>
    /// Height of the reference plane the camera looks at and that screen/ground maths uses,
    /// in projected map units (not metres).
    ///
    /// With terrain this tracks the ground under the centre of the view. Leaving it at 0 over
    /// mountains puts the eye underground: at 2 m/px and 45 degrees the eye sits roughly 1.2 km
    /// above the plane, while Rainier stands 4.4 km.
    /// </summary>
    public double GroundHeight { get; set; }

    /// <summary>
    /// Expected relief either side of <see cref="GroundHeight"/>, in map units, used to widen
    /// culling. A flat footprint misses near tiles whose terrain rises into the bottom of the view.
    /// </summary>
    public double ReliefRange { get; set; }

    /// <summary>
    /// Tilt from straight-down, in degrees. 0 = classic 2D top-down; 45 = tilted.
    /// Clamped to <see cref="MaxPitch"/>: past roughly 60 degrees the visible ground
    /// runs to the horizon and the tile count explodes.
    /// </summary>
    public double Pitch
    {
        get => _pitch;
        set => _pitch = Math.Clamp(value, 0, MaxPitch);
    }

    /// <summary>
    /// Upper bound for <see cref="Pitch"/>, itself capped at <see cref="PitchCeiling"/>.
    /// At 90 degrees the eye lies in the ground plane; beyond it the camera is underground, so the
    /// ceiling is enforced here rather than trusted to callers.
    /// </summary>
    public double MaxPitch
    {
        get => _maxPitch;
        set
        {
            _maxPitch = Math.Clamp(value, 0, PitchCeiling);
            _pitch = Math.Min(_pitch, _maxPitch);      // tightening the bound re-clamps current pitch
        }
    }

    /// <summary>Hard limit on tilt, below the 90-degree horizon. Not configurable by design.</summary>
    public const double PitchCeiling = 85.0;

    /// <summary>
    /// Near plane as a fraction of the eye distance. Raised on hosts with a shallow depth buffer:
    /// the depth range is near..far, so a very small near plane spends most of the precision in
    /// the first few metres and leaves the terrain z-fighting.
    /// </summary>
    public double NearPlaneFactor { get; set; } = 0.01;

    /// <summary>Vertical field of view in degrees (perspective only).</summary>
    public double FieldOfView
    {
        get => _fieldOfView;
        set => _fieldOfView = Math.Clamp(value, 10, 110);
    }

    public double AspectRatio => Height <= 0 ? 1 : Width / Height;
    public bool HasSize => Width > 0 && Height > 0;

    /// <summary>
    /// Distance from the eye to the look-at point, chosen so the ground plane fills exactly
    /// <c>Height * Resolution</c> metres vertically. This is what makes pitch 0 agree with Mapsui.
    /// </summary>
    public double Distance => (Height * Resolution * 0.5) / Math.Tan(DegToRad(FieldOfView) * 0.5);

    /// <summary>Camera position in world metres.</summary>
    public (double X, double Y, double Z) Eye
    {
        get
        {
            var d = Distance;
            var p = DegToRad(_pitch);
            var b = DegToRad(Bearing);
            var sinP = Math.Sin(p);
            // Bearing 0 looks north: the eye sits south of the target and above it.
            var offX = sinP * Math.Sin(b);
            var offY = -sinP * Math.Cos(b);
            var offZ = Math.Cos(p);
            return (CenterX + d * offX, CenterY + d * offY, GroundHeight + d * offZ);
        }
    }

    /// <summary>
    /// View matrix built relative to <paramref name="renderOrigin"/> rather than the world origin.
    /// EPSG:3857 runs to ~2e7 metres, which float32 cannot hold at high zoom without visible
    /// jitter, so all rendering happens in a frame centred near the camera.
    /// </summary>
    public Matrix4x4 GetViewMatrix((double X, double Y) renderOrigin)
    {
        var (ex, ey, ez) = Eye;
        var eye = new Vector3((float)(ex - renderOrigin.X), (float)(ey - renderOrigin.Y), (float)ez);
        var target = new Vector3((float)(CenterX - renderOrigin.X), (float)(CenterY - renderOrigin.Y), (float)GroundHeight);

        // At pitch 0 the view direction is parallel to world +Z, so world-up is degenerate as an
        // up vector; use the bearing to define up on the ground plane instead.
        var b = DegToRad(Bearing);
        var northOnScreen = new Vector3((float)-Math.Sin(b), (float)Math.Cos(b), 0f);
        var up = _pitch < 1e-6 ? northOnScreen : Vector3.UnitZ;

        return Matrix4x4.CreateLookAt(eye, target, up);
    }

    /// <summary>Projection matrix. Near/far are derived from the tilt so the ground never clips.</summary>
    public Matrix4x4 GetProjectionMatrix()
    {
        var d = Distance;
        if (Projection == ProjectionMode.Orthographic || _pitch < 1e-9)
        {
            // Orthographic reproduces the 2D map exactly; use it whenever there is no tilt.
            var hw = (float)(Width * Resolution * 0.5);
            var hh = (float)(Height * Resolution * 0.5);
            if (Projection == ProjectionMode.Perspective)
                return Matrix4x4.CreatePerspectiveFieldOfView(
                    (float)DegToRad(FieldOfView), (float)AspectRatio, (float)(d * NearPlaneFactor), (float)(d * 10.0));
            return Matrix4x4.CreateOrthographicOffCenter(-hw, hw, -hh, hh, (float)(d * NearPlaneFactor), (float)(d * 10.0));
        }

        var near = (float)(d * NearPlaneFactor);
        // The far plane must reach the farthest visible ground. The top of the frustum grazes the
        // horizon as pitch approaches 90, so bound it by the pitch cap rather than letting it diverge.
        var p = DegToRad(_pitch);
        var halfFov = DegToRad(FieldOfView) * 0.5;
        var topAngle = Math.Min(p + halfFov, DegToRad(89.0));
        var far = (float)(d / Math.Max(Math.Cos(topAngle), 0.02) * 2.0);
        return Matrix4x4.CreatePerspectiveFieldOfView((float)DegToRad(FieldOfView), (float)AspectRatio, near, far);
    }

    public Matrix4x4 GetViewProjection((double X, double Y) renderOrigin)
        => GetViewMatrix(renderOrigin) * GetProjectionMatrix();

    internal static double DegToRad(double deg) => deg * Math.PI / 180.0;
    internal static double RadToDeg(double rad) => rad * 180.0 / Math.PI;

    public MapCamera Clone() => (MapCamera)MemberwiseClone();
}
