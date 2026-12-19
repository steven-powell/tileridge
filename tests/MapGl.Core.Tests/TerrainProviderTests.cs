using MapGl.Terrain;
using MapGl.Tiles;
using Xunit;

namespace MapGl.Tests;

public class TerrainProviderTests
{
    private static TerrainProvider New(TerrainOptions? o = null) => new(o ?? new TerrainOptions());

    [Theory]
    [InlineData(14, 8000, 5000, 11, 1000, 625)]   // three levels coarser, indices shifted by 8
    [InlineData(3, 5, 6, 0, 0, 0)]                // shallow levels clamp at 0
    [InlineData(19, 100000, 200000, 15, 6250, 12500)]  // beyond the elevation set, clamps to 15
    public void IdealKeyFor_TakesThreeLevelsCoarser_ClampedToTheElevationSet(
        int level, int col, int row, int expLevel, int expCol, int expRow)
    {
        var key = New().IdealKeyFor(new TileKey(level, col, row));
        Assert.Equal(new TileKey(expLevel, expCol, expRow), key);
    }

    [Theory]
    [InlineData(16, 13)]
    [InlineData(17, 14)]
    [InlineData(18, 15)]
    [InlineData(19, 15)]   // clamped: the elevation set ends at 15
    [InlineData(22, 15)]
    public void IdealKeyFor_BeyondTheElevationSet_StillResolves_SoDeepImageryNeedsNoSpecialCase(
        int imageryLevel, int expectedDemLevel)
    {
        var key = New().IdealKeyFor(new TileKey(imageryLevel, 1 << (imageryLevel - 1), 1 << (imageryLevel - 1)));
        Assert.Equal(expectedDemLevel, key.Level);
        // Whatever the level, the elevation tile must be an ancestor containing the imagery tile.
        Assert.True(key.Level <= imageryLevel);
    }

    /// <summary>
    /// A 4x4 elevation tile whose heights encode their own column, so a sub-rectangle's identity
    /// is visible in the values it returns.
    /// </summary>
    private static HeightTile Ramp(TileKey key, int size = 4)
    {
        var h = new float[size * size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                h[y * size + x] = x * 10 + y;
        var t = new HeightTile { Key = key, Width = size, Height = size, Heights = h };
        t.ComputeRange();
        return t;
    }

    [Fact]
    public void HeightSource_SubRectangle_SelectsTheRightQuarterOfTheElevationTile()
    {
        // Two imagery tiles one level below the same elevation tile sit in different halves.
        var dem = Ramp(new TileKey(10, 2, 3));

        var west = new HeightSource(dem, U0: 0.0, V0: 0.0, Scale: 0.5);
        var east = new HeightSource(dem, U0: 0.5, V0: 0.0, Scale: 0.5);

        // Sampling the centre of each half must land in different columns of the ramp.
        var wh = dem.Sample(west.U0 + 0.5 * west.Scale, west.V0 + 0.5 * west.Scale);
        var eh = dem.Sample(east.U0 + 0.5 * east.Scale, east.V0 + 0.5 * east.Scale);
        Assert.True(eh > wh, $"east half ({eh}) should read higher on an eastward ramp than west ({wh})");
    }

    [Fact]
    public void BuildHeights_OverAUniformTile_IsUniform()
    {
        var flat = new HeightTile
        { Key = new TileKey(8, 1, 1), Width = 4, Height = 4, Heights = Enumerable.Repeat(123f, 16).ToArray() };
        var grid = new TerrainGrid(8);
        var data = grid.BuildHeights(new HeightSource(flat, 0, 0, 1));

        // Buffers are (height, dh/du, dh/dv) per vertex: uniform ground, and no slope to shade.
        for (int i = 0; i < data.Length; i += TerrainGrid.Stride)
        {
            Assert.Equal(123f, data[i], 3);
            Assert.Equal(0f, data[i + 1], 3);
            Assert.Equal(0f, data[i + 2], 3);
        }
    }

    [Fact]
    public void BuildHeights_SkirtVerticesMatchTheEdgeTheyDuplicate()
    {
        var grid = new TerrainGrid(4);
        var data = grid.BuildHeights(new HeightSource(Ramp(new TileKey(8, 0, 0)), 0, 0, 1));
        int span = grid.Span;

        float Height(int i, int j) => data[(j * span + i) * TerrainGrid.Stride];

        // The skirt ring repeats the clamped edge sample, so the wall starts flush with the surface.
        for (int j = 0; j < span; j++)
        {
            Assert.Equal(Height(1, j), Height(0, j), 3);
            Assert.Equal(Height(span - 2, j), Height(span - 1, j), 3);
        }
    }

    [Fact]
    public void Grid_HasSkirtFlagsOnlyOnItsBorder()
    {
        var grid = new TerrainGrid(4);
        int span = grid.Span;
        for (int j = 0; j < span; j++)
            for (int i = 0; i < span; i++)
            {
                bool border = i == 0 || j == 0 || i == span - 1 || j == span - 1;
                var flag = grid.Vertices[(j * span + i) * 3 + 2];
                Assert.Equal(border ? 1f : 0f, flag);
            }
    }

    [Fact]
    public void Grid_IndicesStayWithinTheVertexBuffer()
    {
        var grid = new TerrainGrid(32);
        Assert.All(grid.Indices, i => Assert.True(i < grid.VertexCount));
        Assert.Equal((grid.Span - 1) * (grid.Span - 1) * 6, grid.Indices.Length);
    }

    [Fact]
    public void TryGetHeights_WithNothingLoaded_ReportsFalse_SoTilesDrawFlatRatherThanWait()
        => Assert.False(New().TryGetHeights(new TileKey(14, 100, 100), out _));
}

public class MercatorElevationTests
{
    [Fact]
    public void UnitsPerMetre_IsOneAtTheEquator()
        => Assert.Equal(1.0, MercatorElevation.UnitsPerMetre(0), 6);

    [Fact]
    public void UnitsPerMetre_CompensatesForMercatorStretch()
    {
        // At Rainier's latitude Mercator stretches horizontal distance by about 1.46; heights left
        // in true metres would show relief at roughly 68% of its real steepness.
        var y = 6378137.0 * Math.Log(Math.Tan(Math.PI / 4 + 46.8523 * Math.PI / 360.0));
        var units = MercatorElevation.UnitsPerMetre(y);
        var expected = 1.0 / Math.Cos(46.8523 * Math.PI / 180.0);
        Assert.Equal(expected, units, 3);
        Assert.True(units > 1.4 && units < 1.5, $"expected about 1.46, got {units:F3}");
    }

    [Fact]
    public void LatitudeDegrees_RoundTripsThroughMercator()
    {
        foreach (var lat in new[] { -60.0, -23.5, 0.0, 46.8523, 71.0 })
        {
            var y = 6378137.0 * Math.Log(Math.Tan(Math.PI / 4 + lat * Math.PI / 360.0));
            Assert.Equal(lat, MercatorElevation.LatitudeDegrees(y), 4);
        }
    }
}
