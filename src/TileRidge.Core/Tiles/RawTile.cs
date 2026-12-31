namespace TileRidge.Tiles;

/// <summary>
/// Tile bytes that are already pixels, behind a four-byte mark.
///
/// <para>A tile source normally answers with a PNG or a JPEG because that is what came off a
/// server. A source that <i>made</i> the pixels itself - a field of numbers, a reprojection of
/// somebody else's tiles - would otherwise have to encode them only for the next line of code to
/// decode them again. This is the way past that: the same <see cref="ITileByteSource"/> contract,
/// the same cache, the same eviction and the same coarse-ancestor borrowing, with the codec left
/// out of the middle.</para>
///
/// <para>The mark is checked rather than sniffed. A PNG does begin with a byte no text starts
/// with, so sniffing would work today, but a tile whose first four pixels happened to spell the
/// magic would be a bad afternoon, and the check costs four comparisons.</para>
///
/// <para>Pixels are RGBA8, row-major from the top-left, and premultiplied - which is what every
/// overlay path in the engine expects, and is the same thing as straight RGBA wherever alpha is
/// 255, as it is for an opaque basemap.</para>
/// </summary>
public static class RawTile
{
    /// <summary>The mark that says these bytes are already pixels.</summary>
    public static ReadOnlySpan<byte> Magic => "TRG1"u8;

    /// <summary>Bytes of header before the pixels: the mark, then width and height as little-endian shorts.</summary>
    public const int HeaderBytes = 8;

    /// <summary>How many bytes a tile of this size takes, header included.</summary>
    public static int SizeOf(int width, int height) => HeaderBytes + width * height * 4;

    /// <summary>Writes the header into the front of a buffer sized by <see cref="SizeOf"/>.</summary>
    public static void WriteHeader(byte[] bytes, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        Magic.CopyTo(bytes);
        bytes[4] = (byte)(width & 0xFF);
        bytes[5] = (byte)(width >> 8);
        bytes[6] = (byte)(height & 0xFF);
        bytes[7] = (byte)(height >> 8);
    }

    /// <summary>Whether these bytes carry the mark, and so are pixels rather than an image.</summary>
    public static bool IsRaw(byte[]? bytes)
        => bytes is not null && bytes.Length >= HeaderBytes
           && bytes[0] == Magic[0] && bytes[1] == Magic[1] && bytes[2] == Magic[2] && bytes[3] == Magic[3];

    /// <summary>
    /// Reads marked bytes into a tile, or returns null if they are not marked or do not hold as
    /// many pixels as their own header claims.
    /// </summary>
    public static DecodedTile? TryDecode(TileKey key, byte[]? bytes)
    {
        if (!IsRaw(bytes)) return null;
        var width = bytes![4] | (bytes[5] << 8);
        var height = bytes[6] | (bytes[7] << 8);
        if (width <= 0 || height <= 0 || bytes.Length != SizeOf(width, height)) return null;
        var pixels = new byte[width * height * 4];
        Array.Copy(bytes, HeaderBytes, pixels, 0, pixels.Length);
        return new DecodedTile { Key = key, Width = width, Height = height, Pixels = pixels };
    }
}
