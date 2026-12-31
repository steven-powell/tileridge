using System.Numerics;
using Mapsui;

namespace TileRidge.Camera;

/// <summary>
/// Screen/ground conversions for a tilted camera. Mapsui's <c>ScreenToWorld</c> is only correct at
/// pitch 0, so panning, zoom-at-cursor, hit-testing and tile selection all go through here instead.
/// </summary>
public static class CameraGeometry
{
    /// <summary>A ray from the eye through a screen point, in world metres.</summary>
    public readonly record struct Ray((double X, double Y, double Z) Origin, (double X, double Y, double Z) Direction);

    /// <summary>Builds the world-space ray through a screen point (device-independent pixels, origin top-left).</summary>
    public static Ray ScreenToRay(this MapCamera cam, double screenX, double screenY)
    {
        var origin = (cam.CenterX, cam.CenterY);
        var vp = cam.GetViewProjection(origin);
        Matrix4x4.Invert(vp, out var inv);

        var ndcX = (float)(2.0 * screenX / cam.Width - 1.0);
        var ndcY = (float)(1.0 - 2.0 * screenY / cam.Height);

        var pNear = Unproject(inv, new Vector3(ndcX, ndcY, -1f));
        var pFar = Unproject(inv, new Vector3(ndcX, ndcY, 1f));

        var dir = Vector3.Normalize(pFar - pNear);
        return new Ray(
            (pNear.X + origin.CenterX, pNear.Y + origin.CenterY, pNear.Z),
            (dir.X, dir.Y, dir.Z));
    }

    private static Vector3 Unproject(Matrix4x4 invViewProj, Vector3 ndc)
    {
        var v = Vector4.Transform(new Vector4(ndc, 1f), invViewProj);
        return new Vector3(v.X / v.W, v.Y / v.W, v.Z / v.W);
    }

    /// <summary>
    /// The camera's own axes in world space, read back out of the view matrix.
    ///
    /// <para>Taken from the matrix rather than rebuilt from pitch and bearing. The two must agree,
    /// and deriving them twice is a standing invitation for them to stop agreeing: bearing turns
    /// the view anticlockwise, which is the opposite of a compass bearing, and the up vector is
    /// chosen differently at pitch 0 because the view direction is parallel to world up there.
    /// A look-at matrix holds the basis in its columns, so this reads them straight off.</para>
    ///
    /// <para><c>Forward</c> points from the eye towards what the camera is looking at.</para>
    /// </summary>
    public static (Vector3 Right, Vector3 Up, Vector3 Forward) GetBasis(this MapCamera cam)
    {
        var v = cam.GetViewMatrix((cam.CenterX, cam.CenterY));
        var right = new Vector3(v.M11, v.M21, v.M31);
        var up = new Vector3(v.M12, v.M22, v.M32);
        var backward = new Vector3(v.M13, v.M23, v.M33);
        return (right, up, -backward);
    }

    /// <summary>
    /// Intersects the ray through a screen point with the ground plane.
    /// Returns null when the point is at or above the horizon, which is a real case on a tilted view
    /// and must be handled by callers rather than clamped silently.
    /// </summary>
    public static MPoint? TryScreenToGround(this MapCamera cam, double screenX, double screenY)
        => cam.TryScreenToPlane(screenX, screenY, cam.GroundHeight);

    /// <summary>Intersects the ray through a screen point with a horizontal plane at the given height.</summary>
    public static MPoint? TryScreenToPlane(this MapCamera cam, double screenX, double screenY, double planeHeight)
    {
        var ray = cam.ScreenToRay(screenX, screenY);
        if (ray.Direction.Z > -1e-9) return null;             // pointing up or parallel: no ground hit
        var t = (planeHeight - ray.Origin.Z) / ray.Direction.Z;
        if (t < 0) return null;
        return new MPoint(ray.Origin.X + ray.Direction.X * t, ray.Origin.Y + ray.Direction.Y * t);
    }

