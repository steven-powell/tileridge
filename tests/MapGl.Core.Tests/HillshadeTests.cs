using MapGl.Terrain;
using MapGl.Tiles;
using Xunit;

namespace MapGl.Tests;

/// <summary>
/// Relief shading is driven by a per-vertex slope stored with the heights, not by a normal baked
/// at build time. That choice is what lets exaggeration and strength stay draw-time uniforms, and
/// it puts the burden on these numbers being right in the units the shader expects:
/// metres of rise per unit of tile, with u east and v north.
/// </summary>
public class TerrainSlopeTests
{
    private const int Size = 16;

    /// <summary>A tile rising <paramref name="metresPerPixel"/> per pixel towards the east.</summary>
    private static HeightTile RisingEast(float metresPerPixel)
    {
        var h = new float[Size * Size];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                h[y * Size + x] = x * metresPerPixel;
        return new HeightTile { Key = new TileKey(8, 0, 0), Width = Size, Height = Size, Heights = h };
    }

    /// <summary>A tile rising towards the north. Image rows run south, so row 0 is the highest.</summary>
    private static HeightTile RisingNorth(float metresPerPixel)
    {
        var h = new float[Size * Size];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                h[y * Size + x] = (Size - 1 - y) * metresPerPixel;
        return new HeightTile { Key = new TileKey(8, 0, 0), Width = Size, Height = Size, Heights = h };
    }

    private static (float H, float Du, float Dv) Vertex(float[] data, TerrainGrid grid, int i, int j)
    {
        int o = (j * grid.Span + i) * TerrainGrid.Stride;
        return (data[o], data[o + 1], data[o + 2]);
    }

    [Fact]
    public void GroundRisingEast_GivesPositiveEastwardSlopeAndNoNorthwardSlope()
    {
        var grid = new TerrainGrid(8);
        var data = grid.BuildHeights(new HeightSource(RisingEast(10f), 0, 0, 1));

        // Across the whole tile the ground climbs Size * 10 m, and u spans exactly that tile.
        var middle = Vertex(data, grid, grid.Span / 2, grid.Span / 2);
        Assert.Equal(Size * 10f, middle.Du, 1);
        Assert.Equal(0f, middle.Dv, 3);
    }

    [Fact]
    public void GroundRisingNorth_GivesPositiveNorthwardSlope()
    {
        var grid = new TerrainGrid(8);
        var data = grid.BuildHeights(new HeightSource(RisingNorth(10f), 0, 0, 1));

        // The sign here is the one easy thing to get backwards: grid v runs north while image
        // rows run south. Backwards, every hill would light from the wrong side.
        var middle = Vertex(data, grid, grid.Span / 2, grid.Span / 2);
        Assert.Equal(Size * 10f, middle.Dv, 1);
        Assert.Equal(0f, middle.Du, 3);
    }

    [Fact]
    public void SlopeScalesWithTheSubRectangle()
    {
        var grid = new TerrainGrid(8);
        var tile = RisingEast(10f);

        var whole = grid.BuildHeights(new HeightSource(tile, 0, 0, 1));
        var quarter = grid.BuildHeights(new HeightSource(tile, 0.25, 0.25, 0.5));

        // A tile covering half the elevation tile climbs half as much across its own width, so
        // its slope in per-tile units is half. The shader divides by the tile's ground size, which
        // is also halved, so the two describe the same physical ground.
        var a = Vertex(whole, grid, grid.Span / 2, grid.Span / 2);
        var b = Vertex(quarter, grid, grid.Span / 2, grid.Span / 2);
        Assert.Equal(a.Du / 2f, b.Du, 1);
    }

    [Fact]
    public void AdjacentTilesSharingAnElevationTile_AgreeAlongTheirSharedEdge()
    {
        var grid = new TerrainGrid(8);
        var tile = RisingEast(10f);

        // Two imagery tiles side by side inside one elevation tile — the common case, since one
        // elevation tile spans 8x8 imagery tiles at the default level offset.
        var west = grid.BuildHeights(new HeightSource(tile, 0.0, 0, 0.5));
        var east = grid.BuildHeights(new HeightSource(tile, 0.5, 0, 0.5));

        int span = grid.Span;
        for (int j = 1; j < span - 1; j++)
        {
            // West tile's eastern edge and east tile's western edge are the same ground.
            var a = Vertex(west, grid, span - 2, j);
            var b = Vertex(east, grid, 1, j);
            Assert.Equal(a.H, b.H, 3);
            Assert.Equal(a.Du, b.Du, 3);   // equal slope, so no shading seam between them
            Assert.Equal(a.Dv, b.Dv, 3);
        }
    }

