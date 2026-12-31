using BruTile;
using BruTile.Predefined;
using TileRidge.Camera;
using TileRidge.Terrain;
using TileRidge.Tiles;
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
    /// Dragging north must not resize the planet. Both the sphere's radius and the resolution
    /// the blend reads are measured in map units at the view centre, and Mercator inflates those
    /// by sec(latitude) - so a drag that only moved the centre would make the globe swell and
    /// unroll as it went. Measured with the compensation taken out: from a fit at 51.5 degrees
    /// north, the same drag grew the drawn disc by 61 percent and dropped the blend to 0.75.
    /// </summary>
    [Fact]
    public void DraggingNorthHoldsTheGlobeTheSizeItWas()
    {
        using var engine = new TileRidgeEngine();
        engine.Globe.Enabled = true;
        var cam = engine.Camera;
        cam.Width = 900;
        cam.Height = 900;
        cam.Projection = ProjectionMode.Perspective;
        cam.Pitch = 0;
        var london = CameraAt(-0.1276, 51.5072, 17_717);
        cam.CenterX = london.CenterX;
        cam.CenterY = london.CenterY;
        cam.Resolution = london.Resolution;

        double Ground() => cam.Resolution / MercatorElevation.UnitsPerMetre(cam.CenterY);
        var before = Ground();

        for (var i = 0; i < 12; i++) engine.Drag((450, 480), (450, 420));

        Assert.NotEqual(london.CenterY, cam.CenterY);          // it really did move
        Assert.Equal(before, Ground(), 3);                      // and the globe is the same size
        Assert.Equal(1.0, engine.Globe.BlendAt(Ground()));      // still fully a sphere
    }

    /// <summary>
    /// A drag on the flat map must be untouched by any of that: the compensation is guarded on
    /// the blend, and on the plane a drag changes the centre and nothing else.
    /// </summary>
    [Fact]
    public void DraggingWithTheGlobeOffLeavesTheResolutionAlone()
    {
        using var engine = new TileRidgeEngine();
        engine.Globe.Enabled = false;
        var cam = engine.Camera;
        cam.Width = 900;
        cam.Height = 900;
        cam.Projection = ProjectionMode.Perspective;
        cam.Pitch = 0;
        var london = CameraAt(-0.1276, 51.5072, 40);
        cam.CenterX = london.CenterX;
        cam.CenterY = london.CenterY;
        cam.Resolution = london.Resolution;

        for (var i = 0; i < 12; i++) engine.Drag((450, 480), (450, 420));

        Assert.NotEqual(london.CenterY, cam.CenterY);
        Assert.Equal(london.Resolution, cam.Resolution, 9);
    }

    /// <summary>
    /// A view over the Pacific reaches across the antimeridian, where the pyramid's own copy of
    /// New Zealand is twenty thousand kilometres away. Tiles are moved to the copy nearest the
    /// camera, so selection must hand back extents outside Mercator's own range - and did not
    /// before, which sliced the planet in half down a straight edge. Measured: the drawn disc
    /// went from 170 pixels of radius to the 279 a London view gives.
    /// </summary>
    [Fact]
    public void AViewOverThePacificSelectsTilesFromTheFarSideOfTheSeam()
    {
        var schema = new GlobalSphericalMercator("png", YAxis.OSM, 0, 6, "globe");
        var cam = CameraAt(170.0, 20.0, 17_717);
        var options = new TileSelectionOptions { MaxLevel = 4 };

        options.GlobeBlend = 0;
        var flat = TilePyramid.Select(cam, schema, options);

        options.GlobeBlend = 1;
        var round = TilePyramid.Select(cam, schema, options);

        var limit = Math.PI * GlobeOptions.EarthRadiusMetres;
        Assert.DoesNotContain(flat, t => t.Extent.MaxX > limit + 1);
        Assert.Contains(round, t => t.Extent.MaxX > limit + 1);
        Assert.True(round.Count > flat.Count,
            $"the wrapped view should reach more tiles: {round.Count} against {flat.Count}");
    }
}
