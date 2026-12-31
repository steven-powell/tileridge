using TileRidge.Planets;
using Xunit;

namespace TileRidge.Planets.Tests;

/// <summary>
/// That the sphere a planetarium wraps a body onto has its texture coordinates the right way
/// round, and that the level chosen for it follows from how big the body will be on screen.
///
/// <para>The mesh is checked rather than drawn, because the faults it can have are the ones a
/// picture hides: a seam that wraps instead of repeating is one thin strip of the whole map, and
/// a winding the wrong way round is a sphere lit from the inside - which still looks like a
/// planet until the light moves.</para>
/// </summary>
public class BodyTextureTests
{
    [Fact]
    public void ThePolesAreAtTheTopAndBottomOfTheImage()
    {
        var (positions, uv, _) = BodyTexture.UnitSphere(64);
        // The first vertex is v = 0, which equirectangular puts at the north pole.
        Assert.Equal(0f, uv[1], 5);
        Assert.Equal(1f, positions[2], 4);          // +Z is north
        // The last is v = 1 at the south.
        Assert.Equal(1f, uv[^1], 5);
        Assert.Equal(-1f, positions[^1], 4);
    }

    [Fact]
    public void TheSeamRepeatsRatherThanWrapping()
    {
        const int segments = 32;
        var (positions, uv, _) = BodyTexture.UnitSphere(segments);
        // Somewhere down the middle, the first and last column of one row.
        var row = segments / 4;
        var first = row * (segments + 1);
        var last = first + segments;

        // Same place on the sphere...
        for (var axis = 0; axis < 3; axis++)
            Assert.Equal(positions[first * 3 + axis], positions[last * 3 + axis], 4);
        // ...and deliberately not the same texture coordinate. A single wrapped column would
        // squeeze the entire map into the one strip of triangles between them.
        Assert.Equal(0f, uv[first * 2], 5);
        Assert.Equal(1f, uv[last * 2], 5);
    }

    [Fact]
    public void EveryTriangleFacesOutwards()
    {
        var (positions, _, indices) = BodyTexture.UnitSphere(24);
        var wrongWay = 0;
        for (var i = 0; i + 2 < indices.Length; i += 3)
        {
            var (ax, ay, az) = At(positions, indices[i]);
            var (bx, by, bz) = At(positions, indices[i + 1]);
            var (cx, cy, cz) = At(positions, indices[i + 2]);
            // The face normal, and the outward direction at the centroid of the three.
            var ux = bx - ax; var uy = by - ay; var uz = bz - az;
            var vx = cx - ax; var vy = cy - ay; var vz = cz - az;
            var nx = uy * vz - uz * vy;
            var ny = uz * vx - ux * vz;
            var nz = ux * vy - uy * vx;
            var ox = (ax + bx + cx) / 3; var oy = (ay + by + cy) / 3; var oz = (az + bz + cz) / 3;
            if (nx * ox + ny * oy + nz * oz <= 0) wrongWay++;
        }
        // The two rows of degenerate triangles at the poles have no normal at all; nothing else
        // may face inwards.
        Assert.True(wrongWay <= 48, $"{wrongWay} triangles face inwards");
    }

    [Fact]
    public void ThePixelAtTheMiddleOfTheImageIsLongitudeZeroOnTheEquator()
    {
        var unrolled = new BodyTexture.Unrolled(new byte[16], 4, 2, 0, "");
        // Column 2 of 4 starts the eastern half; its centre is 45 east.
        var (lon, lat) = unrolled.At(2, 1);
        Assert.Equal(45.0, lon, 6);
        Assert.Equal(-45.0, lat, 6);
        // And the far corners are the far corners.
        Assert.Equal(-135.0, unrolled.At(0, 0).Longitude, 6);
        Assert.Equal(45.0, unrolled.At(0, 0).Latitude, 6);
    }

    [Theory]
    // A sphere d pixels across wants about 2d pixels of texture round its equator, and the image
    // is 2^(level+1) * 256 wide. So 256 across is level 0, 512 level 1, and so on.
    [InlineData(100, 0)]
    [InlineData(512, 1)]
    [InlineData(1200, 3)]
    [InlineData(100000, 7)]      // past what Mars publishes: clamped
    public void TheLevelFollowsHowBigTheBodyWillBeOnScreen(double diameterPixels, int expected)
        => Assert.Equal(expected, BodyTexture.LevelFor(PlanetaryBodies.Mars, diameterPixels));

    [Fact]
    public void TheLevelNeverGoesPastWhatTheServicePublished()
    {
        // Io stops at 4, and asking for level 7 gets blank tiles with a 200 beside them.
        foreach (var body in PlanetaryBodies.All)
            Assert.InRange(BodyTexture.LevelFor(body, 1e6), 0, body.Default.MaxLevel);
    }

    private static (double X, double Y, double Z) At(float[] positions, int i)
        => (positions[i * 3], positions[i * 3 + 1], positions[i * 3 + 2]);
}
