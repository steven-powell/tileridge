using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Threading;
using TileRidge.Gl;
using TileRidge.Camera;
using TileRidge.Tiles;

namespace TileRidge.Avalonia;

/// <summary>
/// An Avalonia map view rendered with OpenGL, supporting 2D and tilted perspectives.
///
/// The control is a shell: all behaviour lives in <see cref="Engine"/>, which is shared with the
/// WPF control so both hosts render identically.
/// </summary>
public class TileRidgeControl : OpenGlControlBase, IDisposable, ICustomHitTest, ITileRidgeView
{
    private readonly TileRidgeEngine _engine = new();
    private readonly TileRidgePointerInput _input;
    private DateTime _lastFrameTime = DateTime.UtcNow;
    private bool _wired;
    private bool _disposed;

    public TileRidgeControl()
    {
        Focusable = true;
        _input = new TileRidgePointerInput(_engine);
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
    public TileRidgeEngine Engine => _engine;

    /// <inheritdoc />
    public Control AsControl => this;

    /// <inheritdoc />
    public void FocusMap() => Focus();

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
    /// <summary>Pan, zoom, tilt and click. Shared with the Vulkan control.</summary>
    public TileRidgePointerInput Input => _input;

    public double ClickSlopPixels { get => _input.ClickSlopPixels; set => _input.ClickSlopPixels = value; }

    /// <summary>Zoom change for one wheel notch. 2.0 would be a full zoom level per notch.</summary>
    public double ZoomPerNotch { get => _input.ZoomPerNotch; set => _input.ZoomPerNotch = value; }

    /// <summary>
    /// Hold the map inside one rectangle of the world — a city, a region, a site — or null for
    /// the whole world, which is the default.
    ///
    /// <code>
    /// map.MapBounds = MapBounds.Around(-79.3832, 43.6532, 30);   // 30 km around Toronto
    /// map.MapBounds = new MapBounds(-79.64, 43.58, -79.12, 43.86);
    /// </code>
    ///
    /// The view cannot be panned or zoomed to look outside it, and no tile outside it is
    /// fetched. At a tilt the ground runs to the horizon, so some of what is past the edge is
    /// drawn as background rather than hidden.
    /// </summary>
    public MapBounds? MapBounds
    {
        get => _engine.Camera.Bounds;
        set => _engine.Camera.Bounds = value;
    }


    /// <summary>
    /// Have the graphics-card settings chosen to suit whatever device this control ends up on,
    /// as soon as it has one. <see cref="GpuPreset.Off"/> by default, which changes nothing.
    ///
    /// <para>Balanced takes everything the device can do without changing how fast the map
    /// feels; Quality adds ray-traced shadows where the device can trace. The preset runs once
    /// per device, and not again when the same device comes back after a detach, so anything
    /// set on <c>Engine.Gpu</c> afterwards stands.</para>
    /// </summary>
    public GpuPreset AutoConfigureGpu
    {
        get => _engine.AutoConfigureGpu;
        set => _engine.AutoConfigureGpu = value;
    }


    /// <summary>Zoom-in limit in metres per pixel.</summary>
    public double MinResolution { get => _input.MinResolution; set => _input.MinResolution = value; }

    /// <summary>Zoom-out limit in metres per pixel.</summary>
    public double MaxResolution { get => _input.MaxResolution; set => _input.MaxResolution = value; }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var p = e.GetCurrentPoint(this);
        if (IsTouch(e)) _input.TouchDown(e.Pointer.Id, p.Position);
        if (!_input.Pinching)
            _input.Pressed(p.Position, ButtonOf(p.Properties), e.ClickCount, ModifiersOf(e.KeyModifiers));
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var position = e.GetPosition(this);
        if (IsTouch(e) && _input.TouchMoved(e.Pointer.Id, position)) { e.Handled = true; return; }
        _input.Moved(position, ModifiersOf(e.KeyModifiers));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (IsTouch(e)) _input.TouchUp(e.Pointer.Id);
        _input.Released(e.GetPosition(this), ModifiersOf(e.KeyModifiers));
        e.Pointer.Capture(null);
    }

    // Avalonia's own button and modifier flags, in the engine's terms, so that an application
    // listening to TileRidgeEngine.Clicked gets the same answer on every host.
    private static TileRidge.Scene.MapPointerButton ButtonOf(PointerPointProperties p)
        => p.IsRightButtonPressed ? TileRidge.Scene.MapPointerButton.Right
         : p.IsMiddleButtonPressed ? TileRidge.Scene.MapPointerButton.Middle
         : TileRidge.Scene.MapPointerButton.Left;

    private static TileRidge.Scene.MapModifierKeys ModifiersOf(KeyModifiers k)
    {
        var m = TileRidge.Scene.MapModifierKeys.None;
        if (k.HasFlag(KeyModifiers.Shift)) m |= TileRidge.Scene.MapModifierKeys.Shift;
        if (k.HasFlag(KeyModifiers.Control)) m |= TileRidge.Scene.MapModifierKeys.Control;
        if (k.HasFlag(KeyModifiers.Alt)) m |= TileRidge.Scene.MapModifierKeys.Alt;
        if (k.HasFlag(KeyModifiers.Meta)) m |= TileRidge.Scene.MapModifierKeys.Meta;
        return m;
    }

    private static bool IsTouch(PointerEventArgs e) => e.Pointer.Type == PointerType.Touch;

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_input.Wheel(e.GetPosition(this), e.Delta.Y)) e.Handled = true;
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
