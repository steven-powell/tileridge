using System.Runtime.InteropServices;
using SkiaSharp;

namespace TileRidge.Render;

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

    /// <summary>
    /// Writes the credits along the bottom of a frame.
    ///
    /// Off unless asked for. A video is often cut into something that carries its credits
    /// elsewhere, and burning them in is a decision about the finished thing rather than about
    /// the render — but when the frames are the finished thing, the attribution has nowhere else
    /// to go, because nothing downstream of a raw frame stream can add any.
    ///
    /// Sized to fit: a credit line is sixty or eighty characters and a preview frame is three
    /// hundred pixels wide, so the size comes down until the line fits rather than running off
    /// both ends.
    /// </summary>
    public static void DrawCredits(byte[] rgba, int width, int height, string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || width <= 0 || height <= 0) return;

        var handle = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try
        {
            var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using var surface = SKSurface.Create(info, handle.AddrOfPinnedObject(), width * 4);
            if (surface is null) return;

            var margin = Math.Max(4f, height * 0.018f);
            var room = width - margin * 2;
            var points = Math.Max(7f, (float)(height * 0.022));
            using var font = new SKFont(Typeface(), points);

            // One credit to a line. Four sources joined end to end is a hundred and seventy
            // characters, which does not fit a preview frame at any size worth reading, and
            // the string already separates them.
            var lines = text.Split("  |  ", StringSplitOptions.RemoveEmptyEntries)
                            .Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            if (lines.Length == 0) return;
            // Then shrink until the longest of them fits, with a floor: smaller than this is not
            // a credit, it is a smudge.
            for (var i = 0; i < 16 && font.Size > 6f && lines.Max(l => font.MeasureText(l)) > room; i++)
                font.Size = Math.Max(6f, font.Size * 0.92f);

            using var shadow = new SKPaint
            {
                Color = new SKColor(0, 0, 0, 170), IsAntialias = true,
                Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1.5f, font.Size * 0.3f),
                StrokeJoin = SKStrokeJoin.Round,
            };
            using var ink = new SKPaint { Color = new SKColor(255, 255, 255, 205), IsAntialias = true };
            var step = font.Spacing;
            var y = height - margin - font.Metrics.Descent;
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                surface.Canvas.DrawText(lines[i], width - margin, y, SKTextAlign.Right, font, shadow);
                surface.Canvas.DrawText(lines[i], width - margin, y, SKTextAlign.Right, font, ink);
                y -= step;
            }
            surface.Canvas.Flush();
        }
        finally { handle.Free(); }
    }

    /// <summary>
    /// Mixes <paramref name="over"/> into <paramref name="frame"/>, for a dissolve between legs.
    ///
    /// What this is, exactly: the last frame of the leg being left, held still and faded out over
    /// the first moments of the next one. A true cross-dissolve would need both legs drawn at
    /// once, and the two are a continent apart with their own tiles, their own terrain and often
    /// their own basemap — the renderer can be in one place at a time. Over a third of a second
    /// a held frame and a live one are not told apart; over two seconds they are, which is why
    /// the default is short.
    /// </summary>
    public static void Dissolve(byte[] frame, byte[] over, double amount)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(over);
        if (over.Length != frame.Length) return;
        if (amount <= Threshold) return;
        if (amount >= 1 - Threshold) { over.CopyTo(frame, 0); return; }

        var weight = (int)Math.Round(amount * 256);
        for (var i = 0; i < frame.Length; i += 4)
        {
            frame[i] = (byte)((frame[i] * (256 - weight) + over[i] * weight) >> 8);
            frame[i + 1] = (byte)((frame[i + 1] * (256 - weight) + over[i + 1] * weight) >> 8);
            frame[i + 2] = (byte)((frame[i + 2] * (256 - weight) + over[i + 2] * weight) >> 8);
            // Alpha is left alone: every frame is opaque and must stay so.
        }
    }
}
