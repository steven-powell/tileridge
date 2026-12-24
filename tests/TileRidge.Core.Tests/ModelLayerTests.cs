using System.Numerics;
using TileRidge.ModelFiles;
using TileRidge.Scene;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// The placed-model layer, as a live feed of moving things uses it.
///
/// The thing being pinned down is the cost of movement. Moving a model used to mean removing it
/// and adding it back, which is a full scan apiece: at ten thousand placements that was measured
/// at 1,131 ms a tick against 2 ms for the same work done in place. Nothing here times anything -
/// a timing test on a build machine says more about the machine than the code - but the shape
/// that makes the difference is checked: one lookup by id, one notification for a batch, and a
/// count instead of a scan.
/// </summary>
public class ModelLayerTests
{
    private static ModelMesh Mesh(float size = 4f)
    {
        var b = new MeshBuilder();
        b.AddBox(new Vector3(0, 0, 0), size, size, size);
        return new ModelMesh
        {
            Parts = [new ModelPart
            {
                Vertices = b.Vertices,
                Indices = b.Indices,
                Colour = new ShapeColour(1f, 1f, 1f),
            }],
            Min = new Vector3(-size / 2, -size / 2, 0),
            Max = new Vector3(size / 2, size / 2, size),
            Name = "box",
        };
    }

    private static MapModelPlacement Placed(string id, double x = 0, double y = 0) =>
        new(id, x, y, Mesh());

    [Fact]
    public void FindsAPlacementById()
    {
        var layer = new ModelLayer();
        layer.Add(Placed("a", 10, 20));
        layer.Add(Placed("b", 30, 40));

        Assert.Equal(30, layer.Find("b")!.X);
        Assert.Null(layer.Find("c"));
    }

    [Fact]
    public void MovesAPlacementInPlace()
    {
        var layer = new ModelLayer();
        layer.Add(Placed("a", 10, 20));

        Assert.True(layer.MoveTo("a", 100, 200, yawDegrees: 90, metresAboveGround: 300));

        var p = layer.Find("a")!;
        Assert.Equal(100, p.X);
        Assert.Equal(200, p.Y);
        Assert.Equal(90, p.YawDegrees);
        Assert.Equal(300, p.MetresAboveGround);
        // The same object, not a replacement: a caller holding a reference still holds the track.
        Assert.Same(p, layer.Placements[0]);
    }

    [Fact]
    public void LeavesOutArgumentsAlone()
    {
        var layer = new ModelLayer();
        layer.Add(new MapModelPlacement("a", 10, 20, Mesh(), yawDegrees: 45, metresAboveGround: 7));

        Assert.True(layer.MoveTo("a", 11, 21));

        var p = layer.Find("a")!;
        Assert.Equal(45, p.YawDegrees);
        Assert.Equal(7, p.MetresAboveGround);
    }

    [Fact]
    public void RefusesToMoveSomethingThatIsNotThere()
    {
        var layer = new ModelLayer();
        Assert.False(layer.MoveTo("nobody", 1, 2));
    }

    /// <summary>
    /// A model that moves keeps standing where it was while the new ground is looked up.
    ///
    /// The alternative is to null the height, which stops it being drawn at all: a track that
    /// blinks out every time it moves is worse than one a few metres off for a frame.
    /// </summary>
    [Fact]
    public void KeepsItsLastHeightWhileTheNewOneIsFound()
    {
        var layer = new ModelLayer();
        var p = Placed("a", 10, 20);
        p.GroundMetres = 500f;
        layer.Add(p);
        Assert.False(layer.AwaitingGround);

        layer.MoveTo("a", 1000, 2000);

        Assert.Equal(500f, p.GroundMetres);       // still drawn, at the old height
        Assert.True(layer.AwaitingGround);        // and queued for a fresh look
    }

    [Fact]
    public void SuppliedGroundSkipsTheLookupEntirely()
    {
        var layer = new ModelLayer();
        var p = Placed("a");
        p.GroundMetres = 500f;
        layer.Add(p);

        layer.MoveTo("a", 1000, 2000, groundMetres: 900f);

        Assert.Equal(900f, p.GroundMetres);
        Assert.False(layer.AwaitingGround);
    }

    [Fact]
    public void UpsertAddsThenMoves()
    {
        var layer = new ModelLayer();
        var mesh = Mesh();

        Assert.True(layer.Upsert("a", 10, 20, mesh));
        Assert.False(layer.Upsert("a", 30, 40, mesh));

        Assert.Equal(1, layer.Count);
        Assert.Equal(30, layer.Find("a")!.X);
    }

