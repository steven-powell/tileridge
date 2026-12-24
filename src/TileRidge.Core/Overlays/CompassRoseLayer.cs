using Mapsui;
using Mapsui.Layers;
using TileRidge.Camera;

namespace TileRidge.Overlays;

/// <summary>
/// A <see cref="CompassRose"/> in a Mapsui map, kept over the middle of the view as the camera
/// moves.
///
/// Worth having as a class rather than a line of sample code because of how Mapsui's
/// <see cref="MemoryLayer"/> works: it walks the sequence given to <see cref="MemoryLayer.Features"/>
/// once, when it is set, and never again. Handing it <c>CompassRose.For(camera)</c> therefore
/// builds a rose where the camera was at that moment and leaves it there -- which looks right
/// until the map is panned, and then the compass is somewhere off the side of the screen.
///
/// So the features are rebuilt here when the view has moved far enough to be worth it. Not every
/// frame: each rebuild throws away the rendered vector tiles, and they are drawn by Mapsui's Skia
/// renderer, which is not free. A third of the rose's own radius is close enough that it never
/// visibly lags and far enough that a slow drag does not re-render continuously.
/// </summary>
public sealed class CompassRoseLayer : IDisposable
{
    private readonly TileRidgeEngine _engine;
    private readonly double _radiusFraction;
    private readonly MemoryLayer _layer;
    private double _builtX, _builtY, _builtResolution;
    private bool _built;
    private bool _disposed;

    /// <param name="engine">The engine whose view the rose follows.</param>
    /// <param name="radiusFraction">Passed straight to <see cref="CompassRose.For"/>.</param>
    public CompassRoseLayer(TileRidgeEngine engine, double radiusFraction = 0.16)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        _radiusFraction = radiusFraction;
        _layer = new MemoryLayer("compass");
        Map = new Map();
        Map.Layers.Add(_layer);
        Rebuild();
        _engine.ViewChanged += OnViewChanged;
    }

    /// <summary>The map to hand to <see cref="TileRidge.Interop.MapsuiVectorSource"/>.</summary>
    public Map Map { get; }

    /// <summary>How many times the rose has been rebuilt. For tests and for curiosity.</summary>
    public int Rebuilds { get; private set; }

    /// <summary>
    /// How far the view centre may move, as a fraction of the rose's radius, before it is rebuilt.
    /// </summary>
    public double MoveTolerance { get; set; } = 1.0 / 3.0;

    /// <summary>How much the resolution may change, as a ratio, before it is rebuilt.</summary>
    public double ZoomTolerance { get; set; } = 0.25;

    private void OnViewChanged(CameraView view)
    {
        if (_disposed) return;

        var radius = _builtResolution * Math.Min(view.WidthPixels, view.HeightPixels) * _radiusFraction;
        var moved = Math.Sqrt((view.CenterX - _builtX) * (view.CenterX - _builtX)
                            + (view.CenterY - _builtY) * (view.CenterY - _builtY));
        var zoomed = _builtResolution <= 0
                   || Math.Abs(view.Resolution - _builtResolution) / _builtResolution > ZoomTolerance;

        if (!_built || zoomed || (radius > 0 && moved > radius * MoveTolerance))
            Rebuild();
    }

    private void Rebuild()
    {
        var camera = _engine.Camera;
        // Materialised here rather than handed over lazily, so that what the layer holds is
        // decided at a moment this class knows about instead of whenever Mapsui happens to walk
        // the sequence.
        _layer.Features = CompassRose.For(camera, _radiusFraction).ToList();
        _builtX = camera.CenterX;
        _builtY = camera.CenterY;
        _builtResolution = camera.Resolution;
        _built = camera.HasSize;
        Rebuilds++;
        _engine.RefreshVectorLayer();
    }

    /// <summary>Stops following the view. The map and its layer are left as they are.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _engine.ViewChanged -= OnViewChanged;
    }
}
