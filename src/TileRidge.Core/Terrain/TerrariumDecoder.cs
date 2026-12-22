namespace TileRidge.Terrain;

/// <summary>
/// Decodes Terrarium-encoded elevation PNGs, where height is packed across the RGB channels as
/// <c>(R * 256 + G + B / 256) - 32768</c> metres.
///
/// The packing is the reason these tiles must never be mipmapped or filtered as colour: averaging
/// two pixels either side of a 256 m rollover in the red channel produces a spike of roughly
/// 128 m out of nowhere. Decode first, then filter the resulting heights.
/// </summary>
public static class TerrariumDecoder
{
    /// <summary>Height in metres for one Terrarium pixel.</summary>
    public static float DecodePixel(byte r, byte g, byte b)
        => (float)(r * 256.0 + g + b / 256.0 - 32768.0);

    /// <summary>
    /// Decodes a tightly packed RGBA8 buffer to heights in metres, row-major, top row first.
    /// </summary>
    /// <param name="clampBelowSeaLevelTo">
    /// When set, raises anything below this value to it. Terrarium carries ocean *bathymetry*, so
    /// without clamping the North Sea renders as a seabed tens of metres down rather than water;
    /// clamping at 0 also flattens genuine land below sea level, such as Death Valley.
    /// </param>
    public static float[] DecodeRgba(ReadOnlySpan<byte> rgba, int width, int height, float? clampBelowSeaLevelTo = 0f)
    {
        if (width <= 0 || height <= 0) return [];
        var expected = width * height * 4;
        if (rgba.Length < expected)
            throw new ArgumentException($"expected at least {expected} bytes for {width}x{height} RGBA, got {rgba.Length}", nameof(rgba));

        var result = new float[width * height];
        for (int i = 0, p = 0; i < result.Length; i++, p += 4)
        {
            var h = DecodePixel(rgba[p], rgba[p + 1], rgba[p + 2]);
            if (clampBelowSeaLevelTo is { } floorValue && h < floorValue) h = floorValue;
            result[i] = h;
        }
        return result;
    }
}
