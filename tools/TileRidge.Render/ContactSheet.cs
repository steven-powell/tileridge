using System.Runtime.InteropServices;
using SkiaSharp;

namespace TileRidge.Render;

/// <summary>
/// One picture of many frames, for judging a flight without watching it.
///
/// Composing a flight is a loop of aim, render, look, adjust. Most of the cost of that loop is
/// the looking: a tour is minutes of video, the thing being judged is a second of one leg, and a
/// video player is a poor instrument for comparing a leg's start with its end. A grid of stills,
/// each labelled with the frame it came from, answers "does this leg point at the right thing
/// all the way through" in one glance and gives the frame number to go back to.
///
/// Frames are scaled as they arrive rather than kept whole: a tour at 1280x720 is a third of a
/// gigabyte of frames, and the sheet only ever shows them small.
/// </summary>
public sealed class ContactSheet : IDisposable
{
    private readonly List<(SKBitmap Image, string Caption)> _cells = [];
    private readonly int _columns;
    private readonly int _cellWidth;

    public ContactSheet(int columns = 4, int cellWidth = 420)
    {
        _columns = Math.Max(1, columns);
        _cellWidth = Math.Max(64, cellWidth);
    }

    public int Count => _cells.Count;

    /// <summary>Adds one frame, scaled down, with a caption written across its bottom.</summary>
    public void Add(byte[] rgba, int width, int height, string caption)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (width <= 0 || height <= 0) return;

        var cellHeight = Math.Max(1, (int)Math.Round(_cellWidth * (double)height / width));
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var handle = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        var cell = new SKBitmap(new SKImageInfo(_cellWidth, cellHeight, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        try
        {
            using var full = new SKBitmap();
            full.InstallPixels(info, handle.AddrOfPinnedObject(), width * 4);
            using var surface = SKSurface.Create(cell.Info, cell.GetPixels(), cell.RowBytes);
            var canvas = surface.Canvas;
            using var paint = new SKPaint { IsAntialias = true };
            canvas.DrawBitmap(full, new SKRect(0, 0, _cellWidth, cellHeight),
                              new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);

            using var font = new SKFont(SKTypeface.Default, Math.Max(10f, _cellWidth * 0.038f));
            using var shadow = new SKPaint
            {
                Color = new SKColor(0, 0, 0, 190), IsAntialias = true,
                Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(2f, font.Size * 0.22f),
                StrokeJoin = SKStrokeJoin.Round,
            };
            using var ink = new SKPaint { Color = new SKColor(255, 255, 255, 235), IsAntialias = true };
            var y = cellHeight - font.Size * 0.5f;
            canvas.DrawText(caption, font.Size * 0.4f, y, SKTextAlign.Left, font, shadow);
            canvas.DrawText(caption, font.Size * 0.4f, y, SKTextAlign.Left, font, ink);
            canvas.Flush();
        }
        finally { handle.Free(); }

        _cells.Add((cell, caption));
    }

    /// <summary>Writes the grid. Does nothing if no frame was ever added.</summary>
    public bool Save(string path)
    {
        if (_cells.Count == 0) return false;
        var cellWidth = _cells[0].Image.Width;
        var cellHeight = _cells.Max(c => c.Image.Height);
        var columns = Math.Min(_columns, _cells.Count);
        var rows = (_cells.Count + columns - 1) / columns;

        using var surface = SKSurface.Create(new SKImageInfo(
            cellWidth * columns, cellHeight * rows, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(18, 20, 24));
        for (var i = 0; i < _cells.Count; i++)
            canvas.DrawBitmap(_cells[i].Image,
                              new SKPoint((i % columns) * cellWidth, (i / columns) * cellHeight),
                              new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
        canvas.Flush();

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 92);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        using var file = File.Create(path);
        data.SaveTo(file);
        return true;
    }

    public void Dispose()
    {
        foreach (var (image, _) in _cells) image.Dispose();
        _cells.Clear();
    }
}
