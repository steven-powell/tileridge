using Mapsui;
using TileRidge.Geo;
using TileRidge.Scene;
using Xunit;

namespace TileRidge.Planets.Tests;

/// <summary>
/// That an application drawing its own things on another world gets this world's metres.
///
/// <para>This is the half of the body work with no rendering in it and the most chance of being
/// quietly wrong, because the failure is not a crash or a blank frame - it is a circle of the
/// right shape and the wrong size, on a planet nobody has a feel for. On Mars everything given
/// in metres comes out 1.88 times too small if the scale is dropped anywhere along the way, and
/// there is nothing on screen to say so.</para>
/// </summary>
public class DrawingOnAnotherWorldTests
{
    private static readonly double MarsScale = PlanetaryBodies.Mars.AsMapBody().UnitScale;

    private static MapShape CircleAt(double lon, double lat, double radiusMetres)
    {
        var centre = GeoJson.ToMercator(lon, lat);
        return new MapShape
        {
            Kind = ShapeKind.Circle,
            Points = [centre],
            RadiusMetres = radiusMetres,
            Fill = new ShapeColour(1f, 0f, 0f),
        };
    }

    [Fact]
    public void ACircleOnMarsIsTheSizeMarsSaysItIs()
    {
        // The drawn ring, in map units, at the same place on two worlds. The map is the same size
        // for both, so a Martian metre must take 1.88 units where an earth metre takes one.
        var shape = CircleAt(0, 0, radiusMetres: 100_000);
        var onEarth = shape.OutlinePoints(circleSegments: 64);
        var onMars = shape.OutlinePoints(circleSegments: 64, unitScale: MarsScale);

        var earthRadius = Math.Abs(onEarth[0].X - shape.Points[0].X);
        var marsRadius = Math.Abs(onMars[0].X - shape.Points[0].X);
        Assert.True(earthRadius > 0);
        Assert.Equal(MarsScale, marsRadius / earthRadius, 6);
        // And 1.88 is a real difference, not a rounding: a hundred kilometres on Mars is nearly
        // twice as far round the map as a hundred kilometres on the earth.
        Assert.InRange(MarsScale, 1.8, 1.9);
    }

    [Fact]
    public void PickingACircleOnMarsAgreesWithWhereItIsDrawn()
    {
        // A point just inside the Martian circle and well outside the earth-sized one. Drop the
        // scale in the hit test and a click lands on nothing, on a shape plainly under the
        // pointer.
        var shape = CircleAt(0, 0, radiusMetres: 100_000);
        var earthUnits = Math.Abs(shape.OutlinePoints(64)[0].X - shape.Points[0].X);
        var probe = new MPoint(shape.Points[0].X + earthUnits * 1.4, shape.Points[0].Y);

        Assert.True(ShapeHitTest.Hits(shape, probe, toleranceUnits: 0, unitScale: MarsScale),
            "the point is inside the circle as Mars draws it");
        Assert.False(ShapeHitTest.Hits(shape, probe, toleranceUnits: 0),
            "and outside it as the earth would");
    }

    [Fact]
    public void AMarkerStandsAsHighAboveMarsAsItWasAskedTo()
    {
        var marker = new MapMarker(0, 0) { GroundMetres = 1000 };
        var onEarth = MarkerLayer.GroundUnits(marker);
        var onMars = MarkerLayer.GroundUnits(marker, MarsScale);
        Assert.True(onEarth > 0);
        Assert.Equal(MarsScale, onMars / onEarth, 6);
    }

    [Fact]
    public void TheEngineHandsItsBodysScaleToTheThingsThatNeedIt()
    {
        // Not the helpers in isolation - the engine, which is where the scale has to actually
        // arrive. A shape picked through the engine on Mars must use Mars's metres.
        var engine = new TileRidgeEngine { Body = PlanetaryBodies.Mars.AsMapBody() };
        engine.Camera.Width = 900;
        engine.Camera.Height = 600;
        engine.Camera.Resolution = 500;

        // Twenty kilometres: 40 px of the frame on the earth, 75 on Mars. A click 56 px out is
        // inside the Martian circle and outside the earth-sized one, so the engine's answer says
        // which scale actually reached the hit test.
        var shape = CircleAt(0, 0, radiusMetres: 20_000);
        engine.Shapes.Add(shape);

        Assert.Same(shape, engine.ShapeAt(450 + 56, 300, tolerancePixels: 0));
        Assert.Null(engine.ShapeAt(450 + 100, 300, tolerancePixels: 0));
    }

    [Fact]
    public void OnTheEarthNothingMoved()
    {
        // The whole of the body work rests on this: a call that names no body behaves as it did
        // before any of them existed.
        var shape = CircleAt(10, 50, radiusMetres: 5_000);
        var withDefault = shape.OutlinePoints(32);
        var withOne = shape.OutlinePoints(32, unitScale: 1.0);
        for (var i = 0; i < withDefault.Count; i++)
        {
            Assert.Equal(withDefault[i].X, withOne[i].X, 9);
            Assert.Equal(withDefault[i].Y, withOne[i].Y, 9);
        }
    }
}
