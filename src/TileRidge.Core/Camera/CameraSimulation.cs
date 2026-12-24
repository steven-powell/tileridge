using TileRidge.Scene;
using TileRidge.Terrain;

namespace TileRidge.Camera;

/// <summary>
/// Where a real camera stands and what it is pointed at: a pole-mounted security camera, a
/// drone, a window. Everything is about the camera itself rather than about the map, which is
/// the difference between this and <see cref="MapCamera"/>.
/// </summary>
/// <param name="X">Where it stands, EPSG:3857.</param>
/// <param name="Y">Where it stands, EPSG:3857.</param>
/// <param name="HeightMetres">How far it is above the ground directly beneath it.</param>
/// <param name="BearingDegrees">Which way it faces, clockwise from north.</param>
/// <param name="TiltDegrees">
/// How far it is tilted below the horizon. 0 looks level at the horizon and 90 looks straight
/// down — the opposite sense to <see cref="MapCamera.Pitch"/>, which is measured from
/// straight-down, because that is how anyone actually mounting a camera describes it.
/// </param>
/// <param name="FieldOfViewDegrees">The vertical angle it takes in.</param>
/// <param name="RangeMetres">How far out it is worth showing, for drawing its field of view.</param>
public readonly record struct MapCameraPose(
    double X,
    double Y,
    double HeightMetres,
    double BearingDegrees,
    double TiltDegrees,
    double FieldOfViewDegrees = 55,
    double RangeMetres = 80);

/// <summary>
/// Turns a camera standing somewhere into a map view of what it sees, and into the wedge on the
/// ground that shows an operator where it is looking.
///
/// <para>This is the piece an NVR needs: a second map control pointed by
/// <see cref="Apply"/> shows roughly what the camera's own picture would be, while the first
/// shows the camera and its field of view from above.</para>
///
/// <para><b>Roughly.</b> It is the map's geometry seen from the camera's position, not the
/// camera's picture: no lens distortion, no exposure, and only what the map actually holds —
/// terrain, imagery, extruded buildings. Anything the map does not know about is not in the
/// way, so a view blocked in life by a fence or a tree the data has no record of is clear
/// here.</para>
/// </summary>
public static class CameraSimulation
{
    /// <summary>
    /// Points a map camera at what the pose sees, by solving for the look-at point and scale
    /// that put the eye exactly where the real camera stands.
    ///
    /// <para><see cref="MapCamera"/> is described by where it looks rather than where it is, so
    /// this works backwards: the distance to the look-at point comes from the eye height and
    /// the tilt, the scale from that distance and the field of view, and the look-at point from
    /// stepping that far along the bearing.</para>
    /// </summary>
    /// <param name="camera">The view to point. Its width and height must already be set.</param>
    /// <param name="pose">Where the camera is and what it is pointed at.</param>
    /// <param name="groundMetres">
    /// Ground elevation under the camera, in metres. Pass what
    /// <c>TileRidgeEngine.GroundMetresAt</c> gives, or zero where the terrain is flat.
    /// </param>
    public static void Apply(MapCamera camera, in MapCameraPose pose, double groundMetres = 0)
    {
        ArgumentNullException.ThrowIfNull(camera);

        camera.Projection = ProjectionMode.Perspective;
        camera.FieldOfView = pose.FieldOfViewDegrees;
        // Negated, and not by accident. MapCamera.Bearing turns the view anticlockwise — at 90
        // the eye sits east of what it looks at, so the view faces west — while a camera's
        // bearing is a compass heading. The convention is older than this file and the bearing
        // slider, the tour files and SetBearing all rest on it, so the conversion belongs here.
        camera.Bearing = -pose.BearingDegrees;

        // A pose's tilt is measured down from the horizon; a map camera's pitch is measured from
        // straight down. They are the same angle from opposite ends, and getting this the wrong
        // way round points a camera at the sky.
        var pitch = 90.0 - pose.TiltDegrees;
        // Let the ceiling do its work rather than reaching past it: at 90 the eye lies in the
        // ground plane, and past that it is underground.
        camera.MaxPitch = MapCamera.PitchCeiling;
        camera.Pitch = Math.Clamp(pitch, 0, MapCamera.PitchCeiling);

        // How far the eye is from what it looks at, given it has to end up this far up. The
        // clamped pitch, not the asked-for one, or a camera asked to look at the horizon would
        // be placed for a tilt it is not actually drawing at.
        var usedPitch = DegToRad(camera.Pitch);
        var cos = Math.Cos(usedPitch);
        var height = Math.Max(pose.HeightMetres, 0.01);
        // Near the horizon the cosine goes to nothing and the distance to infinity, so the
        // look-at point is held to something a map can actually draw.
        var distance = Math.Clamp(height / Math.Max(cos, 1e-3), 1.0, 2.0e7);

        var unitsPerMetre = MercatorElevation.UnitsPerMetre(pose.Y);
        var distanceUnits = distance * unitsPerMetre;

        // Where it is looking, stepped out along the bearing from where it stands.
        var b = DegToRad(pose.BearingDegrees);
        var sin = Math.Sin(usedPitch);
        camera.CenterX = pose.X + distanceUnits * sin * Math.Sin(b);
        camera.CenterY = pose.Y + distanceUnits * sin * Math.Cos(b);
        camera.GroundHeight = groundMetres * unitsPerMetre;

        // And the scale that makes the eye land exactly that far back: MapCamera.Distance is
        // (Height * Resolution / 2) / tan(fov/2), so this inverts it.
        var pixels = camera.Height > 0 ? camera.Height : 1;
        camera.Resolution = distanceUnits * 2.0 * Math.Tan(DegToRad(camera.FieldOfView) * 0.5) / pixels;
    }

