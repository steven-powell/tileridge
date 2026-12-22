using Mapsui;
using Mapsui.Layers;
using Mapsui.Styles;
using TileRidge.Camera;

namespace TileRidge.Samples;

/// <summary>
/// The Mapsui vector features the samples show when you turn the vector layer on.
///
/// Styled with Mapsui's own <see cref="SymbolStyle"/> and <see cref="LabelStyle"/>, which this
/// engine does not reimplement: they exist to prove that Mapsui's style renderers reach the map
/// rather than to look like anything in particular.
///
/// Deliberately no geometry package. A polygon would mean NetTopologySuite, and the browser head
/// would carry it in its download for the sake of a demonstration; symbols and labels go through
/// the same renderers and prove the same thing.
/// </summary>
public static class DemoVectorFeatures
{
    /// <summary>A ring of labelled markers across whatever ground is on screen now.</summary>
    public static IEnumerable<IFeature> For(MapCamera camera)
    {
        if (!camera.HasSize) yield break;

        var extent = camera.GetVisibleExtent();
        var cx = (extent.MinX + extent.MaxX) / 2;
        var cy = (extent.MinY + extent.MaxY) / 2;
        var radius = Math.Min(extent.MaxX - extent.MinX, extent.MaxY - extent.MinY) * 0.22;

        string[] names = ["North", "North-east", "South-east", "South", "South-west", "North-west"];
        for (var i = 0; i < names.Length; i++)
        {
            var angle = Math.PI / 2 - i * Math.PI * 2 / names.Length;
            var point = new PointFeature(cx + Math.Cos(angle) * radius, cy + Math.Sin(angle) * radius);
            point.Styles.Add(new SymbolStyle
            {
                SymbolScale = 1.6,
                Fill = new Brush(new Color(220, 40, 40, 200)),
                Outline = new Pen(Color.White, 2),
            });
            point.Styles.Add(new LabelStyle
            {
                Text = names[i],
                ForeColor = Color.White,
                BackColor = new Brush(new Color(0, 0, 0, 180)),
                Offset = new Offset(0, 18),
            });
            yield return point;
        }

        var centre = new PointFeature(cx, cy);
        centre.Styles.Add(new LabelStyle
        {
            Text = "Mapsui vector layer",
            ForeColor = Color.White,
            BackColor = new Brush(new Color(0, 90, 190, 220)),
            Font = new Font { Size = 16, Bold = true },
        });
        yield return centre;
    }
}
