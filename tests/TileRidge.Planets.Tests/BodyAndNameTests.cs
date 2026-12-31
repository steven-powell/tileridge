using TileRidge.Camera;
using TileRidge.Geo;
using TileRidge.Terrain;
using Xunit;

namespace TileRidge.Planets.Tests;

/// <summary>That another world is the right size, and that its names are where the IAU puts them.</summary>
public class BodyAndNameTests
{
    [Fact]
    public void TheEarthIsExactlyWhatItAlwaysWas()
    {
        // The whole of the body work rests on this: every call that does not name a body behaves
        // as it did before any of them existed.
        Assert.Equal(1.0, MapBody.Earth.UnitScale, 12);
        Assert.Equal(MercatorElevation.UnitsPerMetre(0), MercatorElevation.UnitsPerMetre(0, 1.0), 12);
        Assert.Equal(MercatorElevation.UnitsPerMetre(6.5e6), MercatorElevation.UnitsPerMetre(6.5e6, 1.0), 12);
    }

    [Fact]
    public void ASmallerWorldTakesMoreMapUnitsToTheMetre()
    {
        // Map space is the same size for every body, so the Moon's quarter-sized circumference
        // is spread over the whole of it and one lunar metre occupies 3.67 units.
        var moon = PlanetaryBodies.Moon.AsMapBody();
        Assert.Equal(6378137.0 / 1737400.0, moon.UnitScale, 9);
        Assert.Equal(moon.UnitScale, MercatorElevation.UnitsPerMetre(0, moon.UnitScale), 9);
    }

    [Fact]
    public void ACameraOverAnotherWorldReportsThatWorldsMetres()
    {
        var camera = new MapCamera { Width = 800, Height = 600, Resolution = 1000 };
        var earthGround = camera.GroundResolution;

        var engine = new TileRidgeEngine { Body = PlanetaryBodies.Mars.AsMapBody() };
        engine.Camera.Width = 800;
        engine.Camera.Height = 600;
        engine.Camera.Resolution = 1000;

        // The same resolution in map units is fewer real metres on a smaller world, by the ratio
        // of the radii and by nothing else.
        Assert.Equal(earthGround * 3389500.0 / 6378137.0, engine.Camera.GroundResolution, 6);
    }

    [Fact]
    public void TheGlobeBandMovesWithTheBodySoEveryWorldRollsUpAtTheSamePointOnTheWheel()
    {
        var globe = new GlobeOptions();
        PlanetView.ScaleGlobeTo(globe, PlanetaryBodies.Moon);
        Assert.Equal(2000.0 * 1737400.0 / 6378137.0, globe.StartResolution, 6);
        Assert.Equal(4.0, globe.FullResolution / globe.StartResolution, 9);

        // The earth's own numbers are what they always were.
        var earthLike = new GlobeOptions();
        Assert.Equal(2000.0, earthLike.StartResolution, 9);
    }

    [Fact]
    public void EveryBodyHasALayerAndEveryLayerSaysWhatItIsAndWhoToCredit()
    {
        foreach (var body in PlanetaryBodies.All)
        {
            Assert.NotEmpty(body.Layers);
            Assert.True(body.RadiusMetres > 0, body.Name);
            foreach (var layer in body.Layers)
            {
                Assert.False(string.IsNullOrWhiteSpace(layer.Label), body.Name);
                Assert.False(string.IsNullOrWhiteSpace(layer.Attribution), body.Name);
                // A format guessed wrong is a 404 the loader records as permanently absent.
                Assert.Contains(layer.Extension, new[] { "jpg", "png" });
                // A level past what the service published answers 200 with a blank tile.
                Assert.InRange(layer.MaxLevel, 0, 12);
            }
        }
    }

    [Fact]
    public void EveryBodyWithImageryHasNames()
    {
        foreach (var body in PlanetaryBodies.All)
            Assert.True(PlanetaryNames.For(body).Count > 0, $"{body.Name} has no gazetteer table");
    }

    [Fact]
    public void NamesAreInTheMapsOwnLongitudeRangeAndNotTheGazetteersOwn()
    {
        // The gazetteer publishes 0 to 360 east. Left as it comes, every feature past the
        // antimeridian lands on the far side of the world - and still looks like a label.
        foreach (var body in PlanetaryBodies.All)
        foreach (var feature in PlanetaryNames.For(body))
        {
            Assert.InRange(feature.Longitude, -180.0, 180.0);
            Assert.InRange(feature.Latitude, -90.0, 90.0);
        }
    }

    [Theory]
    // Coordinates straight from the IAU gazetteer, which is also where the tables come from -
    // so what this pins is that the build script did not mangle them on the way through.
    [InlineData("Mars", "Hellas Planitia", 70.50, -42.43)]
    [InlineData("Mars", "Olympus Mons", -133.80, 18.65)]
    [InlineData("Mars", "Valles Marineris", -58.59, -14.01)]
    [InlineData("Moon", "Mare Crisium", 59.10, 16.18)]
    [InlineData("Moon", "Oceanus Procellarum", -56.68, 20.67)]
    public void LandmarksAreWhereTheGazetteerSaysTheyAre(string body, string name, double lon, double lat)
    {
        var feature = PlanetaryNames.For(body).FirstOrDefault(f => f.Name == name);
        Assert.False(feature.Name is null, $"{name} is not in the {body} table");
        // A tolerance rather than a rounded comparison: xunit's decimal-places overload rounds
        // each side first, so 18.65 and 18.6528 land on 18.6 and 18.7 and read as a mismatch.
        Assert.True(Math.Abs(feature.Longitude - lon) < 0.02, $"{name} longitude {feature.Longitude}");
        Assert.True(Math.Abs(feature.Latitude - lat) < 0.02, $"{name} latitude {feature.Latitude}");
    }

    [Fact]
    public void NamesComeLargestFirst()
    {
        var mars = PlanetaryNames.For(PlanetaryBodies.Mars);
        for (var i = 1; i < mars.Count; i++)
            Assert.True(mars[i - 1].DiameterKm >= mars[i].DiameterKm, $"out of order at {i}");
    }

    [Fact]
    public void AWholePlanetViewNamesTheBasinsAndACloseOneNamesWhatIsInThem()
    {
        // One rule and one table, giving different answers at different scales: a feature is
        // worth a name when it is bigger than its own label and smaller than the frame.
        var planet = PlanetaryNames.Worth(PlanetaryBodies.Mars, 18_000, limit: 40).ToList();
        var close = PlanetaryNames.Worth(PlanetaryBodies.Mars, 300, limit: 40).ToList();

        Assert.NotEmpty(planet);
        Assert.NotEmpty(close);
        // Nothing the size of a continent survives at three hundred metres a pixel.
        Assert.True(close.Max(f => f.DiameterKm) < planet.Max(f => f.DiameterKm),
            $"close view still names {close.MaxBy(f => f.DiameterKm).Name}");
        Assert.True(close.Min(f => f.DiameterKm) < planet.Min(f => f.DiameterKm));
    }
}