    [Fact]
    public void AtAnElevationTileBoundary_TheEdgeIsNotReadAsFlat()
    {
        var grid = new TerrainGrid(8);
        var data = grid.BuildHeights(new HeightSource(RisingEast(10f), 0, 0, 1));

        // Sampling cannot reach past the elevation tile, so the difference here is one-sided.
        // Dividing by the span actually covered keeps the slope right; dividing by the span we
        // asked for would halve it and draw a flat stripe along every elevation tile boundary.
        var edge = Vertex(data, grid, 1, grid.Span / 2);
        Assert.Equal(Size * 10f, edge.Du, 1);
    }

    [Fact]
    public void BelowSeaLevelClamp_FlattensTheSlopeToo()
    {
        var h = new float[Size * Size];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                h[y * Size + x] = -100f - x;      // sea floor, sloping
        var tile = new HeightTile { Key = new TileKey(8, 0, 0), Width = Size, Height = Size, Heights = h };

        var grid = new TerrainGrid(8);
        var data = grid.BuildHeights(new HeightSource(tile, 0, 0, 1, Clamp: 0f));

        // Clamping happens before differencing, so a flat sea is not shaded by the bathymetry
        // under it. Clamping afterwards would leave slope where the surface is level.
        var middle = Vertex(data, grid, grid.Span / 2, grid.Span / 2);
        Assert.Equal(0f, middle.H, 3);
        Assert.Equal(0f, middle.Du, 3);
    }
}

/// <summary>The light is fixed in world space: x east, y north, z up.</summary>
public class LightDirectionTests
{
    [Theory]
    [InlineData(315, true, true)]     // north-west: the cartographic default
    [InlineData(45, false, true)]     // north-east
    [InlineData(135, false, false)]   // south-east
    [InlineData(225, true, false)]    // south-west
    public void AzimuthPointsTheExpectedWay(double azimuth, bool west, bool north)
    {
        var options = new TerrainOptions { LightAzimuthDegrees = azimuth, LightAltitudeDegrees = 45 };
        var (x, y, z) = options.LightDirection();

        Assert.Equal(west, x < 0);
        Assert.Equal(north, y > 0);
        Assert.True(z > 0, "the light is always above the horizon");
        Assert.Equal(1.0, Math.Sqrt(x * x + y * y + z * z), 3);
    }

    [Fact]
    public void AltitudeControlsHowMuchOfTheLightIsVertical()
    {
        var low = new TerrainOptions { LightAltitudeDegrees = 15 }.LightDirection();
        var high = new TerrainOptions { LightAltitudeDegrees = 75 }.LightDirection();

        // Flat ground is normalised against the vertical component, so a low sun exaggerates
        // relief and a high one flattens it.
        Assert.True(high.Z > low.Z);
    }
}

/// <summary>
/// The hard case: two imagery tiles that sit in *different* elevation tiles. Their shared edge is
/// an elevation tile boundary, where differencing has to read across into the neighbour or the
/// two sides measure the ground differently and a straight line of mismatched shading appears.
/// </summary>
public class ElevationTileBoundaryTests
{
    private const int Size = 16;

    /// <summary>
    /// Two elevation tiles covering one continuous east-facing ramp. Tile B carries on exactly
    /// where tile A stops, as adjacent real elevation tiles do.
    /// </summary>
    private static (HeightTile West, HeightTile East) ContinuousRamp(float metresPerPixel)
    {
        float[] Build(int offset)
        {
            var h = new float[Size * Size];
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                    h[y * Size + x] = (offset + x) * metresPerPixel;
            return h;
        }
        return (new HeightTile { Key = new TileKey(12, 10, 20), Width = Size, Height = Size, Heights = Build(0) },
                new HeightTile { Key = new TileKey(12, 11, 20), Width = Size, Height = Size, Heights = Build(Size) });
    }

