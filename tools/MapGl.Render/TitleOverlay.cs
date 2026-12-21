using System.Runtime.InteropServices;
using SkiaSharp;

namespace MapGl.Render;

/// <summary>
/// Puts a place name across the middle of a finished frame.
///
/// Drawn on the processor, into the pixels the card has already handed back, rather than by the
/// renderer. Two reasons, and the first is the one that matters: the same code then runs for
/// every backend, so OpenGL and Vulkan letter a frame identically and neither needs a font atlas,
/// a glyph shader or a second pipeline. The second is that a title belongs to the video rather
/// than to the map — it should not tilt with the ground, scale with the zoom, or be something the
/// interactive control has to carry.
///
/// The buffer is wrapped where it lies, not copied: Skia draws into the very bytes that are about
/// to go to the encoder.
/// </summary>
public static class TitleOverlay
{
    /// <summary>Below this the lettering is invisible and the work is skipped.</summary>
    private const double Threshold = 1.0 / 255.0;

    private static SKTypeface? _typeface;

    /// <summary>
    /// Letters <paramref name="text"/> across the middle of an RGBA frame.
    /// </summary>
    /// <param name="rgba">The frame, 4 bytes a pixel, top row first.</param>
    /// <param name="width">Frame width in pixels.</param>
    /// <param name="height">Frame height in pixels.</param>
    /// <param name="text">What to write.</param>
    /// <param name="opacity">0 for nothing, 1 for solid.</param>
    /// <param name="size">A multiple of the usual lettering size.</param>
    public static void Draw(
        byte[] rgba, int width, int height, string? text, double opacity, double size = 1)
    {
        if (string.IsNullOrWhiteSpace(text) || opacity <= Threshold) return;
        if (width <= 0 || height <= 0) return;
        opacity = Math.Clamp(opacity, 0, 1);
        size = Math.Clamp(size, 0.25, 4);

        var handle = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try
        {
            // The same description SavePng uses, so what is lettered is what is written out.
            var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using var surface = SKSurface.Create(info, handle.AddrOfPinnedObject(), width * 4);
            if (surface is null) return;
            var canvas = surface.Canvas;

            // Sized from the frame rather than fixed, so the same tour file reads the same at
            // 720p and at 4K instead of shrinking to nothing.
            var points = Math.Max(14f, (float)(height * 0.11 * size));
            using var font = new SKFont(Typeface(), points);
            var x = width / 2f;
            // Centred on the middle of the lettering itself. Text sits on its baseline, so
            // putting the baseline at the middle of the frame hangs the words slightly low.
            var metrics = font.Metrics;
            var y = height / 2f - (metrics.Ascent + metrics.Descent) / 2f;

            // Outlined before it is filled. Aerial photography is light over snow and cloud and
            // dark over water and forest, and white lettering alone disappears into the first.
            using var outline = new SKPaint
            {
                Color = new SKColor(0, 0, 0, (byte)Math.Round(165 * opacity)),
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = Math.Max(2f, points * 0.07f),
                StrokeJoin = SKStrokeJoin.Round,
            };
            using var fill = new SKPaint
            {
                Color = new SKColor(255, 255, 255, (byte)Math.Round(242 * opacity)),
                IsAntialias = true,
            };
            canvas.DrawText(text, x, y, SKTextAlign.Center, font, outline);
            canvas.DrawText(text, x, y, SKTextAlign.Center, font, fill);
            canvas.Flush();
        }
        finally { handle.Free(); }
    }

    /// <summary>
    /// The face the lettering is set in.
    ///
    /// Asked for once and kept: resolving a family name goes to the system font list, and doing
    /// that on every frame of a video is work for nothing.
    /// </summary>
    private static SKTypeface Typeface()
    {
        if (_typeface is not null) return _typeface;
        foreach (var family in new[] { "Segoe UI Semibold", "Segoe UI", "Arial", "DejaVu Sans" })
        {
            var face = SKTypeface.FromFamilyName(
                family, SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
            // A family that is not installed does not come back null: it comes back as whatever
            // the system thought was closest, which is usually the default face under another
            // name. Checked by name so the fallback list means something.
            if (face is not null &&
                string.Equals(face.FamilyName, family, StringComparison.OrdinalIgnoreCase))
                return _typeface = face;
            face?.Dispose();
        }
        return _typeface = SKTypeface.Default;
    }

    /// <summary>The face the lettering will actually be set in, for the log.</summary>
    public static string FaceName => Typeface().FamilyName;
}
