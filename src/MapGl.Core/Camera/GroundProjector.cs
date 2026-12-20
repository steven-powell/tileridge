using System.Numerics;

namespace MapGl.Camera;

/// <summary>
/// Projects ground points to the screen with the camera's matrices built once.
///
/// This exists because of a measurement. <c>GroundToScreen</c> rebuilt the view and projection
/// matrices on every call, and tile selection calls it twenty times per candidate tile — five
/// sample points, each needing three projections for the finite-difference resolution, plus five
/// more for screen distance. Across the candidates in one frame that was tens of thousands of
/// matrix constructions, and it dominated everything: 26 ms of a 33 ms frame in the browser,
/// and the largest single cost on the desktop too.
///
/// Hoisting the matrix out is the whole fix. Nothing else about the selection changed.
/// </summary>
public readonly struct GroundProjector
{
    private readonly Matrix4x4 _viewProjection;
    private readonly double _originX, _originY, _groundHeight, _width, _height, _resolution;

    // Kept in double precision for the pixel-scale maths below, which cannot go through the
    // float32 matrix without losing most of its significant digits at low zoom.
    private readonly double _eyeX, _eyeY, _eyeZ;
    private readonly double _forwardX, _forwardY, _forwardZ;
    private readonly double _tanHalfFov;
    private readonly bool _perspective;

    public GroundProjector(MapCamera camera)
    {
        _originX = camera.CenterX;
        _originY = camera.CenterY;
        _groundHeight = camera.GroundHeight;
        _width = camera.Width;
        _height = camera.Height;
        _resolution = Math.Max(camera.Resolution, 1e-6);
        _viewProjection = camera.GetViewProjection((_originX, _originY));

        var (ex, ey, ez) = camera.Eye;
        _eyeX = ex; _eyeY = ey; _eyeZ = ez;
        var fx = camera.CenterX - ex;
        var fy = camera.CenterY - ey;
        var fz = camera.GroundHeight - ez;
        var len = Math.Sqrt(fx * fx + fy * fy + fz * fz);
        if (len < 1e-12) len = 1;
        _forwardX = fx / len; _forwardY = fy / len; _forwardZ = fz / len;
        _tanHalfFov = Math.Tan(MapCamera.DegToRad(camera.FieldOfView) * 0.5);
        _perspective = camera.Projection == ProjectionMode.Perspective;
    }

    /// <summary>Screen position of a ground point, and whether it is in front of the camera.</summary>
    public (double X, double Y, bool Visible) ToScreen(double worldX, double worldY)
        => ToScreen(worldX, worldY, _groundHeight);

    /// <summary>
    /// Screen position of a point at a given render-space height.
    ///
    /// Anything standing on relief needs this rather than the reference plane: a marker on a
    /// mountainside and the pixel the mountainside is drawn at only agree when the height used to
    /// project it is the height the mesh was drawn at.
    /// </summary>
    public (double X, double Y, bool Visible) ToScreen(double worldX, double worldY, double heightUnits)
    {
        var clip = Vector4.Transform(
            new Vector4((float)(worldX - _originX), (float)(worldY - _originY), (float)heightUnits, 1f),
            _viewProjection);
        if (clip.W <= 0) return (0, 0, false);
        var invW = 1f / clip.W;
        return ((clip.X * invW + 1.0) * 0.5 * _width, (1.0 - clip.Y * invW) * 0.5 * _height, true);
    }

    /// <summary>
    /// Map units that cover one pixel of horizontal screen movement at a given point and height.
    /// Null at or beyond the horizon, where the question has no answer.
    ///
    /// This is what sizes a marker so it stays the same size on screen. <see cref="ResolutionAt"/>
    /// cannot do that job: it takes the larger of two ground-axis displacements, so its answer
    /// swings by about root two between a bearing of 0 and 45 degrees, and a pin sized from it
    /// would visibly grow and shrink as the camera turned. The Jacobian below is exact at any
    /// bearing, pitch and projection because it asks the projection itself rather than assuming a
    /// screen axis lines up with a world axis.
    /// </summary>
    public double? UnitsPerHorizontalPixelAt(double worldX, double worldY, double heightUnits)
    {
        // Orthographic puts every pixel at the same scale by definition.
        if (!_perspective) return _resolution;

        // Depth along the view axis, which is what a perspective divide divides by. Computed from
        // the eye in double precision rather than by differencing two projected points: at 4,000
        // metres per pixel a one-unit probe is around nine significant digits below the
        // coordinates it is added to, and float32 keeps about seven, so the difference is noise
        // and a pin shimmers as the camera moves.
        var w = (worldX - _eyeX) * _forwardX
              + (worldY - _eyeY) * _forwardY
              + (heightUnits - _eyeZ) * _forwardZ;
        if (w <= 1e-9) return null;                 // behind the eye, or on the plane through it

        // Half the view's height at depth w is w*tan(fov/2), spread over Height/2 pixels, which
        // at the view centre reduces exactly to the camera's own resolution.
        var units = 2.0 * w * _tanHalfFov / Math.Max(_height, 1);
        return double.IsFinite(units) && units > 0 ? units : null;
    }

    /// <summary>
    /// Ground metres per screen pixel at a point, by finite difference. Infinity above the
    /// horizon, where no amount of detail would help.
    /// </summary>
    public double ResolutionAt(double worldX, double worldY) =>
        ResolutionAt(worldX, worldY, out _);

    /// <summary>
    /// Ground resolution at a point, and the point's own screen position, from one projection.
    ///
    /// Tile selection needs both for every corner it tests, and projecting the same point twice
    /// was a quarter of the work: this is the hottest loop in a frame.
    /// </summary>
    public double ResolutionAt(double worldX, double worldY, out (double X, double Y, bool Visible) screen)
    {
        var a = ToScreen(worldX, worldY);
        screen = a;
        if (!a.Visible) return double.PositiveInfinity;
        var b = ToScreen(worldX + _resolution, worldY);
        if (!b.Visible) return double.PositiveInfinity;
        var c = ToScreen(worldX, worldY + _resolution);
        if (!c.Visible) return double.PositiveInfinity;

        // Compared as squares, with one square root at the end: the larger distance is also the
        // larger squared distance, so this picks the same axis as taking both roots did.
        var sqX = (b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y);
        var sqY = (c.X - a.X) * (c.X - a.X) + (c.Y - a.Y) * (c.Y - a.Y);
        var px = Math.Sqrt(Math.Max(sqX, sqY));                // worst axis decides the needed detail
        return px <= 1e-9 ? double.PositiveInfinity : _resolution / px;
    }
}
