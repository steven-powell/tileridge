using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using TileRidge.Camera;
using TileRidge.Planets;

namespace TileRidge.Sample.Planets;

/// <summary>
/// Names on the ground, drawn over the map rather than into it.
///
/// <para>Into it was the other option, through the Mapsui vector layer, which would have draped
/// the names over the terrain and curved them round the globe for nothing - that path already
/// works on all three backends. It is the wrong shape for this: labels are rasterised per tile
/// there, so a name across a tile boundary is cut in half or drawn twice, and the text is tied
/// to the tile's own resolution rather than to the screen's. A planetarium wants names that stay
/// level and legible however the planet is turned.</para>
///
/// <para>So each name is placed by <see cref="SurfaceProjector"/>, which runs the tile shader's
/// own warp forward - the same arithmetic, in double precision - and refuses a point that has
/// gone round the far side. That last part is what a flat projection cannot do: project a crater
/// on the far side of a globe and you get a perfectly plausible screen position on the wrong
/// side of the limb.</para>
/// </summary>
internal sealed class Labels
{
    /// <summary>The look: a thin cyan rule out to a tracked dot, and small letter-spaced capitals.</summary>
    private static readonly Color Ink = Color.FromRgb(140, 240, 255);
    private static readonly SolidColorBrush Line = new(Color.FromArgb(150, 140, 240, 255));
    private static readonly SolidColorBrush Text = new(Color.FromArgb(235, 190, 248, 255));
    private static readonly SolidColorBrush Dim = new(Color.FromArgb(120, 140, 240, 255));
    private static readonly SolidColorBrush Halo = new(Color.FromArgb(110, 0, 20, 30));

    private readonly Canvas _canvas;

    public Labels(Canvas canvas) => _canvas = canvas;

    /// <summary>Whether names are drawn at all.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How many were on screen after the last update, for the status line.</summary>
    public int Count { get; private set; }

    /// <summary>Redraws the names for the camera as it stands.</summary>
    public void Update(MapCamera camera, PlanetaryBody body)
    {
        _canvas.Children.Clear();
        Count = 0;
        if (!Enabled || camera.Width <= 0 || camera.Height <= 0) return;

        var projector = new SurfaceProjector(camera);
        var taken = new List<Rect>();

        // No cap on the way in. Worth sorts largest first, and the loop stops once the frame has
        // as many as it can hold - so what gets named is the biggest things ON SCREEN. Capping
        // first takes the biggest in the band anywhere on the body, and on a close view every one
        // of those is over the horizon: the frame comes back with no names at all and the table
        // looks empty when it is nothing of the kind.
        const int most = 28;
        foreach (var feature in PlanetaryNames.Worth(body, camera.GroundResolution))
        {
            if (Count >= most) break;
            var (x, y, visible) = projector.ToScreenLonLat(feature.Longitude, feature.Latitude);
            if (!visible) continue;
            if (x < 24 || y < 24 || x > camera.Width - 24 || y > camera.Height - 24) continue;

            // The label sits up and to the right of its point, with a rule back to it. Where
            // that would collide with one already placed, try the other three corners before
            // giving up: on a globe the big basins crowd together near the limb.
            var text = Caption(feature);
            var width = text.Length * 6.6 + 16;
            const double height = 17;
            var placed = false;
            foreach (var (dx, dy) in Corners)
            {
                var left = dx > 0 ? x + 14 : x - 14 - width;
                var top = dy > 0 ? y - 14 - height : y + 14;
                var box = new Rect(left - 3, top - 3, width + 6, height + 6);
                if (taken.Any(t => t.Intersects(box))) continue;
                taken.Add(box);
                Draw(x, y, left, top, width, height, text, feature);
                placed = true;
                break;
            }
            if (placed) Count++;
        }
    }

    private static readonly (int X, int Y)[] Corners = [(1, 1), (-1, 1), (1, -1), (-1, -1)];

    private static string Caption(PlanetaryFeature feature) => feature.Name.ToUpperInvariant();

    private void Draw(double x, double y, double left, double top, double width, double height,
        string text, PlanetaryFeature feature)
    {
        // The tracked point: a small open ring, not a filled pin. A planetarium marks a place
        // without covering it.
        var ring = new Ellipse
        {
            Width = 9, Height = 9,
            Stroke = Line, StrokeThickness = 1.1,
        };
        Canvas.SetLeft(ring, x - 4.5);
        Canvas.SetTop(ring, y - 4.5);
        _canvas.Children.Add(ring);

        // The rule runs from the ring to the near corner of the caption, then along under it.
        var elbowX = left < x ? left + width : left;
        var elbowY = top + height * 0.5;
        _canvas.Children.Add(new Polyline
        {
            Points = [new Point(x, y), new Point(elbowX, elbowY)],
            Stroke = Dim,
            StrokeThickness = 1,
        });
        _canvas.Children.Add(new Rectangle
        {
            Width = width, Height = height,
            Fill = Halo,
            Stroke = new SolidColorBrush(Color.FromArgb(60, Ink.R, Ink.G, Ink.B)),
            StrokeThickness = 0.8,
            [Canvas.LeftProperty] = left,
            [Canvas.TopProperty] = top,
        });

        var block = new TextBlock
        {
            Text = text,
            Foreground = Text,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 10.5,
            LetterSpacing = 1.2,
            Margin = new Thickness(7, 1, 7, 0),
        };
        ToolTip.SetTip(block, $"{feature.Name} — {feature.Kind}, {feature.DiameterKm:N0} km across");
        Canvas.SetLeft(block, left);
        Canvas.SetTop(block, top);
        _canvas.Children.Add(block);
    }
}
