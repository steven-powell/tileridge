using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Avalonia.Platform;
using Avalonia.Rendering;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using TileRidge.Camera;
using TileRidge.Gl;
using TileRidge.Vulkan;
using Semaphore = Silk.NET.Vulkan.Semaphore;

namespace TileRidge.Avalonia.Vulkan;

/// <summary>
/// An Avalonia map control that renders with Vulkan.
///
/// There is no Vulkan equivalent of <c>OpenGlControlBase</c>: Avalonia's own Vulkan support is
/// for its Skia backend. A foreign renderer instead exports the image it drew and hands the
/// handle to the compositor, which is what this does.
///
/// <para><b>The host application must run in <c>Win32RenderingMode.Vulkan</c>.</b> In Avalonia's
/// default ANGLE mode the compositor accepts only Direct3D 11 texture handles and reports no
/// semaphore types at all, so a Vulkan image cannot be handed over. <see cref="Unavailable"/>
/// says so rather than leaving a blank rectangle.</para>
/// </summary>
public class TileRidgeVulkanControl : Control, ICustomHitTest, IDisposable, ITileRidgeView
{
    private readonly TileRidgeEngine _engine = new();
    private readonly TileRidgePointerInput _input;

    private VulkanContext? _context;
    private VulkanGlDevice? _device;
    private ICompositionGpuInterop? _interop;
    private CompositionDrawingSurface? _surface;
    private CompositionSurfaceVisual? _visual;
    private ICompositionImportedGpuImage? _importedImage;
    private ICompositionImportedGpuSemaphore? _importedRenderDone, _importedCompositorDone;
    private Semaphore _renderDone, _compositorDone;
    private nint _renderDoneHandle, _compositorDoneHandle;
    private nint _importedForHandle;
    private int _importedWidth, _importedHeight;

    private bool _starting, _started, _disposed, _presenting, _pendingFrame;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private TimeSpan _lastFrameAt;
    private int _presentFailures;

    public TileRidgeVulkanControl()
    {
        Focusable = true;
        _input = new TileRidgePointerInput(_engine);
        _engine.InvalidateRequested += OnInvalidateRequested;
    }

    public TileRidgeEngine Engine => _engine;

    /// <summary>
    /// The Vulkan device, once started.
    ///
    /// Exposed mainly for <see cref="VulkanGlDevice.Readback"/>: the renderer draws into an image
    /// it owns, so the frame can be read back exactly as it was produced. That is how this
    /// control is checked without screenshotting a desktop, and it is the same path a frame
    /// recorder would write to a stream.
    /// </summary>
    public VulkanGlDevice? Device => _device;
    public MapCamera Camera => _engine.Camera;
    public TileRidgePointerInput Input => _input;

    /// <inheritdoc />
    public Control AsControl => this;

    /// <inheritdoc />
    public void FocusMap() => Focus();

    public void SetTileSource(global::TileRidge.Tiles.ITileByteSource source) => _engine.SetTileSource(source);

    public void SetPerspective(MapPerspective perspective, bool animate = true) =>
        _engine.SetPerspective(perspective, animate);

    /// <summary>Why the control cannot render here, or null when it can.</summary>
    public string? Unavailable { get; private set; }

    /// <summary>Raised once the device is up, or once it is known that it cannot be.</summary>
    public event Action<GlCapabilities?, string?>? Ready;

    /// <summary>Raised when a present fails, with the reason.</summary>
    public event Action<string>? PresentFailed;

    /// <summary>How many presents have failed. Zero is the only acceptable number.</summary>
    public int PresentFailures => _presentFailures;

    /// <summary>Frames handed to the compositor.</summary>
    public int PresentedFrames { get; private set; }

