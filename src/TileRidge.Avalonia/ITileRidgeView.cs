using Avalonia.Controls;
using TileRidge.Camera;
using TileRidge.Tiles;

namespace TileRidge.Avalonia;

/// <summary>
/// What a map control offers whatever it renders with.
///
/// Exists so one panel of controls can drive either the OpenGL control or the Vulkan one. The
/// alternative — a second copy of the panel — is how this project's WPF sample quietly lost its
/// roads overlay: the two copies of the basemap switch drifted, and nothing noticed until the
/// map was looked at.
/// </summary>
public interface ITileRidgeView
{
    TileRidgeEngine Engine { get; }
    MapCamera Camera { get; }
    TileRidgePointerInput Input { get; }

    /// <summary>The control itself, for putting in a layout.</summary>
    Control AsControl { get; }

    void SetTileSource(ITileByteSource source);
    void SetPerspective(MapPerspective perspective, bool animate = true);
    /// <summary>Gives the map keyboard focus. Named apart from Avalonia's own Focus, which
    /// takes optional arguments and so cannot implement a parameterless member.</summary>
    void FocusMap();
}
