using SkiaSharp;

namespace TileRidge.Tiles;

/// <summary>Decodes PNG/JPEG/WebP tile bytes to straight RGBA8 via Skia.</summary>
public static class ImageTileDecoder
{
    public static DecodedTile? Decode(TileKey key, byte[] bytes)
    {
        // A source that made its own pixels hands them over as they are; see RawTile for why.
        if (RawTile.IsRaw(bytes)) return RawTile.TryDecode(key, bytes);
        var (pixels, w, h) = DecodeToRgba(bytes);
        return pixels is null ? null : new DecodedTile { Key = key, Width = w, Height = h, Pixels = pixels };
    }

    /// <summary>
    /// Decodes with alpha premultiplied, for a transparent overlay drawn over the basemap.
    ///
    /// Esri's road tiles store RGB(0,0,0) under every fully transparent pixel. Interpolating that
    /// straight — which linear filtering and mipmapping both do — drags road edges towards black:
    /// a (75,75,71) road pixel next to a clear one lands on (37,37,35) at half coverage, a dark
    /// fringe along every road over bright imagery. Premultiplying makes that interpolation
    /// correct, and the shader composites with base*(1-a) + overlay to match.
    /// </summary>
    public static DecodedTile? DecodePremultiplied(TileKey key, byte[] bytes)
    {
        // Raw pixels are premultiplied already, which is the whole of the difference here.
        if (RawTile.IsRaw(bytes)) return RawTile.TryDecode(key, bytes);
        var (pixels, w, h) = DecodeToRgba(bytes, SKAlphaType.Premul);
        return pixels is null ? null : new DecodedTile { Key = key, Width = w, Height = h, Pixels = pixels };
    }

    /// <summary>
    /// Shared RGBA decode. Elevation tiles go through the very same path before their bytes are
    /// reinterpreted as heights, so any quirk of the codec applies identically to both.
    /// </summary>
    public static (byte[]? Pixels, int Width, int Height) DecodeToRgba(
        byte[] bytes, SKAlphaType alphaType = SKAlphaType.Unpremul)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null) return (null, 0, 0);

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, alphaType);
        if (info.Width <= 0 || info.Height <= 0) return (null, 0, 0);

        var pixels = new byte[info.BytesSize];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            var result = codec.GetPixels(info, handle.AddrOfPinnedObject());
            if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
                return (null, 0, 0);
        }
        finally { handle.Free(); }

        return (pixels, info.Width, info.Height);
    }
}
