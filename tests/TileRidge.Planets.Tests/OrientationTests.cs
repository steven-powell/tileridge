using TileRidge.Camera;
using Xunit;

namespace TileRidge.Planets.Tests;

/// <summary>
/// That a body turns to the face an ephemeris asks for, and that the pole ends up where a
/// position angle says it should.
///
/// <para>The sign of the rotation is the whole risk here, and it cannot be reasoned about safely:
/// <see cref="MapCamera.Bearing"/> turns the <i>map</i> clockwise, which turns the <i>view</i>
/// anticlockwise, while a position angle is measured anticlockwise from north on the sky. Two
/// opposite conventions meeting, with a plausible-looking planet either way round. So these
/// checks put a named feature on the screen and say which side of the middle it has to be on.</para>
/// </summary>
public class OrientationTests
{
    private static TileRidgeEngine Moon()
    {
        var engine = new TileRidgeEngine { Body = PlanetaryBodies.Moon.AsMapBody() };
        engine.Globe.Enabled = true;
        PlanetView.ScaleGlobeTo(engine.Globe, PlanetaryBodies.Moon);
        engine.Camera.Width = 900;
        engine.Camera.Height = 900;
        BodyView.Face(engine, BodyOrientation.Front);
        BodyView.Fit(engine, 0.8);
        return engine;
    }

    /// <summary>Mare Crisium, from the gazetteer: 59.1 east, 16.2 north. East of the middle, and above it.</summary>
    private const double CrisiumLon = 59.1037;
    private const double CrisiumLat = 16.1774;

    [Fact]
    public void TheFaceAskedForIsTheOneInTheMiddleOfTheFrame()
    {
        var engine = Moon();
        BodyView.Face(engine, new BodyOrientation(CrisiumLon, CrisiumLat));
        var (x, y, visible) = new SurfaceProjector(engine.Camera).ToScreenLonLat(CrisiumLon, CrisiumLat);
        Assert.True(visible);
        Assert.Equal(450.0, x, 0);
        Assert.Equal(450.0, y, 0);
    }

    [Fact]
    public void AnEphemerisMayCountLongitudeFromZeroToThreeSixty()
    {
        // 300 east and 60 west are the same meridian, and both spellings are ordinary.
        var a = Moon();
        var b = Moon();
        BodyView.Face(a, new BodyOrientation(300, 10));
        BodyView.Face(b, new BodyOrientation(-60, 10));
        Assert.Equal(b.Camera.CenterX, a.Camera.CenterX, 3);
        Assert.Equal(b.Camera.CenterY, a.Camera.CenterY, 3);
    }

    [Fact]
    public void WithThePoleUpAFeatureInTheNorthEastIsUpAndToTheRight()
    {
        var engine = Moon();
        var (x, y, visible) = new SurfaceProjector(engine.Camera).ToScreenLonLat(CrisiumLon, CrisiumLat);
        Assert.True(visible);
        Assert.True(x > 450 + 40, $"Mare Crisium should be east of the middle; it is at x={x:F0}");
        Assert.True(y < 450 - 20, $"Mare Crisium should be north of the middle; it is at y={y:F0}");
    }

    [Fact]
    public void APositionAngleOfNinetyTurnsTheWholeBodyAnticlockwise()
    {
        // The pole 90 degrees anticlockwise from up points left, so the picture has turned
        // anticlockwise by a quarter: what was on the right is now at the top. A sign error puts
        // it at the bottom instead, which looks every bit as much like a planet.
        var engine = Moon();
        BodyView.Face(engine, new BodyOrientation(0, 0, 90));
        var (x, y, visible) = new SurfaceProjector(engine.Camera).ToScreenLonLat(CrisiumLon, CrisiumLat);
        Assert.True(visible);
        Assert.True(y < 450 - 40, $"after a 90 degree position angle it should be above the middle; y={y:F0}");
        Assert.True(Math.Abs(x - 450) < 120, $"and near the vertical centre line; x={x:F0}");
    }

    [Fact]
    public void APositionAngleOfOneEightyPutsTheSouthPoleUp()
    {
        var engine = Moon();
        var upright = new SurfaceProjector(engine.Camera).ToScreenLonLat(CrisiumLon, CrisiumLat);
        BodyView.Face(engine, new BodyOrientation(0, 0, 180));
        var flipped = new SurfaceProjector(engine.Camera).ToScreenLonLat(CrisiumLon, CrisiumLat);
        Assert.True(upright.Visible && flipped.Visible);
        // Turned half round: both offsets from the middle reverse.
        Assert.Equal(450 - (upright.X - 450), flipped.X, 0);
        Assert.Equal(450 - (upright.Y - 450), flipped.Y, 0);
    }

    [Fact]
    public void FittingFillsTheFractionOfTheFrameItWasAskedFor()
    {
        foreach (var body in PlanetaryBodies.All)
        {
            var engine = new TileRidgeEngine { Body = body.AsMapBody() };
            engine.Globe.Enabled = true;
            PlanetView.ScaleGlobeTo(engine.Globe, body);
            engine.Camera.Width = 900;
            engine.Camera.Height = 600;
            BodyView.Face(engine, BodyOrientation.Front);
            BodyView.Fit(engine, 0.8);

            // 0.8 of the shorter side, which is 600 here, so 480 pixels across whatever the body.
            Assert.Equal(480.0, BodyView.ApparentDiameterPixels(engine), 0);
            // And far enough out that the ground has actually rolled up.
            Assert.Equal(1.0, engine.Camera.GlobeBlend);
        }
    }

    [Fact]
    public void FittingBeforeTheControlHasASizeDoesNothingRatherThanDividingByOnePixel()
    {
        // A window's Opened fires before layout, and a fit done then leaves the planet a dot in
        // the middle of the screen - which is exactly what the first run of the sample looked like.
        var engine = new TileRidgeEngine { Body = PlanetaryBodies.Mars.AsMapBody() };
        var before = engine.Camera.Resolution;
        BodyView.Fit(engine);
        Assert.Equal(before, engine.Camera.Resolution);
    }
}