    private static (float H, float Du, float Dv) Vertex(float[] data, TerrainGrid grid, int i, int j)
    {
        int o = (j * grid.Span + i) * TerrainGrid.Stride;
        return (data[o], data[o + 1], data[o + 2]);
    }

    /// <summary>Two elevation tiles over one continuous *curved* hill, which real ground is.</summary>
    private static (HeightTile West, HeightTile East) ContinuousCurve()
    {
        float[] Build(int offset)
        {
            var h = new float[Size * Size];
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    double t = (offset + x) / (double)(2 * Size);
                    h[y * Size + x] = (float)(400.0 * Math.Sin(t * Math.PI));
                }
            return h;
        }
        return (new HeightTile { Key = new TileKey(12, 10, 20), Width = Size, Height = Size, Heights = Build(0) },
                new HeightTile { Key = new TileKey(12, 11, 20), Width = Size, Height = Size, Heights = Build(Size) });
    }

    [Fact]
    public void OnCurvedGround_TheBoundaryGradientIsWrongWithoutNeighbours()
    {
        var (west, east) = ContinuousCurve();
        var grid = new TerrainGrid(8);

        // A straight ramp differences the same either way, so only curvature exposes this: a
        // one-sided difference measures the slope half a pixel off centre, and the two sides of
        // the boundary land on different parts of the curve.
        var a = grid.BuildHeights(new HeightSource(west, 0, 0, 1));
        var b = grid.BuildHeights(new HeightSource(east, 0, 0, 1));
        var gapWithout = Math.Abs(Vertex(a, grid, grid.Span - 2, grid.Span / 2).Du
                                - Vertex(b, grid, 1, grid.Span / 2).Du);

        var an = grid.BuildHeights(new HeightSource(west, 0, 0, 1,
            Neighbours: new HeightNeighbours(East: east)));
        var bn = grid.BuildHeights(new HeightSource(east, 0, 0, 1,
            Neighbours: new HeightNeighbours(West: west)));
        var gapWith = Math.Abs(Vertex(an, grid, grid.Span - 2, grid.Span / 2).Du
                             - Vertex(bn, grid, 1, grid.Span / 2).Du);

        // Closing the gap is not enough: both sides must read the same four pixels over the same
        // two-pixel span that interior vertices use, or a residual mismatch remains along the
        // whole boundary.
        Assert.True(gapWithout > 1.0, $"the unfixed gap should be real: {gapWithout:F2}");
        Assert.Equal(0.0, gapWith, 2);
    }

    [Fact]
    public void WithNeighbours_BothSidesOfTheBoundaryMeasureTheSameSlope()
    {
        var (west, east) = ContinuousRamp(10f);
        var grid = new TerrainGrid(8);

        var a = grid.BuildHeights(new HeightSource(west, 0, 0, 1,
            Neighbours: new HeightNeighbours(East: east)));
        var b = grid.BuildHeights(new HeightSource(east, 0, 0, 1,
            Neighbours: new HeightNeighbours(West: west)));

        // The ramp is continuous, so every vertex of both tiles must report the same slope.
        var edgeA = Vertex(a, grid, grid.Span - 2, grid.Span / 2);
        var edgeB = Vertex(b, grid, 1, grid.Span / 2);
        var middle = Vertex(a, grid, grid.Span / 2, grid.Span / 2);

        Assert.Equal(Size * 10f, middle.Du, 1);
        Assert.Equal(middle.Du, edgeA.Du, 1);
        Assert.Equal(middle.Du, edgeB.Du, 1);
    }

    [Fact]
    public void AtProductionGeometry_TheGroundDoesNotCrackAtTheBoundary()
    {
        const int W = 64;
        float[] Build(int offset)
        {
            var h = new float[W * W];
            for (int y = 0; y < W; y++)
                for (int x = 0; x < W; x++)
                    h[y * W + x] = (float)(1200.0 * Math.Sin((offset + x) / (double)(2 * W) * Math.PI * 1.7));
            return h;
        }
        var w = new HeightTile { Key = new TileKey(12, 662, 1443), Width = W, Height = W, Heights = Build(0) };
        var e = new HeightTile { Key = new TileKey(12, 663, 1443), Width = W, Height = W, Heights = Build(W) };

        // The real arrangement: imagery three levels finer, so each tile covers an eighth of the
        // elevation tile, and the pair either side of the boundary are the last and the first.
        var grid = new TerrainGrid(32);
        var a = grid.BuildHeights(new HeightSource(w, 7.0 / 8, 0, 1.0 / 8, null, new HeightNeighbours(East: e)));
        var b = grid.BuildHeights(new HeightSource(e, 0.0, 0, 1.0 / 8, null, new HeightNeighbours(West: w)));

        int span = grid.Span;
        for (int j = 2; j < span - 2; j++)
        {
            int oa = ((j * span) + span - 2) * TerrainGrid.Stride;
            int ob = ((j * span) + 1) * TerrainGrid.Stride;

            // Heights must agree, or the two surfaces meet at different levels and the skirt
            // covering the step draws a line down the boundary once the ground is lit.
            Assert.Equal(a[oa], b[ob], 2);
            Assert.Equal(a[oa + 1], b[ob + 1], 2);
            Assert.Equal(a[oa + 2], b[ob + 2], 2);
        }
    }

    [Fact]
    public void NeighbourMask_RecordsWhichSidesWereAvailable()
    {
        var (west, east) = ContinuousRamp(10f);

        Assert.Equal(0, new HeightNeighbours().Mask);
        Assert.Equal(2, new HeightNeighbours(East: east).Mask);
        Assert.Equal(1, new HeightNeighbours(West: west).Mask);
        // A mesh is rebuilt only when the mask gains a bit, never because one is still missing.
        Assert.Equal(3, new HeightNeighbours(West: west, East: east).Mask);
    }
}

