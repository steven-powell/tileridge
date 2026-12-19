using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Threading;
using MapGl.Camera;
using MapGl.Tiles;

namespace MapGl.Avalonia;

/// <summary>
/// An Avalonia map view rendered with OpenGL, supporting 2D and tilted perspectives.
///
/// The control is a shell: all behaviour lives in <see cref="Engine"/>, which is shared with the
/// WPF control so both hosts render identically.
/// </summary>
public class MapGlControl : OpenGlControlBase, IDisposable, ICustomHitTest
{
    private readonly MapGlEngine _engine = new();
    private Point? _lastDragPoint;
    private Point? _lastRightDragPoint;
    private DateTime _lastFrameTime = DateTime.UtcNow;
    private bool _wired;
    private bool _disposed;

    public MapGlControl()
    {
        Focusable = true;
        _engine.InvalidateRequested += OnInvalidateRequested;
    }

    /// <summary>
    /// Makes the control receive pointer input.
    ///
    /// <see cref="OpenGlControlBase"/> derives from plain <c>Control</c> and paints through GL
    /// rather than through a <c>DrawingContext</c>, so Avalonia finds no geometry to hit-test and
    /// every click, drag and wheel event falls through to whatever is behind the control.
    /// Keyboard input is unaffected, which makes the symptom look like "only the mouse is broken".
    /// </summary>
    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    /// <inheritdoc cref="HitTest(Point)" />
    public IntersectionResult HitTest(Geometry geometry)
        => geometry.FillContains(new Point(Bounds.Width / 2, Bounds.Height / 2))
            ? IntersectionResult.Intersects
            : IntersectionResult.Empty;

    /// <summary>The engine behind this view: camera, perspective, tile source and statistics.</summary>
    public MapGlEngine Engine => _engine;

    /// <summary>Convenience access to the camera.</summary>
    public MapCamera Camera => _engine.Camera;

    /// <summary>Set the tile source, e.g. from <c>MapsuiInterop.OpenStreetMapSource()</c>.</summary>
    public void SetTileSource(ITileByteSource source) => _engine.SetTileSource(source);

    /// <summary>Switches viewing perspective, animated by default.</summary>
    public void SetPerspective(MapPerspective perspective, bool animate = true)
        => _engine.SetPerspective(perspective, animate);

    private void OnInvalidateRequested()
    {
        if (_disposed) return;
        // Tiles finish on worker threads; touching the control must happen on the UI thread.
        if (Dispatcher.UIThread.CheckAccess()) RequestNextFrameRendering();
        else Dispatcher.UIThread.Post(RequestNextFrameRendering, DispatcherPriority.Render);
    }

    protected override void OnOpenGlInit(GlInterface gl)
    {
        // Avalonia may hand back ANGLE/GLES on Windows and desktop GL elsewhere; the engine asks
        // the driver what it got rather than assuming.
        _engine.InitializeGl(gl.GetProcAddress);
        _wired = true;
    }

    protected override void OnOpenGlDeinit(GlInterface gl)
    {
        _engine.ShutdownGl();
        _wired = false;
    }

