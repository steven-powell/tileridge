using Avalonia;
using Avalonia.Input;
using TileRidge.Camera;
using TileRidge.Scene;
using Mapsui;

namespace TileRidge.Avalonia;

/// <summary>
/// Pan, zoom, tilt, pinch and click, in one place so that every Avalonia map control behaves the
/// same.
///
/// Extracted when a second control appeared: the pacing of a wheel notch and the slop that
/// separates a click from a drag were both found the hard way, and a second copy of them would
/// have drifted from the first.
/// </summary>
public sealed class TileRidgePointerInput
{
    private readonly TileRidgeEngine _engine;
    private Point? _lastDragPoint, _lastRightDragPoint, _pressPoint;
    private double _pointerTravel;
    private MapPointerButton _pressButton = MapPointerButton.None;
    private int _pressClickCount = 1;
    private MapModifierKeys _pressModifiers;

    // Pinch: two fingers on the surface, by their own ids, because a host delivers them as
    // separate pointers and the gap between them is the only thing that says to zoom.
    private readonly Dictionary<int, Point> _touches = [];
    private double _pinchDistance;

    public TileRidgePointerInput(TileRidgeEngine engine) => _engine = engine;

    /// <summary>How far the pointer may travel between press and release and still be a click.</summary>
    public double ClickSlopPixels { get; set; } = 4;

    /// <summary>Zoom change for one wheel notch. 2.0 would be a full zoom level per notch.</summary>
    public double ZoomPerNotch { get; set; } = 1.3;

    /// <summary>Zoom-in limit in metres per pixel.</summary>
    public double MinResolution { get; set; } = 0.25;

    /// <summary>Zoom-out limit in metres per pixel.</summary>
    public double MaxResolution { get; set; } = 156543.033928;

    /// <summary>Pinching two fingers together and apart zooms. On by default.</summary>
    public bool PinchZoom { get; set; } = true;

    /// <summary>
    /// While this is on, dragging with the left button no longer pans: a click puts a point on
    /// the ground instead. Zooming, tilting and turning are unaffected, so the view can still be
    /// moved while a path is being drawn - with the right button or the wheel.
    /// </summary>
    public bool DrawMode { get; set; }

    /// <summary>
    /// Where the pointer is on the ground, in world Mercator, each time it moves. Null when it is
    /// past the horizon, which at a tilt is most of the upper half of the window.
    /// </summary>
    public event Action<Point, MPoint?>? PointerOverGround;

    /// <summary>A click on the ground while <see cref="DrawMode"/> is on.</summary>
    public event Action<MPoint>? GroundClicked;

    // ---- presses, moves and releases -----------------------------------------

    public void Pressed(Point position, bool rightButton)
        => Pressed(position, rightButton ? MapPointerButton.Right : MapPointerButton.Left, 1, MapModifierKeys.None);

    public void Pressed(Point position, MapPointerButton button, int clickCount, MapModifierKeys modifiers)
    {
        _engine.RaisePointerPressed(position.X, position.Y, button, modifiers);
        if (button == MapPointerButton.Right) _lastRightDragPoint = position;
        else _lastDragPoint = position;

        _pressPoint = position;
        _pressButton = button;
        _pressClickCount = Math.Max(clickCount, 1);
        _pressModifiers = modifiers;
        _pointerTravel = 0;
    }

    public void Moved(Point position) => Moved(position, MapModifierKeys.None);

    public void Moved(Point position, MapModifierKeys modifiers)
    {
        if (_lastRightDragPoint is { } rp)
        {
            var moved = Math.Abs(position.X - rp.X) + Math.Abs(position.Y - rp.Y);
            _pointerTravel += moved;
            // Right-drag tilts and rotates, as in most 3D map viewers. The tilt is scaled by
            // what the globe has levelled away, so a spin of the planet does not quietly rewrite
            // the tilt the view will return to on the way back in; Rotate turns the globe on its
            // own axis rather than rolling it about the line of sight.
            var tiltable = 1.0 - _engine.Camera.GlobeLevelling;
            _engine.SetPitch(_engine.Camera.Pitch - (position.Y - rp.Y) * 0.25 * tiltable);
            _engine.Rotate((position.X - rp.X) * 0.3);
            _lastRightDragPoint = position;
            return;
        }

        if (_lastDragPoint is { } lp)
        {
            var dx = position.X - lp.X;
            var dy = position.Y - lp.Y;
            _pointerTravel += Math.Sqrt(dx * dx + dy * dy);
            // Drawing takes the drag: panning while placing points would move the map out from
            // under the path being drawn.
            if (!DrawMode) _engine.Drag((lp.X, lp.Y), (position.X, position.Y));
            _lastDragPoint = position;
        }

        // Last, and only when something is listening: these run on every pointer move, and
        // ray-marching the terrain for a readout nobody asked for would be work for nothing.
        if (PointerOverGround is { } listener)
            listener(position, _engine.ScreenToGround(position.X, position.Y));
        _engine.RaisePointerMoved(position.X, position.Y, modifiers);
    }

