using BruTile;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Tiling;
using Mapsui.Tiling.Layers;
using TileRidge.Camera;
using TileRidge.Tiles;

namespace TileRidge.Interop;

/// <summary>
/// Bridges Mapsui's map model to the GL engine.
///
/// Mapsui's <c>Viewport</c> has centre, resolution, rotation and size but no pitch, so it cannot
/// express a tilted view. The camera is therefore the source of truth and the viewport is a
/// projection of it: round-tripping is exact at pitch 0 and loses only the tilt above that.
/// </summary>
public static class MapsuiInterop
{
    /// <summary>The Mapsui viewport equivalent to this camera. Pitch is not representable and is dropped.</summary>
    public static Viewport ToViewport(this MapCamera camera) =>
        new(camera.CenterX, camera.CenterY, camera.Resolution, camera.Bearing, camera.Width, camera.Height);

    /// <summary>Applies a Mapsui viewport to the camera, leaving pitch and projection untouched.</summary>
    public static void ApplyViewport(this MapCamera camera, Viewport viewport)
    {
        camera.CenterX = viewport.CenterX;
        camera.CenterY = viewport.CenterY;
        camera.Resolution = viewport.Resolution;
        camera.Bearing = viewport.Rotation;
        if (viewport.Width > 0) camera.Width = viewport.Width;
        if (viewport.Height > 0) camera.Height = viewport.Height;
    }

    /// <summary>Wraps the BruTile source behind a Mapsui <see cref="TileLayer"/> for the GL engine.</summary>
    public static ITileByteSource ToByteSource(this TileLayer layer, HttpClient? httpClient = null, string? userAgent = null)
        => new BruTileByteSource(layer.TileSource, httpClient, userAgent);

    /// <summary>Wraps a BruTile source directly.</summary>
    public static ITileByteSource ToByteSource(this ITileSource source, HttpClient? httpClient = null, string? userAgent = null)
        => new BruTileByteSource(source, httpClient, userAgent);

    /// <summary>
    /// Takes the first raster tile layer out of a Mapsui <see cref="Map"/>, so an existing map
    /// configuration can drive the GL view.
    /// Returns null when the map has no tile layer; vector layers are not drawn by this renderer.
    /// </summary>
    public static ITileByteSource? FindTileSource(this Map map, HttpClient? httpClient = null, string? userAgent = null)
    {
        foreach (var layer in map.Layers)
            if (layer is TileLayer tileLayer)
                return tileLayer.ToByteSource(httpClient, userAgent);
        return null;
    }

    /// <summary>Layers in a Mapsui map that this renderer will not draw, so callers can warn rather than silently lose them.</summary>
    public static IReadOnlyList<ILayer> UnsupportedLayers(this Map map) =>
        map.Layers.Where(l => l is not TileLayer).ToList();

    /// <summary>Pushes the camera's state onto a Mapsui map's navigator, keeping a 2D Mapsui view in step.</summary>
    public static void SyncTo(this MapCamera camera, Map map)
    {
        if (!camera.HasSize) return;
        map.Navigator.SetSize(camera.Width, camera.Height);
        map.Navigator.CenterOnAndZoomTo(new MPoint(camera.CenterX, camera.CenterY), camera.Resolution, 0);
        map.Navigator.RotateTo(camera.Bearing, 0);
    }

    /// <summary>A ready-made OpenStreetMap source. The user agent must identify the app, not the person using it.</summary>
    public static ITileByteSource OpenStreetMapSource(string userAgent = "TileRidge/0.1 (+https://github.com/steven-powell/tileridge)")
    {
        var layer = OpenStreetMap.CreateTileLayer(userAgent);
        return new BruTileByteSource(layer.TileSource, userAgent: userAgent);
    }
}
