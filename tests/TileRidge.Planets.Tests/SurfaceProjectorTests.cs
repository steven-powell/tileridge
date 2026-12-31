using TileRidge.Camera;
using TileRidge.Geo;
using Xunit;

namespace TileRidge.Planets.Tests;

/// <summary>
/// That a point of ground lands where it is drawn, on a sphere as well as on a plane.
///
/// <para>Living here rather than in the core tests because this is what the planet labels rest
/// on, and because it is the only thing in the repository that runs the globe warp forward in
/// managed code: everywhere else the warp happens in a shader.</para>
/// </summary>
public class SurfaceProjectorTests
{
    private static TileRidgeEngine PlanetAt(double lon, double lat, double resolution)
    {
        var engine = new TileRidgeEngine { Body = PlanetaryBodies.Mars.AsMapBody() };
        engine.Globe.Enabled = true;
        PlanetView.ScaleGlobeTo(engine.Globe, PlanetaryBodies.Mars);
        var centre = GeoJson.ToMercator(lon, lat);
        engine.Camera.Width = 900;
        engine.Camera.Height = 600;
        engine.Camera.CenterX = centre.X;
        engine.Camera.CenterY = centre.Y;
        engine.Camera.Resolution = resolution;
        return engine;
    }

    [Fact]
    public void OnAFlatMapItIsTheOrdinaryProjector()
    {
        var engine = PlanetAt(0, 0, 10);          // far inside the band: no curve at all
        Assert.Equal(0.0, engine.Camera.GlobeBlend);

        var surface = new SurfaceProjector(engine.Camera);
        var plane = new GroundProjector(engine.Camera);
        var p = GeoJson.ToMercator(0.4, 0.3);
        var (sx, sy, sv) = surface.ToScreen(p.X, p.Y);
        var (px, py, pv) = plane.ToScreen(p.X, p.Y);
        Assert.Equal(pv, sv);
        Assert.Equal(px, sx, 6);
        Assert.Equal(py, sy, 6);
    }

    [Fact]
    public void TheViewCentreLandsInTheMiddleOfTheFrameWhateverTheGroundIsDoing()
    {
        foreach (var resolution in new[] { 10.0, 1200.0, 20_000.0 })
        {
            var engine = PlanetAt(-30, 25, resolution);
            var surface = new SurfaceProjector(engine.Camera);
            var (x, y, visible) = surface.ToScreenLonLat(-30, 25);
            Assert.True(visible);
            Assert.Equal(450.0, x, 0);
            Assert.Equal(300.0, y, 0);
        }
    }

    [Fact]
    public void TheFarSideOfThePlanetIsNotOnTheScreen()
    {
        var engine = PlanetAt(0, 0, 25_000);
        Assert.Equal(1.0, engine.Camera.GlobeBlend);
        var surface = new SurfaceProjector(engine.Camera);

        // Straight through the planet. A projection that only asks "is it in front of the eye"
        // puts this at a perfectly plausible place inside the disc.
        var (_, _, visible) = surface.ToScreenLonLat(180, 0);
        Assert.False(visible, "a point on the far side was reported as on screen");

        // And a quarter turn away, which is on the limb, is the boundary case either way round.
        Assert.True(surface.ToScreenLonLat(0, 0).Visible);
        Assert.True(surface.ToScreenLonLat(45, 0).Visible);
        Assert.False(surface.ToScreenLonLat(135, 0).Visible);
    }

    [Fact]
    public void EveryWorldDrawsAsASphereOfTheSameSizeInMapUnits()
    {
        // This is the whole design in one assertion. Map space is 2 pi R_earth across for every
        // body, so the sphere the ground wraps onto is always that same radius - a smaller world
        // is not a smaller globe, it is the same globe with more of its own metres on it. The
        // radius the shader is given has to be the BODY's, because the stretch beside it is in
        // the body's units and the two have to cancel.
        foreach (var body in PlanetaryBodies.All)
        {
            var engine = new TileRidgeEngine { Body = body.AsMapBody() };
            var camera = engine.Camera;
            camera.Width = 900;
            camera.Height = 600;
            camera.Resolution = 25_000;
            var drawn = body.RadiusMetres * camera.UnitsPerMetreAt(0);
            Assert.Equal(MapBody.Earth.RadiusMetres, drawn, 3);

            // And the form this replaced, which looked right and was not: on Mars it builds a
            // sphere 1.88 times too wide for the ground wrapped onto it.
            var broken = GlobeOptions.EarthRadiusMetres * camera.UnitsPerMetreAt(0);
            if (body.RadiusMetres < MapBody.Earth.RadiusMetres * 0.95)
                Assert.True(broken > drawn * 1.05, $"{body.Name}: the broken form is not distinguishable");
        }
    }

    [Fact]
    public void TheDrawnDiscIsAsWideAsTheRadiusAndTheCameraSayItShouldBe()
    {
        var engine = PlanetAt(0, 0, 25_000);
        var surface = new SurfaceProjector(engine.Camera);

        // Not the limbs: a perspective camera sees less than a full hemisphere, so plus and minus
        // ninety degrees are already behind the edge. Forty-five is safely on the near side, and
        // its chord is a known fraction of the diameter.
        var (eastX, _, eastSeen) = surface.ToScreenLonLat(45, 0);
        var (westX, _, westSeen) = surface.ToScreenLonLat(-45, 0);
        Assert.True(eastSeen && westSeen);

        var radiusUnits = PlanetaryBodies.Mars.RadiusMetres * engine.Camera.UnitsPerMetreAt(0);
        var chord = 2 * radiusUnits * Math.Sin(Math.PI / 4) / engine.Camera.Resolution;
        // Perspective foreshortens the chord a little, since its ends are further from the eye
        // than the middle of the disc is; it cannot widen it.
        Assert.InRange(Math.Abs(eastX - westX), chord * 0.80, chord * 1.02);
    }

    [Fact]
    public void APoleIsOnTheAxisRatherThanOffTheEdgeOfMercator()
    {
        // The warp snaps Mercator's edge onto the axis, and a label at the top of the map has to
        // follow it: left unsnapped it projects to infinity.
        var engine = PlanetAt(0, 70, 25_000);
        var surface = new SurfaceProjector(engine.Camera);
        var (x, y, visible) = surface.ToScreenLonLat(0, 85.05);
        Assert.True(visible);
        Assert.True(double.IsFinite(x) && double.IsFinite(y));
        Assert.InRange(x, -2000, 2000);
        Assert.InRange(y, -2000, 2000);
    }

    [Fact]
    public void TurningThePlanetCarriesALabelWithTheGroundItIsOn()
    {
        var engine = PlanetAt(0, 0, 25_000);
        var before = new SurfaceProjector(engine.Camera).ToScreenLonLat(30, 0);

        engine.Rotate(20);
        var after = new SurfaceProjector(engine.Camera).ToScreenLonLat(30, 0);

        Assert.True(before.Visible && after.Visible);
        // Twenty degrees of spin carries the surface east past the camera, so a feature east of
        // the centre moves further east on screen - and by a good many pixels, not a rounding.
        Assert.True(after.X > before.X + 20,
            $"the label did not follow the ground: {before.X:F1} then {after.X:F1}");
    }
}
