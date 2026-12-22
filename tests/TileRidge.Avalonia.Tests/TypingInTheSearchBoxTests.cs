using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using TileRidge.Samples;
using Xunit;

namespace TileRidge.Avalonia.Tests;

/// <summary>
/// Typing a place name must not work the map.
///
/// Reported from the Vulkan demo: "I can't left click and move around anymore… if I type 'T' it
/// turns 3d on/off". Both halves were one fault. The panel listened for single letters on the
/// window root with <c>RoutingStrategies.Tunnel</c>, so every key was acted on before the focused
/// text box ever saw it — and a place name is full of them. "Toronto" alone toggled the terrain
/// twice, the labels overlay three times, and detached the control on the R; the 'd' in
/// "Amsterdam" switched on draw mode, which takes the left button away from panning, so the map
/// went dead to the mouse with no visible cause.
/// </summary>
public class TypingInTheSearchBoxTests
{
    public static TheoryData<string> BothControls => new() { "OpenGL", "Vulkan" };

    /// <summary>
    /// Both Avalonia controls, because the report came from the Vulkan demo and the existing
    /// input tests build each control on its own, with no panel to steal the keys.
    /// </summary>
    private static (Window Window, ITileRidgeView Map, Control Root) Build(string backend)
    {
        ITileRidgeView map = backend == "Vulkan"
            ? new global::TileRidge.Avalonia.Vulkan.TileRidgeVulkanControl { Width = 800, Height = 600 }
            : new TileRidgeControl { Width = 800, Height = 600 };
        map.Camera.CenterX = 544000;
        map.Camera.CenterY = 6868000;
        map.Camera.Resolution = 19.1;
        map.Camera.Width = 800;
        map.Camera.Height = 600;

        var root = new MapSamplePanel(map).Build();
        var window = new Window { Width = 900, Height = 700, Content = root };
        window.Show();
        return (window, map, root);
    }

    private static IEnumerable<Control> Walk(ILogical node)
    {
        foreach (var child in node.LogicalChildren)
        {
            if (child is Control c) yield return c;
            foreach (var deeper in Walk(child)) yield return deeper;
        }
    }

    private static TextBox SearchBox(Control root) =>
        Walk(root).OfType<TextBox>().Single(t => (t.PlaceholderText ?? "").Contains("town", StringComparison.OrdinalIgnoreCase));

    /// <summary>Every letter and digit, typed into the box, must leave the map alone.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(BothControls))]
    public void Typing_a_place_name_does_not_work_the_map(string backend)
    {
        var (window, map, root) = Build(backend);
        var box = SearchBox(root);
        box.Focus();

        var before = (
            Terrain: map.Engine.TerrainOptions.Enabled,
            Shade: map.Engine.HillshadeStrength,
            Pitch: map.Camera.Pitch,
            Bearing: map.Camera.Bearing,
            Projection: map.Camera.Projection,
            Spin: map.Engine.SpinDegreesPerSecond,
            Draw: map.Input.DrawMode,
            Markers: map.Engine.Markers.Count);

        // The whole alphabet and the digits: a search box takes any of them.
        foreach (var key in Enum.GetValues<Key>().Where(IsTypable))
            window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);

        Assert.Equal(before.Terrain, map.Engine.TerrainOptions.Enabled);
        Assert.Equal(before.Shade, map.Engine.HillshadeStrength, 6);
        Assert.Equal(before.Pitch, map.Camera.Pitch, 6);
        Assert.Equal(before.Bearing, map.Camera.Bearing, 6);
        Assert.Equal(before.Projection, map.Camera.Projection);
        Assert.Equal(before.Spin, map.Engine.SpinDegreesPerSecond, 6);
        Assert.Equal(before.Draw, map.Input.DrawMode);
        Assert.Equal(before.Markers, map.Engine.Markers.Count);

        static bool IsTypable(Key k) =>
            (k >= Key.A && k <= Key.Z) || (k >= Key.D0 && k <= Key.D9) || k == Key.Space;
    }

    /// <summary>
    /// The reported symptom, stated as itself: after typing, the left button still pans.
    /// </summary>
    [AvaloniaTheory]
    [MemberData(nameof(BothControls))]
    public void Left_drag_still_pans_after_typing_in_the_box(string backend)
    {
        var (window, map, root) = Build(backend);
        var box = SearchBox(root);
        box.Focus();

        var centreBeforeTyping = map.Camera.CenterX;
        // Keys and the text they produce, because they are separate events: the shortcuts fired
        // on the key, while what lands in the box comes from the text input after it.
        foreach (var ch in "amsterdam")
        {
            window.KeyPress(Enum.Parse<Key>(char.ToUpperInvariant(ch).ToString()), RawInputModifiers.None, PhysicalKey.None, ch.ToString());
            window.KeyTextInput(ch.ToString());
        }

        // The point of the whole change: the name is in the box, the box still has it, and the
        // map has not moved an inch while it was typed.
        Assert.Equal("amsterdam", box.Text);
        Assert.True(box.IsFocused, "the search box lost focus while a name was being typed into it");
        Assert.Equal(centreBeforeTyping, map.Camera.CenterX, 6);

        var startX = map.Camera.CenterX;
        window.MouseDown(new Point(400, 300), MouseButton.Left);
        window.MouseMove(new Point(500, 300));
        window.MouseUp(new Point(500, 300), MouseButton.Left);

        Assert.False(map.Input.DrawMode, "typing switched on draw mode, which takes the left button from panning");
        Assert.True(map.Camera.CenterX < startX - 1,
            $"left-drag did not pan after typing: centre went {startX:F1} -> {map.Camera.CenterX:F1}");
    }
}