    [Fact]
    public void UpsertCanReclassifyATrack()
    {
        var layer = new ModelLayer();
        var car = Mesh(4);
        var aircraft = Mesh(40);
        layer.Upsert("a", 10, 20, car);

        layer.Upsert("a", 10, 20, aircraft, metresAboveGround: 2000);

        Assert.Same(aircraft, layer.Find("a")!.Mesh);
        Assert.Equal(2000, layer.Find("a")!.MetresAboveGround);
    }

    [Fact]
    public void ABatchRaisesOneChange()
    {
        var layer = new ModelLayer();
        for (var i = 0; i < 50; i++) layer.Add(Placed($"t{i}"));

        var raised = 0;
        layer.Changed += () => raised++;

        using (layer.BeginUpdate())
            for (var i = 0; i < 50; i++) layer.MoveTo($"t{i}", i, i, groundMetres: 0f);

        Assert.Equal(1, raised);
    }

    [Fact]
    public void NestedBatchesRaiseOnceAtTheOutermost()
    {
        var layer = new ModelLayer();
        layer.Add(Placed("a"));
        var raised = 0;
        layer.Changed += () => raised++;

        using (layer.BeginUpdate())
        {
            using (layer.BeginUpdate()) layer.MoveTo("a", 1, 1, groundMetres: 0f);
            Assert.Equal(0, raised);
            layer.MoveTo("a", 2, 2, groundMetres: 0f);
        }

        Assert.Equal(1, raised);
    }

    [Fact]
    public void ABatchThatChangesNothingRaisesNothing()
    {
        var layer = new ModelLayer();
        var raised = 0;
        layer.Changed += () => raised++;

        using (layer.BeginUpdate()) { }

        Assert.Equal(0, raised);
    }

    [Fact]
    public void MovingOneThingRaisesOneChange()
    {
        var layer = new ModelLayer();
        layer.Add(Placed("a"));
        var raised = 0;
        layer.Changed += () => raised++;

        layer.MoveTo("a", 1, 1);

        Assert.Equal(1, raised);
    }

    [Fact]
    public void RetainKeepsOnlyWhatTheSweepSaw()
    {
        var layer = new ModelLayer();
        foreach (var id in new[] { "a", "b", "c", "d" }) layer.Add(Placed(id));

        var gone = layer.Retain(new HashSet<string> { "b", "d" });

        Assert.Equal(2, gone);
        Assert.Equal(2, layer.Count);
        Assert.Null(layer.Find("a"));
        Assert.NotNull(layer.Find("b"));
        // The index goes with them, or a later Upsert would move something that is not there.
        Assert.True(layer.Upsert("a", 1, 2, Mesh()));
    }

    [Fact]
    public void RemovingTakesTheIndexWithIt()
    {
        var layer = new ModelLayer();
        layer.Add(Placed("a"));

        Assert.Equal(1, layer.RemoveById("a"));
        Assert.Null(layer.Find("a"));
        Assert.False(layer.MoveTo("a", 1, 2));
        Assert.Equal(0, layer.RemoveById("a"));
    }

    /// <summary>
    /// Two placements may share an id, as they always could: RemoveById returns a count because
    /// of it. Only the first is reachable by id, and removing takes both.
    /// </summary>
    [Fact]
    public void DuplicateIdsStillRemoveTogether()
    {
        var layer = new ModelLayer();
        layer.Add(Placed("pyramid", 1, 1));
        layer.Add(Placed("pyramid", 2, 2));

        Assert.Equal(1, layer.Find("pyramid")!.X);
        Assert.Equal(2, layer.RemoveById("pyramid"));
        Assert.Equal(0, layer.Count);
    }

    /// <summary>
    /// The waiting count has to survive every path that changes it, because the renderer reads it
    /// once a frame to decide whether to look anything up at all. Left too high it samples terrain
    /// for nothing forever; left too low a model never arrives.
    /// </summary>
    [Fact]
    public void TheWaitingCountSurvivesEveryPath()
    {
        var layer = new ModelLayer();
        layer.Add(Placed("a"));
        Assert.True(layer.AwaitingGround);

        layer.Find("a")!.GroundMetres = 100f;
        Assert.False(layer.AwaitingGround);

        layer.MoveTo("a", 5, 5);
        Assert.True(layer.AwaitingGround);

        layer.MoveTo("a", 6, 6, groundMetres: 100f);
        Assert.False(layer.AwaitingGround);

        layer.MoveTo("a", 7, 7);
        Assert.True(layer.AwaitingGround);
        layer.RemoveById("a");
        Assert.False(layer.AwaitingGround);

        layer.Add(Placed("b"));
        Assert.True(layer.AwaitingGround);
        layer.Clear();
        Assert.False(layer.AwaitingGround);

        layer.Upsert("c", 1, 1, Mesh(), groundMetres: 3f);
        Assert.False(layer.AwaitingGround);
        layer.Retain(new HashSet<string>());
        Assert.False(layer.AwaitingGround);
    }

