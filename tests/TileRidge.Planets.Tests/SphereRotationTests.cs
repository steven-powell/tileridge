using System.Numerics;
using Xunit;

namespace TileRidge.Planets.Tests;

/// <summary>
/// That a sphere drawn directly - not through a map camera - faces the way an ephemeris asked.
///
/// <para>Every one of these puts a named feature in view space and says which side of the middle
/// it has to land on. That is the only check worth making here: a rotation built with its three
/// turns in the wrong order, or with one of them backwards, still produces a perfectly
/// convincing planet, and the only thing that distinguishes it is where a crater you can name
/// ends up.</para>
///
/// <para>View space here is the usual one: +X right, +Y up, -Z towards the viewer. So a point
/// facing the observer has <b>negative Z</b>.</para>
/// </summary>
public class SphereRotationTests
{
    /// <summary>A point on the unit sphere in the body's own frame: +X at lon 0, +Z at the north pole.</summary>
    private static Vector3 OnBody(double lonDegrees, double latDegrees)
    {
        var lon = lonDegrees * Math.PI / 180.0;
        var lat = latDegrees * Math.PI / 180.0;
        return new Vector3(
            (float)(Math.Cos(lat) * Math.Cos(lon)),
            (float)(Math.Cos(lat) * Math.Sin(lon)),
            (float)Math.Sin(lat));
    }

    private static Vector3 Seen(BodyOrientation orientation, double lon, double lat)
        => Vector3.Transform(OnBody(lon, lat), orientation.ToViewRotation());

    // Mare Crisium: 59.1 east, 16.2 north.
    private const double CrisiumLon = 59.1037;
    private const double CrisiumLat = 16.1774;

    [Fact]
    public void TheSubObserverPointFacesTheViewer()
    {
        foreach (var (lon, lat) in new[] { (0.0, 0.0), (120.0, 0.0), (-45.0, 30.0), (10.0, -60.0) })
        {
            var p = Seen(new BodyOrientation(lon, lat), lon, lat);
            Assert.True(p.Z < -0.99, $"sub-observer ({lon}, {lat}) is at z={p.Z:F3}, and should be at -1");
            Assert.True(Math.Abs(p.X) < 0.02 && Math.Abs(p.Y) < 0.02,
                $"and in the middle, not at ({p.X:F3}, {p.Y:F3})");
        }
    }

    [Fact]
    public void TheOppositeFaceIsRoundTheBack()
    {
        var p = Seen(BodyOrientation.Front, 180, 0);
        Assert.True(p.Z > 0.99, $"the antipode is at z={p.Z:F3} and should be at +1");
    }

    [Fact]
    public void WithThePoleUpAFeatureInTheNorthEastIsUpAndToTheRight()
    {
        var p = Seen(BodyOrientation.Front, CrisiumLon, CrisiumLat);
        Assert.True(p.Z < 0, "Mare Crisium should be on the near side");
        Assert.True(p.X > 0.3, $"and east of the middle; x={p.X:F3}");
        Assert.True(p.Y > 0.1, $"and north of it; y={p.Y:F3}");
    }

    [Fact]
    public void TheNorthPoleIsAtTheTopOfTheFrame()
    {
        var north = Seen(BodyOrientation.Front, 0, 90);
        Assert.True(north.Y > 0.99, $"the north pole is at y={north.Y:F3} and should be at +1");
    }

    [Fact]
    public void APositionAngleOfNinetyTurnsTheWholeBodyAnticlockwise()
    {
        // The pole 90 degrees anticlockwise from up points left; what was on the right is now at
        // the top. Reversed, it goes to the bottom, and still looks like a planet.
        var before = Seen(BodyOrientation.Front, CrisiumLon, CrisiumLat);
        var after = Seen(new BodyOrientation(0, 0, 90), CrisiumLon, CrisiumLat);
        Assert.True(after.Y > 0.3, $"it should be above the middle; y={after.Y:F3}");
        // An anticlockwise quarter turn: what was x becomes y, and what was y becomes -x. Said
        // exactly, which is stricter than any "near the centre line" could be - Mare Crisium is
        // sixteen degrees north, so after the turn it is sixteen degrees off the vertical and a
        // loose bound on x either admits a sign error or rejects the truth.
        Assert.Equal(before.X, after.Y, 3);
        Assert.Equal(-before.Y, after.X, 3);
        // And nothing moved towards or away from the viewer.
        Assert.Equal(before.Z, after.Z, 3);
    }

    [Fact]
    public void TiltingTheSubObserverLatitudeNorthBringsTheNorthPoleTowardsTheViewer()
    {
        // Looking at 40 north, the pole has swung towards you: still above the middle, and
        // nearer. A sign error here hides the pole behind the body instead.
        var level = Seen(BodyOrientation.Front, 0, 90);
        var tipped = Seen(new BodyOrientation(0, 40), 0, 90);
        Assert.True(tipped.Y > 0.5, $"the pole should still be high; y={tipped.Y:F3}");
        Assert.True(tipped.Z < level.Z, $"and nearer than before; z={tipped.Z:F3} against {level.Z:F3}");
    }

    [Fact]
    public void TheRotationIsRigid()
    {
        // No scale and no shear crept in: lengths and angles survive, which is what lets a
        // caller scale by the radius afterwards and get a sphere rather than an egg.
        var m = new BodyOrientation(37, -21, 63).ToViewRotation();
        foreach (var v in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, Vector3.Normalize(new Vector3(1, 2, 3)) })
            Assert.Equal(1.0f, Vector3.Transform(v, m).Length(), 4);
        var a = Vector3.Transform(Vector3.UnitX, m);
        var b = Vector3.Transform(Vector3.UnitY, m);
        Assert.Equal(0.0f, Vector3.Dot(a, b), 4);
    }
}
