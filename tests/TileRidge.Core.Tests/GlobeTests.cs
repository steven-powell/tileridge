using TileRidge.Camera;
using TileRidge.Terrain;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// The globe is a vertex warp in a shader, so most of it can only be checked by rendering. What
/// can be checked here is the arithmetic that decides when it runs and what it is allowed to see.
/// </summary>
public class GlobeTests
{
    private static MapCamera CameraAt(double lon, double lat, double groundMetresPerPixel)
    {
        const double r = GlobeOptions.EarthRadiusMetres;
        var y = r * Math.Log(Math.Tan(Math.PI / 4 + lat * Math.PI / 360.0));
        return new MapCamera
        {
            Width = 900,
            Height = 900,
            CenterX = lon * Math.PI / 180.0 * r,
            CenterY = y,
            // Projected, which is what the camera holds: ground metres times the Mercator stretch.
            Resolution = groundMetresPerPixel * MercatorElevation.UnitsPerMetre(y),
            Projection = ProjectionMode.Perspective,
        };
    }

    [Fact]
    public void OffMeansFlatWhateverTheResolution()
    {
        var globe = new GlobeOptions { Enabled = false };
        Assert.Equal(0.0, globe.BlendAt(1));
        Assert.Equal(0.0, globe.BlendAt(100_000));
    }

    /// <summary>
    /// The whole design rests on the globe and the city never being on screen together. Building
    /// tiles stop at 12 metres a pixel; if the warp ever reached that, every close-range thing
    /// the renderer draws on the ground - roads, water, trees, traffic, shadows - would be laid
    /// on a plane while the ground under it curved away.
    /// </summary>
    [Fact]
    public void NothingCurvesAnywhereNearTheResolutionBuildingsAreBuiltAt()
    {
        var globe = new GlobeOptions { Enabled = true };
        Assert.Equal(0.0, globe.BlendAt(12));
        Assert.Equal(0.0, globe.BlendAt(120));
        Assert.Equal(0.0, globe.BlendAt(1200));
        Assert.True(globe.StartResolution > 12 * 100,
            "the morph must start at least two orders of magnitude coarser than building tiles");
    }

    [Fact]
    public void TheBlendRunsFromFlatToSphereAcrossItsOwnBand()
    {
        var globe = new GlobeOptions { Enabled = true, StartResolution = 2000, FullResolution = 8000 };
        Assert.Equal(0.0, globe.BlendAt(2000));
        Assert.Equal(0.5, globe.BlendAt(5000), 6);
        Assert.Equal(1.0, globe.BlendAt(8000));
        Assert.Equal(1.0, globe.BlendAt(80_000));
    }

    [Fact]
    public void ADegenerateBandSwitchesRatherThanDividingByZero()
    {
        var globe = new GlobeOptions { Enabled = true, StartResolution = 5000, FullResolution = 5000 };
        Assert.Equal(0.0, globe.BlendAt(4999));
        Assert.Equal(1.0, globe.BlendAt(5000));
    }

    /// <summary>
    /// A camera that can see a hemisphere must select the tiles for it, and the flat quad cannot
    /// say which those are. The two disagree in both directions and neither contains the other,
    /// which is why selection hulls them together rather than swapping one for the other.
    ///
    /// <para>Measured over London with the whole globe in frame: the quad reaches 115 degrees of
    /// longitude either side and the cap reaches all 180, which is the straight edge that cut the
    /// planet off. The other way round, the quad runs down to 47 degrees south where only 24 is
    /// in view, so the union over-selects a band that is behind the limb. That costs tiles and
    /// draws nothing - the budget caps it, and at these resolutions the whole world is 1,365
    /// tiles to level five - where getting it wrong the other way loses half the planet.</para>
    /// </summary>
    [Fact]
    public void TheCapAndTheFlatQuadEachReachWhereTheOtherDoesNot()
    {
        var cam = CameraAt(-0.1276, 51.5072, 17_717);        // London, the whole globe in frame
        var cap = cam.GetGlobeCapPolygon();
        var quad = cam.GetGroundPolygon(cam.DefaultMaxGroundDistance());

        var capWidth = cap.Max(p => p.X) - cap.Min(p => p.X);
        var quadWidth = quad.Max(p => p.X) - quad.Min(p => p.X);
        Assert.True(capWidth > quadWidth,
            $"the cap should reach further in longitude: {capWidth:F0} against {quadWidth:F0}");

        Assert.True(cap.Min(p => p.Y) > quad.Min(p => p.Y),
            "and less far in latitude, which is why the two are hulled rather than swapped");
    }