    /// <summary>
    /// Makes the control receive pointer input.
    ///
    /// A plain <c>Control</c> that paints through the compositor rather than a
    /// <c>DrawingContext</c> gives Avalonia no geometry to hit-test, so every click and drag falls
    /// through to whatever is behind it while the keyboard carries on working. The OpenGL control
    /// had exactly this bug; it is not worth having twice.
    /// </summary>
    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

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


    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_started && !_starting) _ = StartAsync();
    }

    private async Task StartAsync()
    {
        _starting = true;
        try
        {
            var self = ElementComposition.GetElementVisual(this);
            if (self is null) { Fail("the control has no composition visual"); return; }

            _interop = await self.Compositor.TryGetCompositionGpuInterop();
            if (_interop is null) { Fail("this compositor offers no GPU interop"); return; }

            if (!_interop.SupportedImageHandleTypes.Contains(
                    KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaqueNtHandle))
            {
                Fail("the host is not running in Vulkan rendering mode, so the compositor takes "
                   + "only Direct3D 11 handles: "
                   + string.Join(", ", _interop.SupportedImageHandleTypes));
                return;
            }

            // The same GPU the compositor is on, or there is nothing to share.
            _context = VulkanContext.Create(_interop.DeviceUuid, _interop.DeviceLuid, Validate);
            _device = new VulkanGlDevice(_context, exportable: true);
            (_renderDone, _renderDoneHandle) = _context.CreateExportableSemaphore();
            (_compositorDone, _compositorDoneHandle) = _context.CreateExportableSemaphore();
            _device.SetPresentSemaphores(_renderDone, _compositorDone);

            _importedRenderDone = _interop.ImportSemaphore(new PlatformHandle(
                _renderDoneHandle, KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaqueNtHandle));
            _importedCompositorDone = _interop.ImportSemaphore(new PlatformHandle(
                _compositorDoneHandle, KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaqueNtHandle));

            _surface = self.Compositor.CreateDrawingSurface();
            _visual = self.Compositor.CreateSurfaceVisual();
            _visual.Surface = _surface;
            _visual.Size = new Vector(Math.Max(Bounds.Width, 1), Math.Max(Bounds.Height, 1));
            ElementComposition.SetElementChildVisual(this, _visual);

            _engine.Initialize(_device);
            _started = true;
            Ready?.Invoke(_device.Capabilities, null);
            RequestFrame();
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
        }
        finally { _starting = false; }
    }

    /// <summary>Turn on the Vulkan validation layer. Costs performance; off by default.</summary>
    public bool Validate { get; set; }

    private void Fail(string why)
    {
        Unavailable = why;
        Ready?.Invoke(null, why);
    }

    private void OnInvalidateRequested()
    {
        if (Dispatcher.UIThread.CheckAccess()) RequestFrame();
        else Dispatcher.UIThread.Post(RequestFrame, DispatcherPriority.Background);
    }

    private void RequestFrame()
    {
        if (_disposed || !_started) return;
        if (_presenting) { _pendingFrame = true; return; }
        _ = RenderAsync();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        if (_visual is not null) _visual.Size = new Vector(Math.Max(size.Width, 1), Math.Max(size.Height, 1));
        RequestFrame();
        return size;
    }

    private async Task RenderAsync()
    {
        if (_device is null || _surface is null || _interop is null) return;
        _presenting = true;
        try
        {
            var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            var pxW = Math.Max((int)Math.Round(Bounds.Width * scale), 1);
            var pxH = Math.Max((int)Math.Round(Bounds.Height * scale), 1);

            // The real elapsed time, not a nominal sixtieth: the engine advances spin and
            // animation by it, and a fixed value makes both follow the refresh rate.
            var now = _clock.Elapsed;
            var delta = _lastFrameAt == default ? 1.0 / 60.0
                      : Math.Clamp((now - _lastFrameAt).TotalSeconds, 0.0, 0.1);
            _lastFrameAt = now;
            _engine.RenderFrame(0, pxW, pxH, scale, delta);

            var target = _device.Target;
            if (target.Width == 0 || target.SharedHandle == 0) return;

            // Re-import after a resize: the image behind the handle is a different one.
            if (_importedImage is null || _importedForHandle != target.SharedHandle
                || _importedWidth != target.Width || _importedHeight != target.Height)
            {
                if (_importedImage is not null) await _importedImage.DisposeAsync();
                _importedImage = _interop.ImportImage(
                    new PlatformHandle(target.SharedHandle,
                        KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaqueNtHandle),
                    new PlatformGraphicsExternalImageProperties
                    {
                        Width = target.Width,
                        Height = target.Height,
                        Format = PlatformGraphicsExternalImageFormat.R8G8B8A8UNorm,
                        MemorySize = target.ColourMemorySize,
                        MemoryOffset = 0,
                        TopLeftOrigin = true,
                        VulkanProperties = new PlatformGraphicsExternalImageVulkanProperties
                        {
                            Layout = (int)Silk.NET.Vulkan.ImageLayout.ShaderReadOnlyOptimal,
                            IsDedicatedAllocation = true,
                        },
                    });
                _importedForHandle = target.SharedHandle;
                _importedWidth = target.Width;
                _importedHeight = target.Height;
                // Nothing has signalled the compositor's semaphore for this image yet.
                _device.EnableWait(false);
            }

            await _surface.UpdateWithSemaphoresAsync(_importedImage, _importedRenderDone!, _importedCompositorDone!);
            PresentedFrames++;
            // From here the compositor does signal it, so the next frame may wait.
            _device.EnableWait(true);
        }
        catch (Exception ex)
        {
            // Not swallowed: a present that fails silently is a white window with no explanation,
            // which is exactly the thing that is hardest to diagnose later.
            _presentFailures++;
            Unavailable = $"present failed ({_presentFailures}): {ex.Message}";
            PresentFailed?.Invoke(Unavailable);
            Console.Error.WriteLine("[TileRidge.Vulkan] " + Unavailable);

            // The next submit must not wait on a semaphore the compositor never signalled.
            _device?.EnableWait(false);
        }
        finally
        {
            _presenting = false;
            if (_pendingFrame) { _pendingFrame = false; RequestFrame(); }
        }
    }

    // ---- input, shared with the OpenGL control ------------------------------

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

    public unsafe void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _engine.InvalidateRequested -= OnInvalidateRequested;
        _engine.ShutdownGl();
        _engine.Dispose();
        if (_context is not null)
        {
            if (_renderDone.Handle != 0) _context.Api.DestroySemaphore(_context.Device, _renderDone, null);
            if (_compositorDone.Handle != 0) _context.Api.DestroySemaphore(_context.Device, _compositorDone, null);
            _context.Dispose();
        }
        GC.SuppressFinalize(this);
    }
}
