using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Xunit;

namespace TileRidge.Avalonia.Tests;

/// <summary>
/// The same input checks as <see cref="PointerInputTests"/>, against the Vulkan control.
///
/// It is a plain <c>Control</c> that paints through the compositor, which is exactly the shape
/// that gave the OpenGL control no hit-test geometry and sent every click past it while the
/// keyboard carried on working. Headless Avalonia has no Vulkan device, so the control never
/// starts one — which is the point: input must route whether or not a GPU is present.
/// </summary>
public class VulkanControlInputTests
{
    private static (Window window, global::TileRidge.Avalonia.Vulkan.TileRidgeVulkanControl map) Build()
    {
        var map = new global::TileRidge.Avalonia.Vulkan.TileRidgeVulkanControl();
        map.Camera.CenterX = 544000;
        map.Camera.CenterY = 6868000;
        map.Camera.Resolution = 19.1;
        map.Camera.Width = 800;
        map.Camera.Height = 600;

        var window = new Window { Width = 800, Height = 600, Content = map };
        window.Show();
        return (window, map);
    }

    [AvaloniaFact]
    public void LeftDrag_PansTheMap()
    {
        var (window, map) = Build();
        var startX = map.Camera.CenterX;

        window.MouseDown(new Point(400, 300), MouseButton.Left);
        window.MouseMove(new Point(500, 300));
        window.MouseUp(new Point(500, 300), MouseButton.Left);

        Assert.True(map.Camera.CenterX < startX - 1,
            $"left-drag did not pan: centre went {startX:F1} -> {map.Camera.CenterX:F1}");
    }

    [AvaloniaFact]
    public void RightDrag_TiltsAndRotates()
    {
        var (window, map) = Build();
        var startPitch = map.Camera.Pitch;
        var startBearing = map.Camera.Bearing;

        window.MouseDown(new Point(400, 300), MouseButton.Right);
        window.MouseMove(new Point(460, 240));
        window.MouseUp(new Point(460, 240), MouseButton.Right);

        Assert.True(map.Camera.Pitch > startPitch + 0.5, $"pitch {startPitch} -> {map.Camera.Pitch}");
        Assert.True(map.Camera.Bearing > startBearing + 0.5, $"bearing {startBearing} -> {map.Camera.Bearing}");
    }

    [AvaloniaFact]
    public void OneWheelNotch_ZoomsByOneStep()
    {
        var (window, map) = Build();
        var before = map.Camera.Resolution;

        window.MouseWheel(new Point(400, 300), new Vector(0, 1));

        // One notch is one step of ZoomPerNotch, not one step per event Windows chose to send.
        var expected = before / map.Input.ZoomPerNotch;
        Assert.True(Math.Abs(map.Camera.Resolution - expected) < expected * 0.02,
            $"one notch gave {map.Camera.Resolution:F3}, expected about {expected:F3}");
    }

    [AvaloniaFact]
    public void TheControlHasHitTestGeometry()
    {
        var (_, map) = Build();
        // The direct form of the same thing, so a failure says what is wrong rather than only
        // that a drag did nothing.
        Assert.True(map.HitTest(new Point(400, 300)));
        Assert.False(map.HitTest(new Point(-5, -5)));
    }
}
