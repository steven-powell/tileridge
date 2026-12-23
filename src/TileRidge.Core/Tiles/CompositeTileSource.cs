using BruTile;

namespace TileRidge.Tiles;

/// <summary>
/// A tile source that reports when what it would draw has changed.
///
/// Implemented by sources whose content is held in memory and can be edited - ground images, a
/// Mapsui map whose layers come and go. The engine subscribes when such a source is handed to it,
/// so adding a picture shows up without the caller having to remember to say so.
/// </summary>
public interface ITileSourceChanges
{
    event Action? Changed;
}

/// <summary>
/// Several sources drawn one over another into a single tile, first at the bottom.
///
/// There is one overlay slot and one vector slot, and each takes one source. An application that
/// wants a drone photograph and its own Mapsui layers on the map at once puts both through here.
///
/// <code>
/// engine.SetVectorSource(new CompositeTileSource(groundImages, mapsuiLayers));
/// </code>
/// </summary>
public sealed class CompositeTileSource : ITileByteSource, ITileSourceChanges, IDisposable
{
    private readonly ITileByteSource[] _sources;
    private bool _disposed;

    public CompositeTileSource(params ITileByteSource[] sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Length == 0)
            throw new ArgumentException("A composite needs at least one source.", nameof(sources));
        if (Array.Exists(sources, s => s is null))
            throw new ArgumentException("A composite cannot hold a null source.", nameof(sources));
        _sources = [.. sources];
        foreach (var source in _sources)
            if (source is ITileSourceChanges changing) changing.Changed += Raise;
    }

    /// <summary>The first source's grid. Every layer is looked up by the same keys, so they share one.</summary>
    public ITileSchema Schema => _sources[0].Schema;

    public string Name => string.Join(" + ", Array.ConvertAll(_sources, s => s.Name));

    public event Action? Changed;

    private void Raise() => Changed?.Invoke();

    public async Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tileInfo);
        if (_disposed) return null;

        // One pass, keeping whatever each source returned. A source with nothing on this tile
        // returns null, which is the common case and costs nothing.
        List<byte[]>? layers = null;
        foreach (var source in _sources)
        {
            var bytes = await source.GetTileAsync(tileInfo, cancellationToken).ConfigureAwait(false);
            if (bytes is { Length: > 0 }) (layers ??= []).Add(bytes);
        }
        if (layers is null) return null;
        if (layers.Count == 1) return layers[0];
        return Flatten(layers, tileInfo);
    }

    private byte[]? Flatten(List<byte[]> layers, TileInfo info)
    {
        var width = Schema.GetTileWidth(info.Index.Level);
        var height = Schema.GetTileHeight(info.Index.Level);
        if (width <= 0 || height <= 0) return layers[^1];

        using var surface = SkiaSharp.SKSurface.Create(
            new SkiaSharp.SKImageInfo(width, height, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul));
        if (surface is null) return layers[^1];
        surface.Canvas.Clear(SkiaSharp.SKColors.Transparent);
        foreach (var bytes in layers)
        {
            using var image = SkiaSharp.SKImage.FromEncodedData(bytes);
            if (image is null) continue;
            surface.Canvas.DrawImage(image, new SkiaSharp.SKRect(0, 0, width, height),
                                     new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear));
        }
        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return data?.ToArray() ?? layers[^1];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var source in _sources)
        {
            if (source is ITileSourceChanges changing) changing.Changed -= Raise;
            if (source is IDisposable d) d.Dispose();
        }
    }
}
