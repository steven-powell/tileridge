using Avalonia;
using Avalonia.Input;
using MapGl.Camera;

namespace MapGl.Avalonia;

/// <summary>
/// Pan, zoom, tilt and click, in one place so that every Avalonia map control behaves the same.
///
/// Extracted when a second control appeared: the pacing of a wheel notch and the slop that
/// separates a click from a drag were both found the hard way, and a second copy of them would
/// have drifted from the first.
/// </summary>
public sealed class MapGlPointerInput
{
    private readonly MapGlEngine _engine;
    private Point? _lastDragPoint, _lastRightDragPoint, _pressPoint;
    private double _pointerTravel;

    public MapGlPointerInput(MapGlEngine engine) => _engine = engine;

    /// <summary>How far the pointer may travel between press and release and still be a click.</summary>
    public double ClickSlopPixels { get; set; } = 4;

    /// <summary>Zoom change for one wheel notch. 2.0 would be a full zoom level per notch.</summary>
    public double ZoomPerNotch { get; set; } = 1.3;

    /// <summary>Zoom-in limit in metres per pixel.</summary>
    public double MinResolution { get; set; } = 0.25;

    /// <summary>Zoom-out limit in metres per pixel.</summary>
    public double MaxResolution { get; set; } = 156543.033928;

    public void Pressed(Point position, bool rightButton)
    {
        if (rightButton) _lastRightDragPoint = position;
        else
        {
            _lastDragPoint = position;
            _pressPoint = position;
            _pointerTravel = 0;
        }
    }

    public void Moved(Point position)
    {
        if (_lastRightDragPoint is { } rp)
        {
            // Right-drag tilts and rotates, as in most 3D map viewers.
            _engine.SetPitch(_engine.Camera.Pitch - (position.Y - rp.Y) * 0.25);
            _engine.SetBearing(_engine.Camera.Bearing + (position.X - rp.X) * 0.3);
            _lastRightDragPoint = position;
            return;
        }

        if (_lastDragPoint is { } lp)
        {
            var dx = position.X - lp.X;
            var dy = position.Y - lp.Y;
            _pointerTravel += Math.Sqrt(dx * dx + dy * dy);
            _engine.Drag((lp.X, lp.Y), (position.X, position.Y));
            _lastDragPoint = position;
        }
    }

    public void Released(Point position)
    {
        // A press that barely moved is a click; the engine decides whether it landed on a marker.
        if (_pressPoint is not null && _pointerTravel <= ClickSlopPixels)
            _engine.ClickAt(position.X, position.Y);

        _pressPoint = null;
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

    /// <summary>True when the key was one of ours.</summary>
    public bool Key(Key key, bool animate = true)
    {
        switch (key)
        {
            case global::Avalonia.Input.Key.D2: _engine.SetPerspective(MapPerspective.TopDown2D, animate); return true;
            case global::Avalonia.Input.Key.D3: _engine.SetPerspective(MapPerspective.Tilted45, animate); return true;
            case global::Avalonia.Input.Key.PageUp: _engine.SetPitch(_engine.Camera.Pitch + 5); return true;
            case global::Avalonia.Input.Key.PageDown: _engine.SetPitch(_engine.Camera.Pitch - 5); return true;
            case global::Avalonia.Input.Key.Left: _engine.SetBearing(_engine.Camera.Bearing - 5); return true;
            case global::Avalonia.Input.Key.Right: _engine.SetBearing(_engine.Camera.Bearing + 5); return true;
            default: return false;
        }
    }
}
