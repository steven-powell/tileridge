using System.Windows.Threading;
using System.Windows;
using System.Windows.Input;
using OpenTK.Wpf;
using TileRidge.Camera;
using TileRidge.Gl;
using TileRidge.Tiles;

namespace TileRidge.Wpf;

/// <summary>
/// A WPF map view rendered with OpenGL, supporting 2D and tilted perspectives.
///
/// Hosts GLWpfControl for the context and shares <see cref="TileRidgeEngine"/> with the Avalonia
/// control, so both render identically.
/// </summary>
public class TileRidgeControl : System.Windows.Controls.ContentControl, IDisposable
{
    private readonly TileRidgeEngine _engine = new();
    private readonly GLWpfControl _glControl;
    private Point? _lastDragPoint;
    private Point? _lastRightDragPoint;
    private bool _initialized;
    private bool _disposed;

    public TileRidgeControl()
    {
        Focusable = true;

        _glControl = new GLWpfControl();
        Content = _glControl;

        _glControl.Ready += OnReady;
        _glControl.Render += OnRender;

        _engine.InvalidateRequested += OnInvalidateRequested;

        Loaded += (_, _) =>
        {
            if (_initialized) return;
            _glControl.Start(new GLWpfControlSettings
            {
                MajorVersion = 3,
                MinorVersion = 3,
                // Redraw on demand rather than every compositor tick, so an idle map costs nothing.
                RenderContinuously = false,
                UseDeviceDpi = true
            });
            _initialized = true;
        };

        // Deliberately not disposing on Unloaded: it fires on a tab switch or re-parent, and
        // disposing there would leave a blank control when it comes back. Dispose explicitly instead.
    }

    /// <summary>The engine behind this view: camera, perspective, tile source and statistics.</summary>
    public TileRidgeEngine Engine => _engine;
    public MapCamera Camera => _engine.Camera;

    /// <summary>Zoom change for one wheel notch. 2.0 would be a full zoom level per notch.</summary>
    public double ZoomPerNotch { get; set; } = 1.3;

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
    public double MinResolution { get; set; } = 0.25;
    /// <summary>Zoom-out limit in metres per pixel.</summary>
    public double MaxResolution { get; set; } = 156543.033928;

    public void SetTileSource(ITileByteSource source) => _engine.SetTileSource(source);

    public void SetPerspective(MapPerspective perspective, bool animate = true)
        => _engine.SetPerspective(perspective, animate);

    private void OnReady()
    {
        // GLWpfControl creates a real desktop WGL context, so proc addresses come from
        // wglGetProcAddress with an opengl32.dll fallback for the GL 1.1 entry points.
        _engine.InitializeGl(GlProcLoader.FromWgl());
        _glControl.InvalidateVisual();
    }

    private void OnInvalidateRequested()
    {
        // Nothing may ask GLWpfControl to redraw before Start() has run. A window that sets up
        // the engine in its constructor — a tile source, an overlay, terrain, a light direction —
        // fires several invalidations from there, long before Loaded, and each would schedule a
        // render of a control that has no GL backing yet. The first frame is requested once
        // Start() returns instead.
        if (_disposed || !_initialized) return;

        // An invalidation raised from inside the render callback is dropped: WPF has already
        // begun this visual's render pass, so marking it dirty now changes nothing and no
        // further frame is scheduled. The engine raises exactly that when it hits its per-frame
        // upload budget with tiles still waiting, so the backlog would sit there until something
        // else happened to cause a frame — the window idling with tiles selected but not drawn.
        if (_rendering)
        {
            Dispatcher.BeginInvoke(
                new Action(() => { if (!_disposed) _glControl.InvalidateVisual(); }),
                DispatcherPriority.Background);
            return;
        }

        if (Dispatcher.CheckAccess()) _glControl.InvalidateVisual();
        else Dispatcher.BeginInvoke(new Action(() => { if (!_disposed) _glControl.InvalidateVisual(); }));
    }

    /// <summary>True while <see cref="OnRender"/> is inside the engine, so invalidations post.</summary>
    private bool _rendering;

    private void OnRender(TimeSpan delta)
    {
        if (_disposed || !_engine.IsInitialized) return;

        var pxW = _glControl.FrameBufferWidth;
        var pxH = _glControl.FrameBufferHeight;
        if (pxW <= 0 || pxH <= 0) return;

        // GLWpfControl renders into its own FBO, never the window's default framebuffer.
        var density = ActualWidth > 0 ? pxW / ActualWidth : 1.0;
        _rendering = true;
        try { _engine.RenderFrame(_glControl.Framebuffer, pxW, pxH, density, delta.TotalSeconds); }
        finally { _rendering = false; }

        if (_engine.Animator.IsAnimating) _glControl.InvalidateVisual();
    }

    // ---- input ---------------------------------------------------------------

    /// <summary>
    /// How far the mouse may travel between press and release and still count as a click rather
    /// than a pan, in device-independent pixels. Without a threshold, every pan would end in a
    /// click wherever the pointer happened to stop.
    /// </summary>
    public double ClickSlopPixels { get; set; } = 4;

    private Point? _pressPoint;
    private double _pointerTravel;
    private TileRidge.Scene.MapPointerButton _pressButton = TileRidge.Scene.MapPointerButton.None;
    private int _pressClickCount = 1;

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        var p = e.GetPosition(this);
        _pressButton = ButtonOf(e.ChangedButton);
        _pressClickCount = Math.Max(e.ClickCount, 1);
        _engine.RaisePointerPressed(p.X, p.Y, _pressButton, Modifiers());
        if (e.ChangedButton == MouseButton.Right) _lastRightDragPoint = p;
        else _lastDragPoint = p;
        _pressPoint = p;
        _pointerTravel = 0;
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pos = e.GetPosition(this);

