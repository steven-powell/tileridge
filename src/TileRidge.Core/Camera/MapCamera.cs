using System.Numerics;
using TileRidge.Terrain;

namespace TileRidge.Camera;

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
    public double CenterX { get => _centerX; set { _centerX = value; HoldInsideBounds(); } }
    public double CenterY { get => _centerY; set { _centerY = value; HoldInsideBounds(); } }
    private double _centerX, _centerY;

    /// <summary>Projected metres per device-independent pixel at the centre of the view.</summary>
    public double Resolution { get => _resolution; set { _resolution = value; HoldInsideBounds(); } }
    private double _resolution = 156543.033928;

    /// <summary>
    /// A rectangle the map is held inside — one city, one region — or null for the whole world.
    ///
    /// Two things follow from setting it. The view cannot be panned or zoomed so that it looks
    /// outside the rectangle, and no tile outside it is selected or requested, so past the edge
    /// is empty rather than more map.
    ///
    /// <para>What is held inside is the view as it would be face-on: the rectangle covered at
    /// this resolution by the width and height of the viewport. At a tilt the ground runs away
    /// towards the horizon and some of it lies beyond the edge, drawn as background. Holding the
    /// whole tilted footprint inside instead would mean barely being able to move at 60 degrees,
    /// where the far edge of the view is kilometres past the near one.</para>
    ///
    /// <para>Clamping happens here rather than at the places that pan and zoom, because there
    /// are a dozen of those — the drag, the wheel, the animator, the search, the perspective
    /// presets and every sample — and a limit enforced anywhere else has a way of being walked
    /// around. The pitch limit in this class was defeated exactly once that way.</para>
    /// </summary>
    public MapBounds? Bounds
    {
        get => _bounds;
        set
        {
            // Refused here rather than stored and tripped over later. A rectangle with no area -
            // the same corner twice, or the corners the wrong way round - leaves the clamp below
            // with a lower bound above its upper one, and Math.Clamp throws on that. Stored, it
            // would throw on the next camera move instead: on the next drag, the next wheel
            // notch, the next frame that sets the viewport size. The caller would see a map that
            // had stopped working somewhere a long way from the line that broke it.
            if (value is { } b && !b.IsUsable)
                throw new ArgumentException(
                    $"bounds ({b.MinLongitude}, {b.MinLatitude}) to ({b.MaxLongitude}, {b.MaxLatitude}) "
                    + "cannot hold a camera: they need finite corners the right way round, with at "
                    + "least a metre of ground between them, and latitudes inside the poles.",
                    nameof(value));

            _bounds = value;
            HoldInsideBounds();
            BoundsChanged?.Invoke();
        }
    }
    private MapBounds? _bounds;

    /// <summary>
    /// Raised when <see cref="Bounds"/> is set, so the engine can ask for a frame.
    ///
    /// Only this property, not the centre and the resolution: those are moved by the drag and
    /// the wheel, which are already in the middle of asking for a frame, and firing on every
    /// step of a drag would be a thousand requests a second. Bounds is set once by an
    /// application that then expects the map to be somewhere else — and on a host that draws
    /// only when asked it was not, which is what driving the browser head found.
    /// </summary>
    internal Action? BoundsChanged { get; set; }

    /// <summary>
    /// Pulls the centre and the resolution back inside <see cref="Bounds"/>.
    ///
    /// Run from every setter that can move the view, including Width and Height: the viewport
    /// size decides how much ground the view covers, and the renderer sets it every frame, so a
    /// resolution that was legal in a small window is not in a large one.
    /// </summary>
    private void HoldInsideBounds()
    {
        if (_bounds is not { } b) return;
        var (minX, minY, maxX, maxY) = b.ToProjected();
        var spanX = Math.Max(maxX - minX, 1e-6);
        var spanY = Math.Max(maxY - minY, 1e-6);

        // Zoomed out far enough to see past the rectangle is the same thing as being outside it.
        var fit = Math.Min(spanX / Math.Max(Width, 1), spanY / Math.Max(Height, 1));
        if (_resolution > fit) _resolution = fit;

        var halfX = Math.Min(_resolution * Width / 2, spanX / 2);
        var halfY = Math.Min(_resolution * Height / 2, spanY / 2);
        // Clamp against the middle when the rectangle is narrower than the view rather than
        // against a lower bound above its upper one, which is what Math.Clamp throws on. The
        // setter refuses a degenerate rectangle outright, so this is belt and braces - but this
        // method runs from every setter that can move the view, Width and Height included, and
        // an exception from one of those surfaces during a drag rather than at the call that
        // caused it.
        _centerX = Clamped(_centerX, minX + halfX, maxX - halfX, (minX + maxX) / 2);
        _centerY = Clamped(_centerY, minY + halfY, maxY - halfY, (minY + maxY) / 2);

        static double Clamped(double value, double low, double high, double middle)
            => low <= high ? Math.Clamp(value, low, high) : middle;
    }

    /// <summary>Map rotation (bearing) in degrees, clockwise. Matches Mapsui's <c>Viewport.Rotation</c>.</summary>
    public double Bearing { get; set; }

    /// <summary>Viewport size in device-independent pixels.</summary>
    public double Width { get => _width; set { _width = value; HoldInsideBounds(); } }
    public double Height { get => _height; set { _height = value; HoldInsideBounds(); } }
    private double _width = 1, _height = 1;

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
    ///
    /// <para>Clamped to <see cref="MaxPitch"/>, which defaults to 60. The horizon enters the
    /// frame at <c>90 - FieldOfView / 2</c>, which is 67.5 degrees at the default 45 degree
    /// lens; past that part of the view is sky, and an application that does not draw one would
    /// show the background colour there. Raise the cap, and turn <c>Sky</c> on, to look out at
    /// the horizon. At the 85 degree ceiling the horizon sits about 5 degrees above centre.</para>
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

    private GlobeOptions? _globe;

    /// <summary>
    /// Tells the camera which globe settings govern it, so that it can work out for itself how
    /// far the ground under it has curved. Set once by the engine that owns both.
    ///
    /// <para>A camera built on its own has no globe and behaves exactly as it always did:
    /// <see cref="EffectivePitch"/> is <see cref="Pitch"/>, and nothing here costs anything.</para>
    /// </summary>
    internal void CurveOnto(GlobeOptions globe) => _globe = globe;

    private TileRidge.Geo.MapBody _body = TileRidge.Geo.MapBody.Earth;

    /// <summary>
    /// Which world this camera is over. The earth unless an engine says otherwise, and the only
    /// thing it changes is what a metre means - see <see cref="TileRidge.Geo.MapBody"/>.
    /// </summary>
    public TileRidge.Geo.MapBody Body => _body;

    /// <summary>Tells the camera which world it is over. Set once by the engine that owns both.</summary>
    internal void Orbit(TileRidge.Geo.MapBody body) => _body = body ?? TileRidge.Geo.MapBody.Earth;

    /// <summary>
    /// How many map units one real metre occupies at a given northing, on whichever body this
    /// camera is over.
    ///
    /// <para>Every conversion between the body's metres and the map's units goes through here
    /// rather than through <see cref="MercatorElevation"/> directly, so that none of them can be
    /// left behind on the earth when the camera moves to another world.</para>
    /// </summary>
    public double UnitsPerMetreAt(double worldY) => MercatorElevation.UnitsPerMetre(worldY, _body.UnitScale);

    /// <summary>
    /// Metres of ground to a pixel at the view centre: <see cref="Resolution"/> with Mercator's
    /// sec(latitude) stretch taken back out. This is the scale the globe's own thresholds are in.
    /// </summary>
    public double GroundResolution => Resolution / UnitsPerMetreAt(CenterY);

    /// <summary>
    /// The radius, in map units, of the sphere the ground curves onto - the one number that
    /// decides how big the planet is on screen.
    ///
    /// <para>Here rather than spelled out at each call site because there are two radii in this
    /// renderer and they are easy to confuse. Mercator's is the earth's on every body, since the
    /// projection is defined that way; this one is the body's own, carrying the stretch at the
    /// view centre so that the warp leaves the middle of the view exactly where it was. The two
    /// are the same number on the earth, which is precisely why using the wrong one is invisible
    /// until somebody looks at another planet - and then the globe is <see cref="TileRidge.Geo.MapBody.UnitScale"/>
    /// times the wrong size.</para>
    /// </summary>
    public double GlobeRadiusUnits => _body.RadiusMetres * UnitsPerMetreAt(CenterY);

    /// <summary>How far the ground has curved onto a sphere at this resolution: 0 flat, 1 round.</summary>
    public double GlobeBlend => _globe is null ? 0.0 : _globe.BlendAt(GroundResolution);

    /// <summary>
    /// How much of the tilt the globe has taken away: 0 leaves <see cref="Pitch"/> alone, 1
    /// levels the view completely.
    ///
    /// <para>Shaped by <see cref="GlobeOptions.LevellingAt"/>, which spreads it evenly across
    /// the wheel rather than evenly across the resolution. Zero whenever
    /// <see cref="GlobeOptions.LevelTheView"/> is off, which is how the backend comparison still
    /// gets a tilted globe to look at.</para>
    /// </summary>
    public double GlobeLevelling => _globe is null ? 0.0 : _globe.LevellingAt(GroundResolution);

    /// <summary>
    /// The tilt the frame is actually drawn with, which is <see cref="Pitch"/> everywhere except
    /// on a globe.
    ///
    /// <para>A sphere seen from a tilted camera sits off to one side of the frame with its near
    /// limb cut off, which is not a view of a planet; levelling the camera as the ground rolls
    /// up puts the earth in the middle of the frame where it belongs. <see cref="Pitch"/> keeps
    /// the tilt that was asked for throughout - nothing overwrites it - so coming back down to a
    /// city returns to the view that was left. That is the whole of the memory: there is no
    /// stored copy to get out of step, because this is a function of the camera's own state and
    /// is recomputed at every read, including between frames and inside a drag.</para>
    ///
    /// <para>Every piece of geometry works from this: the eye, the view matrix, the projection,
    /// and the footprint that tile selection is driven by. <see cref="Pitch"/> is what a slider,
    /// a saved pose or a recorded tour reads and writes.</para>
    /// </summary>
    public double EffectivePitch => _pitch * (1.0 - GlobeLevelling);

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
            var p = DegToRad(EffectivePitch);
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
        var up = EffectivePitch < 1e-6 ? northOnScreen : Vector3.UnitZ;

        return Matrix4x4.CreateLookAt(eye, target, up);
    }

    /// <summary>Projection matrix. Near/far are derived from the tilt so the ground never clips.</summary>
    public Matrix4x4 GetProjectionMatrix()
    {
        var d = Distance;
        if (Projection == ProjectionMode.Orthographic || EffectivePitch < 1e-9)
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
        var p = DegToRad(EffectivePitch);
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
