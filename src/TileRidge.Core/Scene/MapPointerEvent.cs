using Mapsui;
using TileRidge.Geo;

namespace TileRidge.Scene;

/// <summary>Which button a pointer event came from.</summary>
public enum MapPointerButton { None, Left, Right, Middle }

/// <summary>Keyboard modifiers held when a pointer event happened.</summary>
[Flags]
public enum MapModifierKeys
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4,
    Meta = 8,
}

/// <summary>
/// A click, a double click or a move, with everything an application needs to decide what it
/// means: where on the ground, what was under it, which button, and how many clicks.
///
/// <para>The hit tests are worked out only when they are read. An application that wants nothing
/// but the ground position pays for nothing but the ground position, which matters on
/// <see cref="TileRidgeEngine.PointerMoved"/> - that runs on every pointer move.</para>
/// </summary>
public sealed class MapPointerEventArgs
{
    private readonly Func<MapShape?>? _shape;
    private readonly Func<MapMarker?>? _marker;
    private MapShape? _shapeValue;
    private MapMarker? _markerValue;
    private bool _shapeDone, _markerDone;

    public MapPointerEventArgs(
        double screenX, double screenY, MPoint? ground,
        MapPointerButton button, int clickCount, MapModifierKeys modifiers,
        Func<MapShape?>? shape = null, Func<MapMarker?>? marker = null)
    {
        ScreenX = screenX;
        ScreenY = screenY;
        Ground = ground;
        Button = button;
        ClickCount = clickCount;
        Modifiers = modifiers;
        _shape = shape;
        _marker = marker;
    }

    /// <summary>Where the pointer is, in the control's own pixels.</summary>
    public double ScreenX { get; }
    public double ScreenY { get; }

    /// <summary>
    /// Where that is on the ground, in world Mercator, following the terrain. Null when the
    /// pointer is past the horizon, which on a tilted view is most of the upper half.
    /// </summary>
    public MPoint? Ground { get; }

    /// <summary>The same place in degrees, or null for the same reason.</summary>
    public (double Lon, double Lat)? GroundLonLat
        => Ground is { } g ? GeoJson.ToLonLat(g.X, g.Y) : null;

    public MapPointerButton Button { get; }

    /// <summary>1 for a single click, 2 for a double. Zero on a move.</summary>
    public int ClickCount { get; }

    public MapModifierKeys Modifiers { get; }

    /// <summary>The topmost shape under the pointer, or null. Worked out on first read.</summary>
    public MapShape? Shape
    {
        get
        {
            if (!_shapeDone) { _shapeValue = _shape?.Invoke(); _shapeDone = true; }
            return _shapeValue;
        }
    }

    /// <summary>The marker under the pointer, or null. Worked out on first read.</summary>
    public MapMarker? Marker
    {
        get
        {
            if (!_markerDone) { _markerValue = _marker?.Invoke(); _markerDone = true; }
            return _markerValue;
        }
    }

    /// <summary>
    /// Set this to stop the map acting on the event itself.
    ///
    /// On a click that means the marker it would otherwise have raised
    /// <see cref="TileRidgeEngine.MarkerClicked"/> for, and the point it would otherwise have
    /// added while the host is in draw mode. The view has already moved by the time a click
    /// arrives - panning and zooming happen on drag and wheel - so this never suppresses those.
    /// </summary>
    public bool Handled { get; set; }
}