        if (_lastRightDragPoint is { } rp && e.RightButton == MouseButtonState.Pressed)
        {
            var dx = pos.X - rp.X;
            var dy = pos.Y - rp.Y;
            _pointerTravel += Math.Abs(dx) + Math.Abs(dy);
            // The tilt is scaled by what the globe has levelled away, so spinning the planet
            // does not rewrite the tilt the view returns to; Rotate turns it on its own axis.
            _engine.SetPitch(Camera.Pitch - dy * 0.25 * (1.0 - Camera.GlobeLevelling));
            _engine.Rotate(dx * 0.3);
            _lastRightDragPoint = pos;
            return;
        }

        if (_lastDragPoint is { } lp && e.LeftButton == MouseButtonState.Pressed)
        {
            _pointerTravel += Math.Sqrt((pos.X - lp.X) * (pos.X - lp.X) + (pos.Y - lp.Y) * (pos.Y - lp.Y));
            // Drawing takes the drag: panning while placing points would move the map out from
            // under the path being drawn.
            if (!DrawMode) _engine.Drag((lp.X, lp.Y), (pos.X, pos.Y));
            _lastDragPoint = pos;
        }

        // Last, and only when something is listening: this runs on every mouse move, and
        // ray-marching the terrain for a readout nobody asked for would be work for nothing.
        if (PointerOverGround is { } listener)
            listener(pos, _engine.ScreenToGround(pos.X, pos.Y));
        _engine.RaisePointerMoved(pos.X, pos.Y, Modifiers());
    }

    // WPF's own buttons and modifier keys in the engine's terms, so that an application
    // listening to TileRidgeEngine.Clicked gets the same answer on every host.
    private static TileRidge.Scene.MapPointerButton ButtonOf(MouseButton b) => b switch
    {
        MouseButton.Right => TileRidge.Scene.MapPointerButton.Right,
        MouseButton.Middle => TileRidge.Scene.MapPointerButton.Middle,
        _ => TileRidge.Scene.MapPointerButton.Left,
    };

    private static TileRidge.Scene.MapModifierKeys Modifiers()
    {
        var k = Keyboard.Modifiers;
        var m = TileRidge.Scene.MapModifierKeys.None;
        if (k.HasFlag(ModifierKeys.Shift)) m |= TileRidge.Scene.MapModifierKeys.Shift;
        if (k.HasFlag(ModifierKeys.Control)) m |= TileRidge.Scene.MapModifierKeys.Control;
        if (k.HasFlag(ModifierKeys.Alt)) m |= TileRidge.Scene.MapModifierKeys.Alt;
        if (k.HasFlag(ModifierKeys.Windows)) m |= TileRidge.Scene.MapModifierKeys.Meta;
        return m;
    }

    /// <summary>
    /// While this is on, dragging with the left button no longer pans: a click puts a point on
    /// the ground instead. Zooming, tilting and turning are unaffected.
    /// </summary>
    public bool DrawMode { get; set; }

    /// <summary>
    /// Where the mouse is on the ground, in world Mercator, each time it moves. Null when it is
    /// past the horizon, which at a tilt is most of the upper half of the window.
    /// </summary>
    public event Action<System.Windows.Point, Mapsui.MPoint?>? PointerOverGround;

    /// <summary>A click on the ground while <see cref="DrawMode"/> is on.</summary>
    public event Action<Mapsui.MPoint>? GroundClicked;

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);

        var up = e.GetPosition(this);
        _engine.RaisePointerReleased(up.X, up.Y, _pressButton, Modifiers());

        // A press that barely moved is a click, whichever button it was.
        if (_pressPoint is not null && _pointerTravel <= ClickSlopPixels
            && _pressButton != TileRidge.Scene.MapPointerButton.None)
        {
            var args = _engine.RaiseClick(up.X, up.Y, _pressButton, _pressClickCount, Modifiers());
            // The map only acts on a left single click itself, and only if nobody took it.
            if (!args.Handled && _pressButton == TileRidge.Scene.MapPointerButton.Left && _pressClickCount == 1)
            {
                if (DrawMode)
                {
                    if (args.Ground is { } ground) GroundClicked?.Invoke(ground);
                }
                else _engine.ClickAt(up.X, up.Y);
            }
        }

        _pressButton = TileRidge.Scene.MapPointerButton.None;
        _pressPoint = null;
        _lastDragPoint = null;
        _lastRightDragPoint = null;
        ReleaseMouseCapture();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        var pos = e.GetPosition(this);
        // WPF reports 120 units per physical notch; scale by it so one notch is one step.
        var notches = Math.Clamp(e.Delta / 120.0, -10, 10);
        if (Math.Abs(notches) < 1e-6) return;
        var factor = Math.Pow(ZoomPerNotch, -notches);
        _engine.ZoomAt(factor, pos.X, pos.Y, MinResolution, MaxResolution);
        e.Handled = true;
    }

    // No keyboard handling: see the note in TileRidgePointerInput. The control took the arrow keys
    // and the digits, which a host application needs for focus traversal and for its own fields.

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _engine.InvalidateRequested -= OnInvalidateRequested;
        _glControl.Render -= OnRender;
        _glControl.Ready -= OnReady;
        _engine.Dispose();
        GC.SuppressFinalize(this);
    }
}