    public void Released(Point position) => Released(position, MapModifierKeys.None);

    public void Released(Point position, MapModifierKeys modifiers)
    {
        var button = _pressButton;
        _engine.RaisePointerReleased(position.X, position.Y, button, modifiers);

        // A press that barely moved is a click, whichever button it was.
        if (_pressPoint is not null && _pointerTravel <= ClickSlopPixels && button != MapPointerButton.None)
        {
            var args = _engine.RaiseClick(position.X, position.Y, button, _pressClickCount,
                                          modifiers == MapModifierKeys.None ? _pressModifiers : modifiers);
            // The map only acts on a left single click itself, and only if nobody took it.
            if (!args.Handled && button == MapPointerButton.Left && _pressClickCount == 1)
            {
                if (DrawMode)
                {
                    if (args.Ground is { } ground) GroundClicked?.Invoke(ground);
                }
                else _engine.ClickAt(position.X, position.Y);
            }
        }

        _pressPoint = null;
        _pressButton = MapPointerButton.None;
        _lastDragPoint = null;
        _lastRightDragPoint = null;
    }

    /// <summary>True when the wheel moved enough to act on.</summary>
    public bool Wheel(Point position, double deltaY)
    {
        // Delta is in notches, and fractional on a trackpad. Windows also delivers several events
        // per physical notch, so a fixed step per event zooms far faster than the wheel turned.
        var notches = Math.Clamp(deltaY, -10, 10);
        if (Math.Abs(notches) < 1e-6) return false;
        _engine.ZoomAt(Math.Pow(ZoomPerNotch, -notches), position.X, position.Y, MinResolution, MaxResolution);
        return true;
    }

    // ---- pinch ---------------------------------------------------------------

    /// <summary>
    /// A finger went down. Two of them start a pinch, and while one is on the surface the
    /// ordinary drag has to stop, or the map pans by the midpoint as well as zooming.
    /// </summary>
    public void TouchDown(int id, Point position)
    {
        if (!PinchZoom) return;
        _touches[id] = position;
        if (_touches.Count == 2)
        {
            _pinchDistance = Gap();
            // Whichever finger started a drag gives it up: from here the gesture is a pinch.
            _lastDragPoint = null;
            _lastRightDragPoint = null;
            _pressPoint = null;
        }
    }

    /// <summary>A finger moved. Returns true when it was taken as part of a pinch.</summary>
    public bool TouchMoved(int id, Point position)
    {
        if (!PinchZoom || !_touches.ContainsKey(id)) return false;
        _touches[id] = position;
        if (_touches.Count != 2) return false;

        var gap = Gap();
        if (_pinchDistance <= 1 || gap <= 1) { _pinchDistance = gap; return true; }

        // Zoom about the point between the fingers, so the ground under them stays put.
        var mid = Midpoint();
        _engine.ZoomAt(_pinchDistance / gap, mid.X, mid.Y, MinResolution, MaxResolution);
        _pinchDistance = gap;
        return true;
    }

    /// <summary>A finger came up.</summary>
    public void TouchUp(int id)
    {
        _touches.Remove(id);
        if (_touches.Count < 2) _pinchDistance = 0;
    }

    /// <summary>True while two fingers are down, so a host can leave the drag alone.</summary>
    public bool Pinching => _touches.Count >= 2;

    private double Gap()
    {
        var pts = _touches.Values.ToArray();
        var dx = pts[0].X - pts[1].X;
        var dy = pts[0].Y - pts[1].Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private Point Midpoint()
    {
        var pts = _touches.Values.ToArray();
        return new Point((pts[0].X + pts[1].X) / 2, (pts[0].Y + pts[1].Y) / 2);
    }

    // No keyboard handling. A control that swallows letters, digits and the arrow keys fights
    // every text box and every focus traversal in its host - which is exactly what it did here,
    // where a place name typed into a search box worked the map instead of filling the box.
}
