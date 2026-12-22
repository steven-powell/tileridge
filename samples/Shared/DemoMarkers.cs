using TileRidge.Camera;
using TileRidge.Scene;

namespace TileRidge.Samples;

/// <summary>
/// The pins the samples drop when you turn markers on.
///
/// Shared by all four heads rather than copied into each: four copies of the same fifteen lines
/// is exactly how the <c>--basemap</c> handling drifted apart, with one head quietly missing a
/// step the others had.
/// </summary>
public static class DemoMarkers
{
    /// <summary>
    /// A pin on every notable place, plus a scatter across whatever is on screen now.
    ///
    /// Both halves earn their place. The notable ones prove a pin stands on the ground the tiles
    /// drew — over Rainier they climb the slope instead of floating at the view centre's height —
    /// and the scattered ones give you something to click wherever you happen to be.
    /// </summary>
    public static IEnumerable<MapMarker> For(MapCamera camera)
    {
        foreach (var place in NotablePlaces.All)
        {
            var (x, y) = place.Center;
            yield return new MapMarker(x, y, place.Name);
        }

        if (!camera.HasSize) yield break;

        // A grid across the visible ground, inset so none sits exactly on the edge.
        var extent = camera.GetVisibleExtent();
        const int across = 4, down = 3;
        for (int iy = 0; iy < down; iy++)
        {
            for (int ix = 0; ix < across; ix++)
            {
                var fx = (ix + 1.0) / (across + 1.0);
                var fy = (iy + 1.0) / (down + 1.0);
                yield return new MapMarker(
                    extent.MinX + extent.Width * fx,
                    extent.MinY + extent.Height * fy,
                    $"pin {iy * across + ix + 1}",
                    Colour: (0.20f, 0.52f, 0.86f));           // blue, to tell them from the named ones
            }
        }
    }
}