    protected override void OnOpenGlLost()
    {
        // Handles are already gone; drop them without trying to delete them.
        _engine.HandleContextLost();
        _wired = false;
        base.OnOpenGlLost();
    }

    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (!_wired) return;

        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _lastFrameTime).TotalSeconds, 0, 0.1);
        _lastFrameTime = now;

        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var pxW = (int)Math.Round(Bounds.Width * scaling);
        var pxH = (int)Math.Round(Bounds.Height * scaling);
        if (pxW <= 0 || pxH <= 0) return;

        // fb is the framebuffer Avalonia wants us to draw into; it is not always 0.
        _engine.RenderFrame(fb, pxW, pxH, scaling, dt);

        if (_engine.Animator.IsAnimating) RequestNextFrameRendering();
    }

    // ---- input ---------------------------------------------------------------

    /// <summary>
    /// How far the pointer may travel between press and release and still count as a click rather
    /// than a pan, in device-independent pixels. Without a threshold, every pan would end in a
    /// click wherever the pointer happened to stop.
    /// </summary>
    public double ClickSlopPixels { get; set; } = 4;

    private global::Avalonia.Point? _pressPoint;
    private double _pointerTravel;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var p = e.GetCurrentPoint(this);
        if (p.Properties.IsRightButtonPressed) _lastRightDragPoint = p.Position;
        else
        {
            _lastDragPoint = p.Position;
            _pressPoint = p.Position;
            _pointerTravel = 0;
        }
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);

        if (_lastRightDragPoint is { } rp)
        {
            // Right-drag tilts and rotates, as in most 3D map viewers.
            var dx = pos.X - rp.X;
            var dy = pos.Y - rp.Y;
            _engine.SetPitch(Camera.Pitch - dy * 0.25);
            _engine.SetBearing(Camera.Bearing + dx * 0.3);
            _lastRightDragPoint = pos;
            return;
        }

        if (_lastDragPoint is { } lp)
        {
            _pointerTravel += Math.Sqrt((pos.X - lp.X) * (pos.X - lp.X) + (pos.Y - lp.Y) * (pos.Y - lp.Y));
            _engine.Drag((lp.X, lp.Y), (pos.X, pos.Y));
            _lastDragPoint = pos;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        // A press that barely moved is a click; the engine decides whether it landed on a marker.
        if (_pressPoint is not null && _pointerTravel <= ClickSlopPixels)
        {
            var pos = e.GetPosition(this);
            _engine.ClickAt(pos.X, pos.Y);
        }

        _pressPoint = null;
        _lastDragPoint = null;
        _lastRightDragPoint = null;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var pos = e.GetPosition(this);
        // Delta is in notches (and fractional on a trackpad). Windows also delivers several events
        // per physical notch, so a fixed step per event zooms far faster than the wheel was turned.
        var notches = Math.Clamp(e.Delta.Y, -10, 10);
        if (Math.Abs(notches) < 1e-6) return;
        var factor = Math.Pow(ZoomPerNotch, -notches);
        _engine.ZoomAt(factor, pos.X, pos.Y, MinResolution, MaxResolution);
        e.Handled = true;
    }

    /// <summary>Zoom change for one wheel notch. 2.0 would be a full zoom level per notch.</summary>
    public double ZoomPerNotch { get; set; } = 1.3;

    /// <summary>Zoom-in limit in metres per pixel.</summary>
    public double MinResolution { get; set; } = 0.25;
    /// <summary>Zoom-out limit in metres per pixel.</summary>
    public double MaxResolution { get; set; } = 156543.033928;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.Key)
        {
            case Key.D2: SetPerspective(MapPerspective.TopDown2D); e.Handled = true; break;
            case Key.D3: SetPerspective(MapPerspective.Tilted45); e.Handled = true; break;
            case Key.PageUp: _engine.SetPitch(Camera.Pitch + 5); e.Handled = true; break;
            case Key.PageDown: _engine.SetPitch(Camera.Pitch - 5); e.Handled = true; break;
            case Key.Left: _engine.SetBearing(Camera.Bearing - 5); e.Handled = true; break;
            case Key.Right: _engine.SetBearing(Camera.Bearing + 5); e.Handled = true; break;
        }
    }

    /// <summary>
    /// Detaching is not the end of the control: a tab switch or re-parent detaches and re-attaches.
    /// GL teardown is handled by <see cref="OnOpenGlDeinit"/>, and the engine, its camera and its
    /// tile cache are kept so the map comes back as it was. Call <see cref="Dispose"/> to finish with it.
    /// </summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>Releases the engine and its pending downloads. The control cannot be reused afterwards.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _engine.InvalidateRequested -= OnInvalidateRequested;
        _engine.Dispose();
    }
}
