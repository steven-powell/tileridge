using BruTile;
using BruTile.Predefined;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Rendering;
using Mapsui.Rendering.Skia;
using SkiaSharp;
using TileRidge.Tiles;

namespace TileRidge.Interop;

/// <summary>
/// Mapsui's own vector layers, drawn by Mapsui's own Skia renderer and handed to this renderer as
/// tiles.
///
/// Everything a <c>TileLayer</c> holds is raster already and goes down the ordinary path. Anything
/// else — a <c>MemoryLayer</c> of geometry, a shapefile, labels, symbols — is styled by Mapsui's
/// style renderers, which this project does not reimplement. So they are asked for the same tiles
/// the basemap is asking for, rendered into transparent PNGs, and composited in the same draw pass
/// as any other raster layer. Everything that follows — the cache, the eviction, the per-tile level
/// of detail, draping on terrain — is then shared with the basemap, for free.
///
/// <code>
/// engine.SetVectorSource(new MapsuiVectorSource(existingMapsuiMap));
/// </code>
///
/// Two consequences are worth knowing before relying on it. The tiles are flat raster, so labels
/// and symbols drape on the terrain and lean towards the horizon exactly as the road overlay's do;
/// upright screen-facing text would need vector text, which this renderer does not draw. And a tile
/// costs a Skia render rather than an HTTP fetch, so a view asks for far fewer of them than the
/// basemap does and they are cached on the same terms.
/// </summary>
public sealed class MapsuiVectorSource : ITileByteSource, IDisposable
{
    private readonly Func<IEnumerable<ILayer>> _layers;
    private readonly MapRenderer _renderer = new();
    private readonly RenderService _render = new();

    // Mapsui's renderer and its render service hold mutable caches, and the loader calls this from
    // whatever thread the pool gives it. One at a time, therefore.
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    private readonly int _gutter;
    private bool _disposed;

    /// <summary>
    /// Draws the layers of <paramref name="map"/> that this renderer does not draw itself — the
    /// same list <see cref="MapsuiInterop.UnsupportedLayers"/> returns. The list is read per tile,
    /// so a layer added later is drawn into tiles rendered after it; tiles already rendered, and
    /// tiles already found to be empty, are not revisited until
    /// <see cref="TileRidgeEngine.RefreshVectorLayer"/> is called.
    /// </summary>
    /// <param name="map">The Mapsui map whose vector layers should be drawn.</param>
    /// <param name="schema">
    /// The tile grid to render on. It has to be the basemap's, because tile selection runs once
    /// against the basemap and every other raster layer is looked up by the same keys. The default
    /// is the ordinary 256-pixel EPSG:3857 quadtree, which is what every source here uses.
    /// </param>
    /// <param name="gutterPixels">
    /// How far outside the tile to render before cropping back, for a style that paints beyond
    /// what it is asked for. None by default: Mapsui draws whatever reaches the viewport wherever
    /// a feature's anchor is, so a label or a symbol straddling a seam comes out the same either
    /// way, and a gutter of 32 costs half as much again in pixels to render.
    /// </param>
    public MapsuiVectorSource(Map map, ITileSchema? schema = null, int gutterPixels = 0)
        : this(() => map.UnsupportedLayers(), schema, gutterPixels)
    {
        ArgumentNullException.ThrowIfNull(map);
    }

    /// <summary>Draws exactly these layers, whatever they are.</summary>
    public MapsuiVectorSource(IEnumerable<ILayer> layers, ITileSchema? schema = null, int gutterPixels = 0)
        : this(() => layers, schema, gutterPixels)
    {
        ArgumentNullException.ThrowIfNull(layers);
    }

    private MapsuiVectorSource(Func<IEnumerable<ILayer>> layers, ITileSchema? schema, int gutterPixels)
    {
        _layers = layers;
        Schema = schema ?? new GlobalSphericalMercator();
        _gutter = Math.Clamp(gutterPixels, 0, 256);
    }

    /// <inheritdoc/>
    public ITileSchema Schema { get; }

    /// <inheritdoc/>
    public string Name => "Mapsui vector layers";

    /// <summary>How many tiles have been rendered, for the frame statistics.</summary>
    public long RenderCount { get; private set; }

    /// <summary>How many of those came back with nothing on them, and so were never uploaded.</summary>
    public long EmptyCount { get; private set; }

    /// <inheritdoc/>
    public async Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tileInfo);
        if (_disposed) return null;

        var layers = _layers().Where(l => l.Enabled).ToList();
        if (layers.Count == 0) return null;

        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Render(tileInfo, layers);
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    private byte[]? Render(TileInfo info, List<ILayer> layers)
    {
        var extent = info.Extent;
        var level = info.Index.Level;
        var width = Schema.GetTileWidth(level);
        var height = Schema.GetTileHeight(level);
        if (width <= 0 || height <= 0) return null;

        var unitsPerPixel = (extent.MaxX - extent.MinX) / width;
        if (unitsPerPixel <= 0 || double.IsNaN(unitsPerPixel)) return null;

        // Same centre and the same scale, on a canvas a gutter wider all round when one is asked
        // for, so a style that paints beyond its own extent is not cut off at the seam.
        var viewport = new Viewport(
            (extent.MinX + extent.MaxX) / 2,
            (extent.MinY + extent.MaxY) / 2,
            unitsPerPixel,
            rotation: 0,
            width + 2 * _gutter,
            height + 2 * _gutter);

        using var stream = _renderer.RenderToBitmapStream(viewport, layers, _render, background: null);
        RenderCount++;
        if (stream is null || stream.Length == 0) { EmptyCount++; return null; }

        using var rendered = SKBitmap.Decode(stream.ToArray());
        if (rendered is null) { EmptyCount++; return null; }

        if (_gutter == 0) return Encode(rendered);

        using var cropped = new SKBitmap(width, height, rendered.ColorType, rendered.AlphaType);
        if (!rendered.ExtractSubset(cropped, new SKRectI(_gutter, _gutter, _gutter + width, _gutter + height)))
            return null;

        return Encode(cropped);
    }

    // A tile with nothing on it is the common case once a vector layer covers only part of a view,
    // and uploading a transparent texture for one would cost a slot in the cache and a draw every
    // frame for as long as it stayed there.
    private byte[]? Encode(SKBitmap bitmap)
    {
        if (IsBlank(bitmap)) { EmptyCount++; return null; }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data?.ToArray();
    }

    private static bool IsBlank(SKBitmap bitmap)
    {
        var pixels = bitmap.Pixels;
        for (var i = 0; i < pixels.Length; i++)
            if (pixels[i].Alpha > 2) return false;
        return true;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _render.Dispose();
        _oneAtATime.Dispose();
    }
}