    /// <summary>Projects a ground point to screen coordinates. <c>Visible</c> is false when it is behind the eye.</summary>
    /// <summary>
    /// Convenience for one-off queries; rebuilds the camera matrices each call. Use a
    /// <see cref="GroundProjector"/> for anything repeated.
    /// </summary>
    public static (double X, double Y, bool Visible) GroundToScreen(this MapCamera cam, double worldX, double worldY)
        => new GroundProjector(cam).ToScreen(worldX, worldY);

    /// <summary>
    /// Ground metres covered by one device-independent pixel at a given ground point.
    /// This is what drives per-tile level of detail: near the bottom of a tilted view it approaches
    /// the camera resolution, and it grows without bound towards the horizon.
    /// </summary>
    /// <summary>
    /// Convenience for one-off queries. Anything calling this in a loop should build a
    /// <see cref="GroundProjector"/> once instead: this rebuilds the camera matrices every call.
    /// </summary>
    public static double GroundResolutionAt(this MapCamera cam, double worldX, double worldY)
        => new GroundProjector(cam).ResolutionAt(worldX, worldY);

    /// <summary>
    /// The visible ground polygon, as a quad in world metres.
    /// Rays through the top corners can miss the ground entirely on a tilted view, so each corner is
    /// capped at <paramref name="maxGroundDistance"/> metres from the centre; without that cap the
    /// footprint and the tile count diverge as pitch approaches the horizon.
    /// </summary>
    /// <summary>
    /// Visible ground as a polygon. With relief, the footprint is the union of the footprints on a
    /// plane below and above the reference height, because terrain rising towards the camera pulls
    /// nearer tiles into view than a single flat plane predicts.
    /// </summary>
    public static MPoint[] GetGroundPolygon(this MapCamera cam, double maxGroundDistance)
    {
        var atCentre = cam.GetGroundQuad(maxGroundDistance, cam.GroundHeight);
        if (cam.ReliefRange <= 0) return atCentre;

        var low = cam.GetGroundQuad(maxGroundDistance, cam.GroundHeight - cam.ReliefRange);
        var high = cam.GetGroundQuad(maxGroundDistance, cam.GroundHeight + cam.ReliefRange);
        return [.. atCentre, .. low, .. high];
    }

    public static MPoint[] GetGroundQuad(this MapCamera cam, double maxGroundDistance)
        => cam.GetGroundQuad(maxGroundDistance, cam.GroundHeight);

    public static MPoint[] GetGroundQuad(this MapCamera cam, double maxGroundDistance, double planeHeight)
    {
        Span<(double x, double y)> corners = stackalloc (double, double)[4];
        corners[0] = (0, cam.Height);                           // bottom-left (nearest on a tilted view)
        corners[1] = (cam.Width, cam.Height);                   // bottom-right
        corners[2] = (cam.Width, 0);                            // top-right
        corners[3] = (0, 0);                                    // top-left

        var result = new MPoint[4];
        for (int i = 0; i < 4; i++)
        {
            var (sx, sy) = corners[i];
            var ray = cam.ScreenToRay(sx, sy);
            MPoint pt;
            if (ray.Direction.Z > -1e-9)
            {
                pt = CapAlongRay(cam, ray, maxGroundDistance);  // above the horizon
            }
            else
            {
                var t = (planeHeight - ray.Origin.Z) / ray.Direction.Z;
                var gx = ray.Origin.X + ray.Direction.X * t;
                var gy = ray.Origin.Y + ray.Direction.Y * t;
                var dist = Math.Sqrt((gx - cam.CenterX) * (gx - cam.CenterX) + (gy - cam.CenterY) * (gy - cam.CenterY));
                pt = dist > maxGroundDistance
                    ? CapAlongRay(cam, ray, maxGroundDistance)
                    : new MPoint(gx, gy);
            }
            result[i] = pt;
        }
        return result;
    }

