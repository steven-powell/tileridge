using System.Numerics;
using TileRidge.ModelFiles;
using TileRidge.Scene;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// The bulk layer, as a caller with its own simulation uses it.
///
/// What it is for is handing over positions without the library keeping an object per thing, so
/// most of what matters here is that nothing is kept: a set is a mesh and a block of copies, and
/// refilling it replaces the block rather than reconciling it.
/// </summary>
public class InstanceLayerTests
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

    private static MapInstance[] Copies(int n)
    {
        var all = new MapInstance[n];
        for (var i = 0; i < n; i++) all[i] = new MapInstance { X = i * 10, Y = i * 5 };
        return all;
    }

    [Fact]
    public void ASetHoldsWhatItIsGiven()
    {
        var layer = new InstanceLayer();
        var set = layer.Add("cars", Mesh());

        set.Set(Copies(2_000));

        Assert.Equal(2_000, set.Count);
        Assert.Equal(1, layer.Count);
        Assert.Same(set, layer.Find("cars"));
    }

    /// <summary>
    /// A default-built copy is visible and full size. A struct's fields are zero without a
    /// constructor, which would make an array of them invisible things of no size, and a caller
    /// who filled in only positions would see nothing and have nothing to go on.
    /// </summary>
    [Fact]
    public void ACopyStartsVisibleAndFullSize()
    {
        var copy = new MapInstance { X = 1, Y = 2 };
        Assert.Equal(1f, copy.Scale);
        Assert.Equal(1f, copy.Colour.A);
        Assert.Equal(1f, copy.Colour.R);
    }

    /// <summary>
    /// Copied, not kept by reference. The renderer reads a set on its own schedule, so a caller
    /// still writing into the array it handed over would be changing what is being drawn.
    /// </summary>
    [Fact]
    public void TheCopiesAreCopied()
    {
        var layer = new InstanceLayer();
        var set = layer.Add("cars", Mesh());
        var mine = Copies(4);
        set.Set(mine);

        mine[0].X = 999_999;

        Assert.Equal(0, set.Copies[0].X);
    }

    [Fact]
    public void RefillingReplacesRatherThanAdds()
    {
        var layer = new InstanceLayer();
        var set = layer.Add("cars", Mesh());

        set.Set(Copies(50));
        set.Set(Copies(3));

        Assert.Equal(3, set.Count);
        Assert.Equal(3, set.Copies.Length);
    }

    /// <summary>
    /// Shrinking then growing again must not show the leftovers of the bigger block, which the
    /// array behind it still holds.
    /// </summary>
    [Fact]
    public void ShrinkingThenGrowingShowsNoLeftovers()
    {
        var layer = new InstanceLayer();
        var set = layer.Add("cars", Mesh());
        set.Set(Copies(100));
        set.Set(Copies(2));

        var fresh = new MapInstance[5];
        for (var i = 0; i < fresh.Length; i++) fresh[i] = new MapInstance { X = -1, Y = -1 };
        set.Set(fresh);

        Assert.Equal(5, set.Count);
        for (var i = 0; i < 5; i++) Assert.Equal(-1, set.Copies[i].X);
    }

    /// <summary>
    /// The revision is how the renderer knows to upload again, so every path that changes what
    /// should be on screen has to move it.
    /// </summary>
    [Fact]
    public void EveryChangeMovesTheRevision()
    {
        var layer = new InstanceLayer();
        var set = layer.Add("cars", Mesh());
        var changes = 0;
        layer.Changed += () => changes++;

        set.Set(Copies(10));
        set.Set(Copies(10));
        set.Clear();
        set.Visible = false;

        Assert.Equal(4, changes);
        Assert.Equal(0, set.Count);
        Assert.False(set.Visible);
    }

    [Fact]
    public void HidingTwiceOverRaisesNothingTheSecondTime()
    {
        var layer = new InstanceLayer();
        var set = layer.Add("cars", Mesh());
        set.Visible = false;
        var changes = 0;
        layer.Changed += () => changes++;

        set.Visible = false;

        Assert.Equal(0, changes);
    }

    [Fact]
    public void TwoSetsCannotShareAName()
    {
        var layer = new InstanceLayer();
        layer.Add("cars", Mesh());
        Assert.Throws<ArgumentException>(() => layer.Add("cars", Mesh()));
    }

    /// <summary>
    /// A removed set's buffers are still on the card, and a layer has no device to free them
    /// with. They are handed to the renderer, which has one and is on the right thread.
    /// </summary>
    [Fact]
    public void ARemovedSetIsLeftForTheRendererToFree()
    {
        var layer = new InstanceLayer();
        var set = layer.Add("cars", Mesh());
        set.Set(Copies(10));

        Assert.True(layer.Remove("cars"));

        Assert.Equal(0, layer.Count);
        Assert.Null(layer.Find("cars"));
        Assert.False(layer.Remove("cars"));
        // And the set itself still holds its copies, so re-adding it costs nothing to rebuild.
        Assert.Equal(10, set.Count);
    }

    [Fact]
    public void ClearingLeavesEverySetForTheRenderer()
    {
        var layer = new InstanceLayer();
        layer.Add("a", Mesh());
        layer.Add("b", Mesh());

        layer.Clear();

        Assert.Equal(0, layer.Count);
        // And the names are free again.
        layer.Add("a", Mesh());
        Assert.Equal(1, layer.Count);
    }

    /// <summary>
    /// A copy starts white because white is the colour that leaves a mesh looking like itself:
    /// the renderer multiplies each part's own material into it, so a model of twelve coloured
    /// parts arrives in its twelve colours rather than in one.
    ///
    /// Checked here as the contract the engine relies on. The first version of the bulk pass
    /// took the copy's colour outright, and seven hundred figures in navy suits with skin-toned
    /// faces all came out plain white.
    /// </summary>
    [Fact]
    public void WhiteIsTheColourThatChangesNothing()
    {
        var copy = new MapInstance();
        Assert.Equal(1f, copy.Colour.R);
        Assert.Equal(1f, copy.Colour.G);
        Assert.Equal(1f, copy.Colour.B);

        // And a part's material multiplied by it is the material unchanged.
        var material = new ShapeColour(0.18f, 0.21f, 0.35f);
        Assert.Equal(material.R, material.R * copy.Colour.R);
        Assert.Equal(material.G, material.G * copy.Colour.G);
        Assert.Equal(material.B, material.B * copy.Colour.B);
    }

    [Fact]
    public void TheSymbolFloorIsOffByDefault()
    {
        Assert.Equal(0, new InstanceLayer().MinimumPixels);
    }
}
