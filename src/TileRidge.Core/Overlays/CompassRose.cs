using Mapsui;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Styles;
using NetTopologySuite.Geometries;
using TileRidge.Camera;

namespace TileRidge.Overlays;

/// <summary>
/// A compass rose as Mapsui features, to put in a Mapsui layer this engine then composites onto
/// the ground.
///
/// Painted on the ground rather than fixed to the screen, on purpose. A rose drawn in map units
/// turns with the bearing and leans with the pitch, so its north arrow keeps pointing north
/// however the camera is moved, and one that has drifted off centre because the view moved is
/// still telling the truth -- which is not so for anything drawn in screen space and left stale.
///
/// Three of Mapsui's style renderers do the drawing: <see cref="VectorStyle"/> for the filled
/// points and the rings, <see cref="LabelStyle"/> for the cardinal letters, and
/// <see cref="SymbolStyle"/> for the hub.
/// </summary>
public static class CompassRose
{
    private static readonly GeometryFactory Factory = new();

    // The classic rose: eight points, the cardinals long and the intercardinals short, each split
    // down its own axis so one half catches the light and the other does not.
    private const double IntercardinalLength = 0.60;
    private const double CardinalWidth = 0.085;
    private const double IntercardinalWidth = 0.060;
    private const double InnerRing = 0.66;

    // Translucent on purpose: this sits over a map someone is reading, and a solid rose would
    // blot out the middle of it.
    private const int Opacity = 205;
    private static readonly Color Light = new(248, 249, 252, Opacity);
    private static readonly Color Dark = new(46, 58, 78, Opacity);
    private static readonly Color NorthLight = new(228, 72, 62, Opacity);
    private static readonly Color NorthDark = new(150, 34, 30, Opacity);
    private static readonly Color RingInk = new(28, 36, 50, 190);

    /// <summary>
    /// A compass rose centred on the ground the camera is looking at.
    /// </summary>
    /// <param name="camera">The camera the rose is centred on and sized from.</param>
    /// <param name="radiusFraction">
    /// The rose's radius as a fraction of the shorter side of the window, measured at the view
    /// centre. The letters sit a little outside it, so much over a fifth runs them off the frame.
    /// </param>
    public static IEnumerable<IFeature> For(MapCamera camera, double radiusFraction = 0.16)
    {
        ArgumentNullException.ThrowIfNull(camera);
        if (!camera.HasSize) yield break;
        if (radiusFraction <= 0) yield break;

        var cx = camera.CenterX;
        var cy = camera.CenterY;

        // From the resolution at the view centre, not from the visible ground. A tilted view
        // reaches the horizon, so its extent is tens of kilometres across and a rose sized from
        // it would swell to cover the world as the camera leans over. The resolution at the
        // centre is what the rose is actually drawn at, whatever the pitch.
        //
        // That is a size in pixels, but it is turned into map units once, here, and the geometry
        // that comes out is in map units like any other. Nothing downstream measures pixels, so
        // the tile level this is rasterised at cannot change how big the rose is on the ground.
        var radius = camera.Resolution * Math.Min(camera.Width, camera.Height) * radiusFraction;
        if (radius <= 0) yield break;

        foreach (var ring in Rings(cx, cy, radius)) yield return ring;
        foreach (var point in Points(cx, cy, radius)) yield return point;

        // The hub, through Mapsui's symbol renderer.
        var hub = new PointFeature(cx, cy);
        hub.Styles.Add(new SymbolStyle
        {
            SymbolScale = 0.45,
            Fill = new Brush(Dark),
            Outline = new Pen(Light, 2),
        });
        yield return hub;

        foreach (var letter in Letters(cx, cy, radius)) yield return letter;
    }

    // Two circles: the rim the cardinal points reach, and the one the short points reach.
    private static IEnumerable<IFeature> Rings(double cx, double cy, double radius)
    {
        foreach (var (scale, width) in new[] { (1.0, 3.0), (InnerRing, 1.5) })
        {
            var coords = new Coordinate[65];
            for (var i = 0; i < 64; i++)
            {
                var a = i * Math.PI * 2 / 64;
                coords[i] = new Coordinate(cx + Math.Sin(a) * radius * scale,
                                           cy + Math.Cos(a) * radius * scale);
            }
            coords[64] = coords[0];

            var ring = new GeometryFeature(Factory.CreateLineString(coords));
            ring.Styles.Add(new VectorStyle { Line = new Pen(RingInk, width), Fill = null, Outline = null });
            yield return ring;
        }
    }

    // Each point is a kite from the hub to the rim, halved along its own axis. North is red so the
    // rose says which way north is at a glance and not only after reading a letter.
    private static IEnumerable<IFeature> Points(double cx, double cy, double radius)
    {
        for (var i = 0; i < 8; i++)
        {
            var cardinal = i % 2 == 0;
            var bearing = i * Math.PI / 4;
            var length = radius * (cardinal ? 1.0 : IntercardinalLength);
            var halfWidth = radius * (cardinal ? CardinalWidth : IntercardinalWidth);

            // Map units: north is +y, east is +x, so a compass bearing b runs (sin b, cos b).
            var tipX = cx + Math.Sin(bearing) * length;
            var tipY = cy + Math.Cos(bearing) * length;
            var sideX = Math.Sin(bearing + Math.PI / 2) * halfWidth;
            var sideY = Math.Cos(bearing + Math.PI / 2) * halfWidth;

            var north = i == 0;
            var lit = north ? NorthLight : Light;
            var unlit = north ? NorthDark : Dark;

            // The half the light falls on is the one anticlockwise of the axis, for all eight, so
            // the rose reads as one object lit from one side rather than eight unrelated kites.
            yield return Half(cx, cy, tipX, tipY, cx + sideX, cy + sideY, lit);
            yield return Half(cx, cy, cx - sideX, cy - sideY, tipX, tipY, unlit);
        }
    }

    private static GeometryFeature Half(double cx, double cy,
                                        double ax, double ay, double bx, double by, Color fill)
    {
        var shell = Factory.CreateLinearRing(
        [
            new Coordinate(cx, cy),
            new Coordinate(ax, ay),
            new Coordinate(bx, by),
            new Coordinate(cx, cy),
        ]);
        var face = new GeometryFeature(Factory.CreatePolygon(shell));
        face.Styles.Add(new VectorStyle
        {
            Fill = new Brush(fill),
            Outline = new Pen(RingInk, 1),
            Line = null,
        });
        return face;
    }

    private static IEnumerable<IFeature> Letters(double cx, double cy, double radius)
    {
        string[] names = ["N", "E", "S", "W"];
        for (var i = 0; i < names.Length; i++)
        {
            var bearing = i * Math.PI / 2;
            var at = radius * 1.17;
            var point = new PointFeature(cx + Math.Sin(bearing) * at, cy + Math.Cos(bearing) * at);
            point.Styles.Add(new LabelStyle
            {
                Text = names[i],
                ForeColor = i == 0 ? NorthLight : Light,
                BackColor = new Brush(new Color(18, 24, 34, 190)),
                Halo = new Pen(new Color(0, 0, 0, 160), 2),
                Font = new Font { Size = 15, Bold = true },
                HorizontalAlignment = LabelStyle.HorizontalAlignmentEnum.Center,
                VerticalAlignment = LabelStyle.VerticalAlignmentEnum.Center,
            });
            yield return point;
        }
    }
}
