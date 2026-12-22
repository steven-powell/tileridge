using Avalonia.Rendering;
using Xunit;

namespace TileRidge.Tests;

/// <summary>
/// Guards the Avalonia control's input contract.
///
/// <c>OpenGlControlBase</c> derives from plain <c>Control</c> and paints through OpenGL rather than
/// a <c>DrawingContext</c>, so Avalonia has no geometry to hit-test against and silently routes
/// every pointer event to whatever sits behind the control. Keyboard input keeps working, so the
/// failure looks like "the mouse is broken" and no compiler or renderer check catches it.
/// </summary>
public class AvaloniaControlContractTests
{
    [Fact]
    public void TileRidgeControl_ImplementsICustomHitTest_OrPointerInputSilentlyStopsWorking()
    {
        Assert.Contains(typeof(ICustomHitTest), typeof(global::TileRidge.Avalonia.TileRidgeControl).GetInterfaces());
    }

    [Fact]
    public void TileRidgeControl_ExposesZoomPerNotch_SoWheelSpeedIsTunable()
    {
        var prop = typeof(global::TileRidge.Avalonia.TileRidgeControl).GetProperty("ZoomPerNotch");
        Assert.NotNull(prop);
        Assert.True(prop!.CanWrite);
    }
}