    private static MPoint CapAlongRay(MapCamera cam, Ray ray, double maxGroundDistance)
    {
        // Flatten the ray onto the ground and walk the capped distance from the centre.
        var dx = ray.Direction.X;
        var dy = ray.Direction.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-12) return new MPoint(cam.CenterX, cam.CenterY);
        return new MPoint(cam.CenterX + dx / len * maxGroundDistance, cam.CenterY + dy / len * maxGroundDistance);
    }

    /// <summary>
    /// Where a screen point lands on the globe, in Web Mercator - or null off the limb.
    ///
    /// <para>The flat pick intersects z = 0, and once the ground is a sphere that answer is not
    /// merely imprecise but somewhere else entirely: over Asia with the cursor near the limb the
    /// plane pick read 106 degrees west. This solves the ray against the sphere the tile shader
    /// actually draws - centred a radius below the view centre, in the same tangent frame, east
    /// +X, north +Y, up +Z - and then runs the shader's own mapping backwards.</para>
    ///
    /// <para>Only correct at a full blend, which is why nothing calls it part way through the
    /// morph: between the plane and the sphere the surface is a mix of the two and has no closed
    /// form to intersect.</para>
    /// </summary>
    public static MPoint? TryScreenToGlobe(this MapCamera cam)
        => cam.TryScreenToGlobe(cam.Width * 0.5, cam.Height * 0.5);

    /// <inheritdoc cref="TryScreenToGlobe(MapCamera)"/>
    public static MPoint? TryScreenToGlobe(this MapCamera cam, double screenX, double screenY)
    {
        // Two radii, and they are not the same thing. r is Mercator's, which is the earth's on
        // every world because the projection is defined that way; the sphere the ray is cast at
        // is the body's own, and on Mars the two differ by 1.88.
        const double r = GlobeOptions.EarthRadiusMetres;
        var radius = cam.GlobeRadiusUnits;
        if (radius <= 0) return null;

        var ray = cam.ScreenToRay(screenX, screenY);
        // The ray comes back in absolute Mercator x and y; the sphere lives at the view centre.
        var ox = ray.Origin.X - cam.CenterX;
        var oy = ray.Origin.Y - cam.CenterY;
        var oz = ray.Origin.Z + radius;              // centre of the sphere is radius below
        var (dx, dy, dz) = ray.Direction;

        var b = ox * dx + oy * dy + oz * dz;
        var c = ox * ox + oy * oy + oz * oz - radius * radius;
        var disc = b * b - c;                         // the direction is a unit vector, so a = 1
        if (disc < 0) return null;                    // the ray misses: off the limb, into space

        var t = -b - Math.Sqrt(disc);                 // the near hit, the side facing the camera
        if (t < 0) return null;

        // The unit normal at the hit, which is what the shader calls n.
        var nx = (ox + t * dx) / radius;
        var ny = (oy + t * dy) / radius;
        var nz = (oz + t * dz) / radius;

        var yr = cam.CenterY / r;
        var sin0 = Math.Tanh(yr);
        var cos0 = 1.0 / Math.Cosh(yr);

        // The shader builds n from the latitude and the longitude offset; this undoes it.
        var sinLat = sin0 * nz + cos0 * ny;
        var cosLatCosDlon = cos0 * nz - sin0 * ny;
        sinLat = Math.Clamp(sinLat, -1.0, 1.0);

        var dlon = Math.Atan2(nx, cosLatCosDlon);
        // Mercator northing from the sine of the latitude directly: y = R * atanh(sin lat).
        var limit = Math.PI * r;
        var my = Math.Abs(sinLat) >= 1.0 ? Math.Sign(sinLat) * limit : r * Math.Atanh(sinLat);
        // Wrapped, because the camera's own centre may be anywhere and dlon is measured from it:
        // east of the seam the sum runs past 180 degrees, and a readout saying 190 east is as
        // wrong as the flat pick it replaced.
        var mx = cam.CenterX + dlon * r;
        var world = 2 * limit;
        mx -= Math.Floor((mx + limit) / world) * world;
        return new MPoint(mx, Math.Clamp(my, -limit, limit));
    }

    /// <summary>
    /// The Mercator rectangle bounding everything the camera can see of the globe.
    ///
    /// On the plane the visible ground is the frustum cut by z = 0, and that is what every other
    /// method here returns. On a sphere it is a cap instead, and the two disagree badly at the
    /// resolutions the globe is drawn at: a view wide enough to hold a hemisphere reaches around
    /// the limb in every direction, while the flat quad is simply the screen rectangle laid on
    /// the map and stops wherever its corners fall. Selecting tiles against the quad alone cuts
    /// the planet off with a straight edge part way down, which is what it looked like.
    ///
    /// <para>The cap's half-angle is acos(R / (R + eye height)); its latitude span follows
    /// directly, and its longitude half-width is asin(sin(half-angle) / cos(latitude)), which is
    /// the meridian the cap is tangent to. A cap that swallows a pole spans every longitude.</para>
    ///
    /// <para>The result is clamped to Web Mercator's own limits, so a view across the antimeridian
    /// is cut rather than wrapped: the pyramid has no tiles past 180 degrees and nothing here can
    /// invent them.</para>
    /// </summary>
    public static MPoint[] GetGlobeCapPolygon(this MapCamera cam)
    {
        const double r = GlobeOptions.EarthRadiusMetres;
        const double limit = Math.PI * r;        // Mercator stops where y would run to infinity

        // The cap's half-angle is geometry on the body itself, so it is the body's radius that
        // decides it; r above is Mercator's and stays the earth's whatever world this is.
        var bodyR = cam.Body.RadiusMetres;
        var stretch = cam.UnitsPerMetreAt(cam.CenterY);
        var eyeMetres = cam.Distance / Math.Max(stretch, 1e-9);
        var theta = Math.Acos(Math.Clamp(bodyR / (bodyR + Math.Max(eyeMetres, 1.0)), -1.0, 1.0));

        var lat0 = Math.Atan(Math.Sinh(Math.Clamp(cam.CenterY, -limit, limit) / r));
        var low = lat0 - theta;
        var high = lat0 + theta;

        double halfLon;
        if (high >= Math.PI / 2 || low <= -Math.PI / 2) halfLon = Math.PI;
        else
        {
            var s = Math.Sin(theta) / Math.Max(Math.Cos(lat0), 1e-9);
            halfLon = s >= 1.0 ? Math.PI : Math.Asin(s);
        }

        static double ToMercatorY(double latRadians)
        {
            var lat = Math.Clamp(latRadians, -1.4844222297453322, 1.4844222297453322);   // +-85.051
            return GlobeOptions.EarthRadiusMetres * Math.Log(Math.Tan(Math.PI / 4 + lat / 2));
        }

        var minY = ToMercatorY(low);
        var maxY = ToMercatorY(high);
        // Deliberately not clamped in x, where y is. Latitude genuinely stops at 85 degrees and
        // there is no tile past it; longitude does not stop at 180, it comes round, and
        // TilePyramid moves each tile to the copy nearest the camera. Clamping here cut the
        // planet in half for any view centred on the Pacific.
        var minX = cam.CenterX - halfLon * r;
        var maxX = cam.CenterX + halfLon * r;

        return
        [
            new MPoint(minX, minY), new MPoint(maxX, minY),
            new MPoint(maxX, maxY), new MPoint(minX, maxY),
        ];
    }

    /// <summary>Default ground cap: a multiple of the untilted view height, which keeps tile counts sane.</summary>
    public static double DefaultMaxGroundDistance(this MapCamera cam, double factor = 6.0)
        => Math.Max(cam.Height, 1) * cam.Resolution * factor;

    /// <summary>Axis-aligned bounds of the visible ground, for coarse culling and data fetching.</summary>
    public static MRect GetVisibleExtent(this MapCamera cam, double? maxGroundDistance = null)
    {
        var quad = cam.GetGroundPolygon(maxGroundDistance ?? cam.DefaultMaxGroundDistance());
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var p in quad)
        {
            minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
            minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
        }
        return new MRect(minX, minY, maxX, maxY);
    }
}