/// <summary>
/// The sampler inside <see cref="TerrainGrid.BuildHeights"/> has a fast path for the common case
/// — a sample that lands inside the tile — and a slower one that reaches into a neighbour at the
/// edges. These hold the two to the same answers. Written after the fast path was added and found
/// to disagree with the slow one about an empty tile with a clamp below sea level.
/// </summary>
public class TerrainSamplerPathTests
{
    private const int Size = 16;

    private static HeightTile Flat(float metres, bool empty = false) => new()
    {
        Key = new TileKey(8, 0, 0),
        Width = Size,
        Height = Size,
        Heights = empty ? Array.Empty<float>() : Enumerable.Repeat(metres, Size * Size).ToArray(),
    };

    private static float[] Build(HeightTile tile, float? clamp)
    {
        var grid = new TerrainGrid(8);
        return grid.BuildHeights(new HeightSource(tile, 0, 0, 1) { Clamp = clamp });
    }

    [Fact]
    public void A_tile_with_no_heights_reads_as_sea_level_not_as_the_clamp()
    {
        // The clamp lifts ground that is *below* it. Zero is not below minus a hundred, so a tile
        // with no data must stay at zero rather than being dragged down to the clamp.
        var data = Build(Flat(0, empty: true), clamp: -100f);
        Assert.All(Enumerable.Range(0, data.Length / TerrainGrid.Stride),
            i => Assert.Equal(0f, data[i * TerrainGrid.Stride]));
    }

    [Fact]
    public void A_clamp_above_the_ground_lifts_it()
    {
        var data = Build(Flat(-40f), clamp: 0f);
        Assert.All(Enumerable.Range(0, data.Length / TerrainGrid.Stride),
            i => Assert.Equal(0f, data[i * TerrainGrid.Stride]));
    }

    [Fact]
    public void A_clamp_below_the_ground_leaves_it_alone()
    {
        var data = Build(Flat(250f), clamp: 0f);
        Assert.All(Enumerable.Range(0, data.Length / TerrainGrid.Stride),
            i => Assert.Equal(250f, data[i * TerrainGrid.Stride], 3));
    }

    [Fact]
    public void The_edge_vertices_agree_with_the_interior_on_flat_ground()
    {
        // Every vertex of a flat tile goes through one path or the other: the corners and the
        // skirt ring take the edge path, the rest take the fast one. On flat ground they must
        // all agree, which is the cheapest check that the two have not drifted apart.
        var grid = new TerrainGrid(8);
        var data = grid.BuildHeights(new HeightSource(Flat(123.5f), 0, 0, 1));
        for (int i = 0; i < data.Length / TerrainGrid.Stride; i++)
            Assert.Equal(123.5f, data[i * TerrainGrid.Stride], 3);
    }
}