    [Fact]
    public void TheCapGrowsAsTheCameraPullsAway()
    {
        var near = CameraAt(0, 0, 2_000).GetGlobeCapPolygon();
        var far = CameraAt(0, 0, 40_000).GetGlobeCapPolygon();
        var nearSpan = near.Max(p => p.Y) - near.Min(p => p.Y);
        var farSpan = far.Max(p => p.Y) - far.Min(p => p.Y);
        Assert.True(farSpan > nearSpan * 2,
            $"a camera ten times further off should see far more: {farSpan:F0} against {nearSpan:F0}");
    }

    /// <summary>
    /// Mercator stops at 85.051 degrees and the pyramid has no tile past it, so nothing here may
    /// ask for one - a cap over a pole has to be clamped rather than run off to infinity.
    /// </summary>
    [Fact]
    public void ACapOverThePoleStaysInsideMercator()
    {
        var limit = Math.PI * GlobeOptions.EarthRadiusMetres;
        var cap = CameraAt(0, 84, 17_717).GetGlobeCapPolygon();
        foreach (var p in cap)
        {
            Assert.True(Math.Abs(p.Y) <= limit + 1, $"y {p.Y:F0} is outside Mercator");
            Assert.True(Math.Abs(p.X) <= limit + 1, $"x {p.X:F0} is outside Mercator");
        }
        Assert.All(cap, p => Assert.False(double.IsNaN(p.X) || double.IsNaN(p.Y)));
    }

    /// <summary>
    /// A camera looking down on a pole can see every meridian at once, so the cap has to span the
    /// whole world in longitude rather than the band asin(sin t / cos lat) gives away from one.
    /// </summary>
    [Fact]
    public void ACapThatSwallowsThePoleSpansEveryLongitude()
    {
        var limit = Math.PI * GlobeOptions.EarthRadiusMetres;
        var cap = CameraAt(0, 84, 60_000).GetGlobeCapPolygon();
        Assert.Equal(-limit, cap.Min(p => p.X), 0);
        Assert.Equal(limit, cap.Max(p => p.X), 0);
    }

    /// <summary>
    /// The radius carries the Mercator stretch at the view centre, and that is what keeps the
    /// warp from moving the middle of the frame: Mercator's scale factor there is sec(lat) and
    /// the sphere's own is cos(lat), so the product is 1 at every latitude. Rendering confirms
    /// it - a central window cross-correlates between the flat and round frames at dx=0, dy=0 -
    /// and this pins the arithmetic that claim rests on.
    /// </summary>
    [Theory]
    [InlineData(0.0)]
    [InlineData(45.0)]
    [InlineData(60.0)]
    [InlineData(84.0)]
    public void TheWarpIsLengthPreservingAtTheViewCentre(double latDegrees)
    {
        const double r = GlobeOptions.EarthRadiusMetres;
        var y = r * Math.Log(Math.Tan(Math.PI / 4 + latDegrees * Math.PI / 360.0));
        var radius = r * MercatorElevation.UnitsPerMetre(y);

        // The shader's own terms: east is radius * cos(lat) * d(lon), and one map unit east is
        // d(lon) = 1/r. North is radius * d(lat), and one map unit north is d(lat) = cos(lat)/r.
        var cosLat = 1.0 / Math.Cosh(y / r);
        Assert.Equal(1.0, radius * cosLat / r, 9);
    }
}
