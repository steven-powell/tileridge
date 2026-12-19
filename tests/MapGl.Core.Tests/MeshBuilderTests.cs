using System.Numerics;
using MapGl.Scene;
using Xunit;

namespace MapGl.Tests;

/// <summary>
/// The solid renderer culls back faces, so a mesh wound the wrong way renders inside-out and
/// looks like a hole rather than an error. Winding is therefore checked, not assumed.
/// </summary>
public class MeshBuilderTests
{
    private static IEnumerable<(Vector3 P, Vector3 N)> Faces(MeshBuilder m)
    {
        var v = m.Vertices;
        for (int i = 0; i < v.Length; i += MeshBuilder.Stride)
            yield return (new Vector3(v[i], v[i + 1], v[i + 2]), new Vector3(v[i + 3], v[i + 4], v[i + 5]));
    }

    [Fact]
    public void ABoxIsClosedAndFacesOutward()
    {
        var m = new MeshBuilder();
        m.AddBox(new Vector3(0, 0, 0), 2, 4, 3);

        Assert.Equal(12, m.TriangleCount);          // six quads

        // Every normal must point away from the centre of the box.
        var centre = new Vector3(0, 0, 1.5f);
        foreach (var (p, n) in Faces(m))
        {
            var outward = Vector3.Dot(Vector3.Normalize(p - centre), n);
            Assert.True(outward > 0, $"face at {p} with normal {n} points inward");
        }
    }

    [Fact]
    public void AnExtrudedSquareHasWallsAndARoof()
    {
        var ring = new List<Vector2> { new(0, 0), new(10, 0), new(10, 10), new(0, 10) };
        var m = new MeshBuilder();
        m.AddExtrudedPolygon(ring, baseZ: 0, height: 20);

        // Four walls of two triangles, plus a roof of two.
        Assert.Equal(10, m.TriangleCount);

        // The walls' upper corners also sit at roof height, so the roof is identified by its
        // normal rather than by height.
        var roof = Faces(m).Where(f => f.N.Z > 0.9f).ToList();
        Assert.Equal(6, roof.Count);                        // two triangles
        Assert.All(roof, f => Assert.Equal(20f, f.P.Z, 3));
        Assert.DoesNotContain(Faces(m), f => f.N.Z < -0.9f && f.P.Z > 0.1f);   // no downward roof
    }

    [Fact]
    public void AClockwiseRingIsFlippedRatherThanDrawnInsideOut()
    {
        // OpenStreetMap does not promise a winding direction, so both must work.
        var ccw = new List<Vector2> { new(0, 0), new(10, 0), new(10, 10), new(0, 10) };
        var cw = new List<Vector2>(ccw);
        cw.Reverse();

        var a = new MeshBuilder(); a.AddExtrudedPolygon(ccw, 0, 5);
        var b = new MeshBuilder(); b.AddExtrudedPolygon(cw, 0, 5);

        Assert.Equal(a.TriangleCount, b.TriangleCount);
        var roofB = Faces(b).Where(f => f.N.Z > 0.9f).ToList();
        Assert.Equal(6, roofB.Count);
        Assert.All(roofB, f => Assert.Equal(5f, f.P.Z, 3));

        // And the walls must face outward, which is what the flip is really for.
        var centre = new Vector2(5, 5);
        foreach (var (p, n) in Faces(b).Where(f => Math.Abs(f.N.Z) < 0.1f))
        {
            var outward = Vector2.Dot(Vector2.Normalize(new Vector2(p.X, p.Y) - centre), new Vector2(n.X, n.Y));
            Assert.True(outward > -0.01f, $"wall at {p} faces inward");
        }
    }

    [Fact]
    public void TriangulationCoversTheWholeFootprint()
    {
        // An L shape: a convex-only triangulator would get the area wrong.
        var ring = new List<Vector2> { new(0, 0), new(6, 0), new(6, 2), new(2, 2), new(2, 6), new(0, 6) };
        var tris = MeshBuilder.Triangulate(ring);

        double area = tris.Sum(t => Math.Abs(
            (t.B.X - t.A.X) * (t.C.Y - t.A.Y) - (t.B.Y - t.A.Y) * (t.C.X - t.A.X)) * 0.5);
        Assert.Equal(Math.Abs(MeshBuilder.SignedArea(ring)), area, 2);
        Assert.Equal(ring.Count - 2, tris.Count);
    }

    [Fact]
    public void GroundHeightIsWrittenIntoEveryVertex()
    {
        // A district is one mesh, so each building has to carry its own ground elevation; a
        // single height for all of them buries the low ones and floats the high ones.
        var m = new MeshBuilder();
        m.Ground = 12.5f;
        m.AddBox(new Vector3(0, 0, 0), 2, 2, 2);
        m.Ground = -3f;
        m.AddBox(new Vector3(10, 0, 0), 2, 2, 2);

        var v = m.Vertices;
        var grounds = new List<float>();
        for (int i = 0; i < v.Length; i += MeshBuilder.Stride) grounds.Add(v[i + 6]);

        Assert.Equal(m.VertexCount, grounds.Count);
        Assert.Equal(grounds.Count / 2, grounds.Count(g => g == 12.5f));
        Assert.Equal(grounds.Count / 2, grounds.Count(g => g == -3f));
    }

    [Fact]
    public void ModelsAreRoughlyLifeSized()
    {
        float Height(MeshBuilder m) => Faces(m).Max(f => f.P.Z);
        Assert.InRange(Height(Models.Car()), 1.2f, 1.6f);
        Assert.InRange(Height(Models.Person()), 1.6f, 1.9f);
    }
}
