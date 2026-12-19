using Mapsui;

namespace MapGl.Camera;

/// <summary>
/// Where a screen ray meets the ground, and how high that ground is in render units.
///
/// <paramref name="OnTerrain"/> distinguishes a real heightfield hit from the flat-plane
/// fallback, which matters to callers that want to know whether to trust the height.
/// </summary>
public readonly record struct SurfaceHit(MPoint Point, double HeightUnits, bool OnTerrain);

/// <summary>
/// Ray-marches a screen ray against the terrain heightfield.
///
/// The flat-plane picking this replaces slips badly on steep ground: a click on a mountainside
/// lands wherever the ray crosses the plane through the view centre's elevation, which at Rainier
/// is kilometres from the slope the pixel actually shows. Panning and zoom-at-cursor use the same
/// conversion, so they slid too.
///
/// Two things here are deliberately not inherited from the plane code:
///
/// <list type="bullet">
/// <item>An upward ray is still marched. <c>TryScreenToPlane</c> returns null the moment the ray
/// points above horizontal, which is right for a plane and wrong for terrain — ground rising
/// ahead of the camera can meet a ray that leaves the eye climbing.</item>
/// <item>The step is sized to the elevation raster, not to a fixed count. Stepping coarser than
/// the height samples tunnels straight through ridges, and a hit on the far side of a ridge is
/// worse than no hit at all because nothing about it looks wrong.</item>
/// </list>
/// </summary>
public static class TerrainPicker
{
    /// <summary>Hard ceiling on march iterations, so a pathological camera cannot hang a frame.</summary>
    public const int MaxSteps = 600;

    /// <summary>
    /// How much each step grows on the one before.
    ///
    /// A fixed step sized to the elevation raster cannot reach the far edge of a tall view: at
    /// 8 m/px with a 1400 DIP window the ground stretches about 67,000 units away while 600 fixed
    /// steps of 76 reach only 46,000, so the far band quietly fell back to the flat plane — the
    /// exact failure that is invisible because a plane hit still looks like an answer. Growing the
    /// step covers roughly 40,000 times the base distance within the same ceiling.
    ///
    /// The cost is paid where it is cheapest. A step coarser than the raster can tunnel a ridge,
    /// but by the time the steps are large the ground there is drawn from elevation three levels
    /// coarser than the step anyway, and a ridge that far away subtends a pixel or two.
    /// </summary>
    public const double StepGrowth = 1.01;

    /// <summary>Bisection iterations once a crossing is bracketed. 16 is well past float precision.</summary>
    private const int RefineSteps = 16;

    /// <summary>
    /// Intersects the ray through a screen point with a heightfield.
    ///
    /// <paramref name="surfaceHeightUnits"/> returns the render-space height of the ground at a
    /// projected coordinate — the same quantity the terrain mesh is drawn at, not metres.
    /// Returning the reference plane for a point with no elevation loaded is the caller's job;
    /// this treats whatever comes back as the surface.
    /// </summary>
    public static SurfaceHit? TryScreenToSurface(
        this MapCamera cam,
        double screenX,
        double screenY,
        Func<double, double, double> surfaceHeightUnits,
        double stepUnits,
        double maxDistanceUnits)
    {
        ArgumentNullException.ThrowIfNull(surfaceHeightUnits);

        var ray = cam.ScreenToRay(screenX, screenY);
        var step = Math.Max(stepUnits, 1e-6);
        var horizontal = Math.Sqrt(ray.Direction.X * ray.Direction.X + ray.Direction.Y * ray.Direction.Y);

        // How far along the ray is worth marching. The horizontal cap is the real one — past it a
        // hit is beyond anything the renderer draws — and the step ceiling is only a backstop for
        // a ray pointing almost straight down, where the horizontal cap is nearly infinite but the
        // crossing arrives within a step or two anyway.
        // Total reach of a geometric march: base * (growth^steps - 1) / (growth - 1).
        var reach = step * (Math.Pow(StepGrowth, MaxSteps) - 1) / (StepGrowth - 1);

        // The distance cap is measured from the camera centre, the way the visible-ground quad
        // measures it — but t is measured along the ray, and the ray starts at the near plane,
        // which on a tilted view is well behind the centre. Measured at 65 degrees on a 1400 DIP
        // window: 12,181 units behind, so treating the cap as a ray length stopped the march
        // about 12,000 units short and the far band fell back to the plane. Adding the offset
        // bounds it from above, which is the safe direction: marching slightly too far costs a
        // few samples, stopping short loses the hit.
        var originOffset = Math.Sqrt(
            (ray.Origin.X - cam.CenterX) * (ray.Origin.X - cam.CenterX) +
            (ray.Origin.Y - cam.CenterY) * (ray.Origin.Y - cam.CenterY));

        var tMax = Math.Min(
            horizontal > 1e-12 ? (maxDistanceUnits + originOffset) / horizontal : double.PositiveInfinity,
            reach);
        if (double.IsInfinity(tMax) || tMax <= 0) tMax = reach;

        double HeightAt(double t) =>
            surfaceHeightUnits(ray.Origin.X + ray.Direction.X * t, ray.Origin.Y + ray.Direction.Y * t);

        double RayZ(double t) => ray.Origin.Z + ray.Direction.Z * t;

        // Below the surface at the near plane means the eye is inside the ground. Report the hit
        // there rather than marching: there is nothing in front of the camera to find.
        var gap0 = RayZ(0) - HeightAt(0);
        if (gap0 <= 0)
            return new SurfaceHit(new MPoint(ray.Origin.X, ray.Origin.Y), HeightAt(0), true);

        double tPrev = 0;
        for (double t = step; ; t += step, step *= StepGrowth)
        {
            if (t > tMax) t = tMax;
            var gap = RayZ(t) - HeightAt(t);
            if (gap <= 0)
            {
                // Bracketed between tPrev (above) and t (below): bisect onto the surface.
                double lo = tPrev, hi = t;
                for (int i = 0; i < RefineSteps; i++)
                {
                    var mid = (lo + hi) * 0.5;
                    if (RayZ(mid) - HeightAt(mid) > 0) lo = mid; else hi = mid;
                }
                var tHit = (lo + hi) * 0.5;
                return new SurfaceHit(
                    new MPoint(ray.Origin.X + ray.Direction.X * tHit, ray.Origin.Y + ray.Direction.Y * tHit),
                    RayZ(tHit),
                    true);
            }
            tPrev = t;
            if (t >= tMax) break;
        }

        // Nothing struck within range. Fall back to the flat plane, which is what the whole of
        // picking used to do, and is still right for a view with no relief in it.
        var onPlane = cam.TryScreenToPlane(screenX, screenY, cam.GroundHeight);
        return onPlane is null ? null : new SurfaceHit(onPlane, cam.GroundHeight, false);
    }
}
