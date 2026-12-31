using TileRidge.Geo;

namespace TileRidge.Camera;

/// <summary>
/// Where a point of ground lands on the screen, whether the ground is a plane, a sphere, or part
/// way between the two.
///
/// <para><see cref="GroundProjector"/> answers for the plane and is what tile selection uses. It
/// is wrong on a globe by the whole of the warp - over a hemisphere, by most of the frame - and
/// anything that has to agree with what was <i>drawn</i> needs the warp too: a label on a crater,
/// a leader line to a landing site, a pick made from the other direction.</para>
///
/// <para>This runs the tile vertex shader's own warp forward, in double precision, from the same
/// three numbers the shader is handed. If the warp ever changes, this changes with it - which is
/// why the arithmetic here is written to mirror the shader line for line rather than to be
/// tidier than it.</para>
///
/// <para>The visibility it reports is <b>not</b> the plane's "in front of the eye" test. On a
/// sphere, half of every point you can name is behind the planet, and projecting those gives
/// perfectly plausible screen positions on the wrong side of the limb. The test is whether the
/// surface at that point faces the eye.</para>
/// </summary>
public readonly struct SurfaceProjector
{
    private readonly GroundProjector _plane;
    private readonly double _blend, _radius, _yr0, _invR;
    private readonly double _sin0, _cos0;
    private readonly double _centreX, _centreY;
    private readonly double _eyeX, _eyeY, _eyeZ;

    public SurfaceProjector(MapCamera camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        _plane = new GroundProjector(camera);
        _blend = camera.GlobeBlend;
        _centreX = camera.CenterX;
        _centreY = camera.CenterY;

        const double r = GlobeOptions.EarthRadiusMetres;
        _invR = 1.0 / r;
        _yr0 = camera.CenterY * _invR;
        // The body's radius, not Mercator's: r above is the projection's and is the earth's on
        // every world; the sphere drawn is this one's.
        _radius = camera.GlobeRadiusUnits;
        _sin0 = Math.Tanh(_yr0);
        _cos0 = 1.0 / Math.Cosh(_yr0);

        var (ex, ey, ez) = camera.Eye;
        // The eye in the same frame the warp builds its positions in: measured from the view
        // centre, with the ground plane at z = 0.
        _eyeX = ex - camera.CenterX;
        _eyeY = ey - camera.CenterY;
        _eyeZ = ez;
    }

    /// <summary>Whether the ground is curved at all. On a plane this is the ordinary projector.</summary>
    public bool Curved => _blend > 0;

    /// <summary>
    /// Screen position of a point of ground, with <c>Visible</c> false when it is behind the eye
    /// or - on a globe - round the far side.
    /// </summary>
    /// <param name="worldX">Mercator easting.</param>
    /// <param name="worldY">Mercator northing.</param>
    /// <param name="heightUnits">Height above the reference surface, in map units.</param>
    public (double X, double Y, bool Visible) ToScreen(double worldX, double worldY, double heightUnits = 0)
    {
        if (_blend <= 0) return _plane.ToScreen(worldX, worldY, heightUnits);

        // Flat position, measured from the view centre, exactly as the shader's `world` is.
        var fx = worldX - _centreX;
        var fy = worldY - _centreY;

        var (nx, ny, nz) = NormalAt(fx, fy);

        // pos = mix(flat, radius * (n - up) + n * h, blend), the shader's own line.
        var gx = _radius * nx + nx * heightUnits;
        var gy = _radius * ny + ny * heightUnits;
        var gz = _radius * (nz - 1.0) + nz * heightUnits;

        var px = fx + (gx - fx) * _blend;
        var py = fy + (gy - fy) * _blend;
        var pz = heightUnits + (gz - heightUnits) * _blend;

        // Facing the eye? Only once the ground is actually round; part way through the morph the
        // far side has not folded away yet and hiding it early would pop.
        if (_blend >= 1.0)
        {
            var toEyeX = _eyeX - px;
            var toEyeY = _eyeY - py;
            var toEyeZ = _eyeZ - pz;
            if (nx * toEyeX + ny * toEyeY + nz * toEyeZ <= 0) return (0, 0, false);
        }

        return _plane.ToScreen(_centreX + px, _centreY + py, pz);
    }

    /// <summary>Convenience for a longitude and latitude in degrees.</summary>
    public (double X, double Y, bool Visible) ToScreenLonLat(double longitude, double latitude, double heightUnits = 0)
    {
        var p = GeoJson.ToMercator(longitude, latitude);
        return ToScreen(p.X, p.Y, heightUnits);
    }

    /// <summary>
    /// The unit normal of the sphere at a point, in the view centre's tangent frame: east +X,
    /// north +Y, up +Z. This is the shader's <c>n</c>.
    /// </summary>
    private (double X, double Y, double Z) NormalAt(double flatX, double flatY)
    {
        var yr = _yr0 + flatY * _invR;
        var dlon = flatX * _invR;
        var sinp = Math.Tanh(yr);
        var cosp = 1.0 / Math.Cosh(yr);
        // The same pole snap the shader does, so a label at 85 degrees sits where the ground does.
        if (Math.Abs(yr) > 3.14059)
        {
            sinp = Math.Sign(yr);
            cosp = 0.0;
        }
        var cd = Math.Cos(dlon);
        var sd = Math.Sin(dlon);
        return (cosp * sd,
                _cos0 * sinp - _sin0 * cosp * cd,
                _sin0 * sinp + _cos0 * cosp * cd);
    }
}