    /// <summary>
    /// The wedge of ground the camera can see, as shapes for the operator's map.
    ///
    /// <para>Flat on the ground and translucent, so what is underneath still reads. Drawn from
    /// the camera's horizontal field of view, which is the vertical one widened by the aspect
    /// ratio of the picture — a wide screen sees wider, and a wedge drawn from the vertical
    /// angle alone is noticeably too narrow.</para>
    ///
    /// <para><b>Several shapes, not one.</b> A draped shape is flat between the points that
    /// were draped, so a single fan of triangles running the whole length of the wedge sinks
    /// under rising ground and most of it disappears — measured: the fill died about a fifth of
    /// the way out. The wedge is cut into bands short enough to follow the terrain, with the
    /// outline as a separate line subdivided the same way.</para>
    /// </summary>
    /// <param name="pose">The camera.</param>
    /// <param name="aspectRatio">Width over height of the camera's picture. 16:9 is 1.78.</param>
    /// <param name="colour">What to fill it with, alpha included.</param>
    /// <param name="segments">How many points around the far edge. More is rounder.</param>
    /// <param name="bandMetres">
    /// How long a band may be before it is split. Shorter follows the ground more closely and
    /// costs another shape.
    /// </param>
    public static IReadOnlyList<MapShape> ViewCone(
        in MapCameraPose pose,
        double aspectRatio = 16.0 / 9.0,
        ShapeColour? colour = null,
        int segments = 16,
        double bandMetres = 20)
    {
        var fill = colour ?? new ShapeColour(1f, 0.85f, 0.35f, 0.22f);
        var unitsPerMetre = MercatorElevation.UnitsPerMetre(pose.Y);
        var rangeMetres = Math.Max(pose.RangeMetres, 1);
        var reach = rangeMetres * unitsPerMetre;

        // Horizontal from vertical: tan(h/2) = tan(v/2) * aspect. Held below a half-turn,
        // because a cone of more than 360 degrees is not a cone.
        var halfVertical = DegToRad(pose.FieldOfViewDegrees) * 0.5;
        var halfHorizontal = Math.Atan(Math.Tan(halfVertical) * Math.Max(aspectRatio, 0.01));
        halfHorizontal = Math.Min(halfHorizontal, DegToRad(179));

        var b = DegToRad(pose.BearingDegrees);
        var bands = Math.Clamp((int)Math.Ceiling(rangeMetres / Math.Max(bandMetres, 1)), 1, 24);
        // The drape is flat between any two points, not only between two bands, so the far arc
        // is split by the same rule. A wide lens reaching four hundred metres has an outer edge
        // over five hundred metres long, and sixteen steps of that is thirty metres a step.
        var arcMetres = rangeMetres * 2 * halfHorizontal;
        var steps = Math.Clamp(
            Math.Max(segments, (int)Math.Ceiling(arcMetres / Math.Max(bandMetres, 1))), 2, 96);

        // Counter-clockwise, which is what the ear-clipping triangulator assumes; compass
        // angles run clockwise in map space, so each arc is walked from one edge back.
        // Copied out of the in-parameter, which a local function may not capture.
        double originX = pose.X, originY = pose.Y;
        Mapsui.MPoint At(double angle, double radius) =>
            new(originX + radius * Math.Sin(angle), originY + radius * Math.Cos(angle));

        var shapes = new List<MapShape>(bands + 1);
        for (var band = 0; band < bands; band++)
        {
            var inner = reach * band / bands;
            var outer = reach * (band + 1) / bands;
            var ring = new List<Mapsui.MPoint>();
            for (var i = 0; i <= steps; i++)
                ring.Add(At(b + halfHorizontal - 2 * halfHorizontal * i / steps, outer));
            if (band == 0) ring.Add(new Mapsui.MPoint(originX, originY));
            else
                for (var i = steps; i >= 0; i--)
                    ring.Add(At(b + halfHorizontal - 2 * halfHorizontal * i / steps, inner));

            shapes.Add(new MapShape
            {
                Id = $"camera view {band}",
                Kind = ShapeKind.Polygon,
                Points = ring,
                Fill = fill,
                // No outline on a band, or every seam between them draws as a line.
                Stroke = null,
            });
        }

        // The outline, subdivided along its straight edges for the same reason the fill is.
        var edge = new List<Mapsui.MPoint> { new(originX, originY) };
        for (var band = 1; band <= bands; band++)
            edge.Add(At(b - halfHorizontal, reach * band / bands));
        for (var i = 0; i <= steps; i++)
            edge.Add(At(b - halfHorizontal + 2 * halfHorizontal * i / steps, reach));
        for (var band = bands - 1; band >= 0; band--)
            edge.Add(At(b + halfHorizontal, reach * band / bands));

        shapes.Add(new MapShape
        {
            Id = "camera view edge",
            Kind = ShapeKind.Polyline,
            Points = edge,
            Stroke = new ShapeColour(fill.R, fill.G, fill.B, Math.Min(1f, fill.A * 3f)),
            StrokeWidthPixels = 2,
        });
        return shapes;
    }

    private static double DegToRad(double d) => d * Math.PI / 180.0;
}