    [Fact]
    public void AnAltitudeIsCarriedFromTheConstructor()
    {
        var p = new MapModelPlacement("a", 1, 2, Mesh(), metresAboveGround: 450);
        Assert.Equal(450, p.MetresAboveGround);
        Assert.Equal(0, new MapModelPlacement("b", 1, 2, Mesh()).MetresAboveGround);
    }

    /// <summary>
    /// A model's own vertices carry no ground height, and the altitude in the renderer depends on
    /// it: the engine applies the terrain exaggeration to the instance's height on the processor
    /// and hands the shader an unstretched scale, which is only equivalent while the per-vertex
    /// ground term is zero. A mesh that carried one would have it multiplied by the wrong thing.
    /// </summary>
    [Fact]
    public void ModelVerticesCarryNoGroundOfTheirOwn()
    {
        float[][] everyModel =
        [
            Mesh().Parts[0].Vertices,
            Models.Car().Vertices, Models.Person().Vertices, Models.Pin().Vertices,
            Models.ConiferCanopy().Vertices, Models.BroadleafCanopy().Vertices,
        ];
        foreach (var vertices in everyModel)
        {
            Assert.NotEmpty(vertices);
            for (var v = 0; v + MeshBuilder.Stride <= vertices.Length; v += MeshBuilder.Stride)
                Assert.Equal(0f, vertices[v + 6]);
        }
    }

    /// <summary>
    /// Adding while something walks the list throws, as a plain list does.
    ///
    /// Not a thread-safety guarantee and not evidence of one: this is the same thread, and it
    /// catches only the case the list version check can see. A second thread writing a coordinate
    /// while the renderer reads it would not trip this and would not throw at all, which is why
    /// the layer documents one thread rather than defending against two.
    /// </summary>
    [Fact]
    public void AddingWhileWalkingTheListThrows()
    {
        var layer = new ModelLayer();
        for (var i = 0; i < 8; i++) layer.Add(Placed($"t{i}"));

        Assert.Throws<InvalidOperationException>(() =>
        {
            foreach (var _ in layer.Placements) layer.Add(Placed("late"));
        });
    }

    /// <summary>A copy is safe to hold while the layer changes under it.</summary>
    [Fact]
    public void ASnapshotSurvivesAChange()
    {
        var layer = new ModelLayer();
        layer.Add(Placed("a"));
        var snapshot = layer.Snapshot();

        layer.Clear();

        Assert.Single(snapshot);
        Assert.Equal("a", snapshot[0].Id);
        Assert.Equal(0, layer.Count);
    }

    /// <summary>
    /// The same object in two places would move in both at once and would be counted twice while
    /// it waited for the ground, so it is refused rather than half-supported.
    /// </summary>
    [Fact]
    public void APlacementBelongsToOneLayer()
    {
        var layer = new ModelLayer();
        var other = new ModelLayer();
        var p = Placed("a");
        layer.Add(p);

        Assert.Throws<ArgumentException>(() => other.Add(p));
        Assert.Throws<ArgumentException>(() => layer.Add(p));

        layer.RemoveById("a");
        other.Add(p);                       // free again once it has left
        Assert.Equal(1, other.Count);
    }

    /// <summary>
    /// Stating the height from outside has to reach the layer's tally, or it samples terrain for
    /// something that is already standing on it, every frame, for ever.
    /// </summary>
    [Fact]
    public void StatingTheHeightFromOutsideStillCounts()
    {
        var layer = new ModelLayer();
        var p = Placed("a");
        layer.Add(p);
        Assert.True(layer.AwaitingGround);

        p.GroundMetres = 42f;               // the property, not the layer

        Assert.False(layer.AwaitingGround);
    }

    /// <summary>
    /// A batch with one placement in it that is already somewhere leaves nothing behind, rather
    /// than adding the ones before it and throwing on the rest.
    /// </summary>
    [Fact]
    public void ABadBatchAddsNothingAtAll()
    {
        var layer = new ModelLayer();
        var other = new ModelLayer();
        var taken = Placed("taken");
        other.Add(taken);

        Assert.Throws<ArgumentException>(() =>
            layer.AddRange([Placed("a"), Placed("b"), taken, Placed("c")]));

        Assert.Equal(0, layer.Count);
        Assert.False(layer.AwaitingGround);
    }

    [Fact]
    public void TheSymbolFloorIsOffByDefault()
    {
        Assert.Equal(0, new ModelLayer().MinimumPixels);
    }
}
