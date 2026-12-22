using TileRidge.Terrain;
using TileRidge.Tiles;
using Xunit;

namespace TileRidge.Tests;

public class TerrariumDecoderTests
{
    [Theory]
    // (R*256 + G + B/256) - 32768
    [InlineData(128, 0, 0, 0.0)]            // the zero point
    [InlineData(128, 10, 0, 10.0)]
    [InlineData(127, 170, 0, -86.0)]        // Death Valley
    [InlineData(145, 48, 0, 4400.0)]        // a Rainier-like summit
    [InlineData(128, 0, 128, 0.5)]          // the blue channel is the fractional metre
    public void DecodePixel_MatchesTheTerrariumFormula(byte r, byte g, byte b, double expected)
        => Assert.Equal(expected, TerrariumDecoder.DecodePixel(r, g, b), 3);

    [Fact]
    public void DecodePixel_IsContinuousAcrossA256MetreRollover()
    {
        // 255 m and 256 m sit either side of a red-channel carry. Averaging the *encoded* bytes
        // here would read as roughly -128 m, which is why these tiles must never be mipmapped.
        var below = TerrariumDecoder.DecodePixel(128, 255, 0);
        var above = TerrariumDecoder.DecodePixel(129, 0, 0);
        Assert.Equal(255.0, below, 3);
        Assert.Equal(256.0, above, 3);
        Assert.Equal(1.0, above - below, 3);

        var naiveByteAverage = TerrariumDecoder.DecodePixel(
            (byte)((128 + 129) / 2), (byte)((255 + 0) / 2), 0);
        Assert.True(Math.Abs(naiveByteAverage - 255.5) > 100,
            "this guards the premise: averaging encoded bytes must be badly wrong, not harmless");
    }

    [Fact]
    public void DecodeRgba_ClampsBathymetryToSeaLevelByDefault()
    {
        // one pixel at -46 m (North Sea seabed), one at +100 m
        byte[] rgba = [127, 210, 0, 255, 128, 100, 0, 255];
        var clamped = TerrariumDecoder.DecodeRgba(rgba, 2, 1);
        Assert.Equal(0f, clamped[0]);
        Assert.Equal(100f, clamped[1], 3);

        var raw = TerrariumDecoder.DecodeRgba(rgba, 2, 1, clampBelowSeaLevelTo: null);
        Assert.Equal(-46f, raw[0], 3);
    }

    [Fact]
    public void DecodeRgba_RejectsAShortBuffer_RatherThanReadingPastIt()
        => Assert.Throws<ArgumentException>(() => TerrariumDecoder.DecodeRgba(new byte[4], 2, 2));
}

public class HeightTileTests
{
    private static HeightTile Grid(params float[] h) => new()
    { Key = new TileKey(0, 0, 0), Width = 2, Height = 2, Heights = h };

    [Fact]
    public void Sample_AtPixelCentres_ReturnsExactValues()
    {
        var t = Grid(0, 100, 200, 300);
        Assert.Equal(0f, t.Sample(0.25, 0.25), 2);     // centre of pixel (0,0)
        Assert.Equal(100f, t.Sample(0.75, 0.25), 2);   // centre of pixel (1,0)
        Assert.Equal(200f, t.Sample(0.25, 0.75), 2);
        Assert.Equal(300f, t.Sample(0.75, 0.75), 2);
    }

    [Fact]
    public void Sample_BetweenCentres_Interpolates()
    {
        var t = Grid(0, 100, 0, 100);
        Assert.Equal(50f, t.Sample(0.5, 0.25), 2);
    }

    [Fact]
    public void Sample_ClampsAtTheEdges_RatherThanWrapping()
    {
        var t = Grid(10, 20, 30, 40);
        Assert.Equal(10f, t.Sample(0.0, 0.0), 2);
        Assert.Equal(40f, t.Sample(1.0, 1.0), 2);
    }

    [Fact]
    public void ComputeRange_FindsMinAndMax()
    {
        var t = Grid(5, -3, 99, 0);
        t.ComputeRange();
        Assert.Equal(-3f, t.Min);
        Assert.Equal(99f, t.Max);
    }
}
