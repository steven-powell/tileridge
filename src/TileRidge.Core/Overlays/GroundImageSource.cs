using BruTile;
using BruTile.Predefined;
using SkiaSharp;
using TileRidge.Tiles;

namespace TileRidge.Overlays;

/// <summary>
/// Pictures pinned to the ground, served as tiles.
///
/// <para>This is a tile source, not a new kind of layer, and that is the whole design. Handed to
/// <see cref="TileRidgeEngine.SetVectorSource"/> it goes through the same path the basemap and
/// the road overlay already take, so it is draped over the terrain, cut to the right level of
/// detail, cached, evicted and drawn on all three backends without a line of new graphics code.
/// It is drawn last, on top of the basemap and the roads.</para>
///
/// <code>
/// var overlay = new GroundImageSource();
/// overlay.Add(GroundImage.FromFile("drone.jpg", west, south, east, north));
/// engine.SetVectorSource(overlay);
/// </code>
///
/// <para>To draw pictures and Mapsui's own vector layers at the same time, put both through
/// <see cref="CompositeTileSource"/>: there is one slot, and it takes one source.</para>
/// </summary>
public sealed class GroundImageSource : ITileByteSource, ITileSourceChanges, IDisposable
{
    private readonly List<GroundImage> _images = [];
    private readonly Lock _gate = new();
    private bool _disposed;

    public GroundImageSource(ITileSchema? schema = null)
        => Schema = schema ?? new GlobalSphericalMercator();

    /// <inheritdoc/>
    public ITileSchema Schema { get; }

    /// <inheritdoc/>
    public string Name => "Ground images";

    /// <summary>Raised when the pictures change, so the engine can throw away the tiles it drew.</summary>
    public event Action? Changed;

    /// <summary>How many tiles have been drawn, for the frame statistics.</summary>
    public long RenderCount { get; private set; }

    /// <summary>How many of those no picture reached, and so were never uploaded.</summary>
    public long EmptyCount { get; private set; }

    public IReadOnlyList<GroundImage> Images
    {
        get { lock (_gate) return [.. _images]; }
    }

    public void Add(GroundImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        lock (_gate) _images.Add(image);
        Changed?.Invoke();
    }

    public void AddRange(IEnumerable<GroundImage> images)
    {
        ArgumentNullException.ThrowIfNull(images);
        lock (_gate) _images.AddRange(images);
        Changed?.Invoke();
    }

    public bool Remove(GroundImage image)
    {
        bool removed;
        lock (_gate) removed = _images.Remove(image);
        if (removed) Changed?.Invoke();
        return removed;
    }

    /// <summary>Removes every picture with this id. Returns how many went.</summary>
    public int RemoveById(string id)
    {
        int removed;
        lock (_gate) removed = _images.RemoveAll(i => i.Id == id);
        if (removed > 0) Changed?.Invoke();
        return removed;
    }

    public void Clear()
    {
        bool any;
        lock (_gate) { any = _images.Count > 0; _images.Clear(); }
        if (any) Changed?.Invoke();
    }

    /// <summary>Say so after changing an opacity or a visibility, which this cannot see.</summary>
    public void Invalidate() => Changed?.Invoke();

    /// <inheritdoc/>
    public Task<byte[]?> GetTileAsync(TileInfo tileInfo, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tileInfo);
        if (_disposed) return Task.FromResult<byte[]?>(null);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Render(tileInfo));
    }

    private byte[]? Render(TileInfo info)
    {
        var extent = info.Extent;
        var level = info.Index.Level;
        var width = Schema.GetTileWidth(level);
        var height = Schema.GetTileHeight(level);
        if (width <= 0 || height <= 0) return null;
        if (extent.MaxX <= extent.MinX || extent.MaxY <= extent.MinY) return null;

        // Only the pictures that reach this tile, in the order they are to be drawn.
        List<GroundImage> here;
        lock (_gate)
        {
            here = _images
                .Where(i => i.Visible && i.Opacity > 0.002f && Overlaps(i.Bounds, extent))
                .OrderBy(i => i.ZOrder)
                .ToList();
        }
        if (here.Count == 0) { EmptyCount++; return null; }

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface is null) return null;
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        var drew = false;
        foreach (var image in here)
        {
            // Where this tile's pixels are in the world, and where the picture's corners land in
            // them. North is up on the ground and down the image, so y flips.
            var sx = width / (extent.MaxX - extent.MinX);
            var sy = height / (extent.MaxY - extent.MinY);
            var dst = new SKPoint[4];
            for (var i = 0; i < 4; i++)
                dst[i] = new SKPoint(
                    (float)((image.Corners[i].X - extent.MinX) * sx),
                    (float)((extent.MaxY - image.Corners[i].Y) * sy));

            var w = image.Image.Width;
            var h = image.Image.Height;
            SKPoint[] src =
            [
                new(0, 0), new(w, 0), new(w, h), new(0, h),
            ];
            if (!Homography.TryBuild(src, dst, out var matrix)) continue;

            canvas.Save();
            canvas.Concat(in matrix);
            var alpha = (byte)Math.Clamp(image.Opacity * 255f, 0f, 255f);
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha(alpha) };
            canvas.DrawImage(image.Image, 0, 0,
                             new SKSamplingOptions(SKCubicResampler.Mitchell), paint);
            canvas.Restore();
            drew = true;
        }

        RenderCount++;
        if (!drew) { EmptyCount++; return null; }

        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        var bytes = data?.ToArray();
        if (bytes is null || bytes.Length == 0) { EmptyCount++; return null; }
        return bytes;
    }

    private static bool Overlaps(Mapsui.MRect bounds, Extent extent)
        => bounds.MaxX > extent.MinX && bounds.MinX < extent.MaxX
        && bounds.MaxY > extent.MinY && bounds.MinY < extent.MaxY;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        List<GroundImage> images;
        lock (_gate) { images = [.. _images]; _images.Clear(); }
        foreach (var image in images) image.Dispose();
    }
}
