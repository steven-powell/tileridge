using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Silk.NET.Vulkan;
using VkPresent;
using TileRidge.Vulkan;
using Semaphore = Silk.NET.Vulkan.Semaphore;

class Program
{
    [STAThread]
    static void Main(string[] args) =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // Avalonia must itself be on Vulkan: in its default ANGLE mode the compositor accepts
            // only D3D11 texture handles, and a Vulkan image cannot be handed over as one.
            .With(new Win32PlatformOptions { RenderingMode = new[] { Win32RenderingMode.Vulkan } })
            .LogToTrace()
            .StartWithClassicDesktopLifetime(args);
}

class App : Application
{
    public override void Initialize() => Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        var log = new TextBlock { FontFamily = "Consolas", FontSize = 12, Foreground = Brushes.White, Text = "starting…" };
        var surfaceHost = new VulkanSurfaceControl(log) { Width = 520, Height = 300 };
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock { Text = "Vulkan rendering into Avalonia's compositor", Foreground = Brushes.White, FontSize = 16 });
        panel.Children.Add(surfaceHost);
        panel.Children.Add(log);
        var w = new Window { Width = 580, Height = 520, Background = Brushes.Black, Title = "Vulkan present probe", Content = panel };
        if (ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime d)
            d.MainWindow = w;
        base.OnFrameworkInitializationCompleted();
    }
}

/// <summary>
/// Renders with its own Vulkan device and hands the result to Avalonia's compositor.
///
/// There is no control base for this the way there is for OpenGL: the image is created
/// exportable, its Win32 handle is imported by the compositor, and the two sides take turns
/// through a pair of semaphores.
/// </summary>
public class VulkanSurfaceControl : Control
{
    private readonly TextBlock _log;
    private VulkanContext? _vk;
    private SharedImage? _shared;
    private CompositionDrawingSurface? _surface;
    private ICompositionGpuInterop? _interop;
    private ICompositionImportedGpuImage? _imported;
    private ICompositionImportedGpuSemaphore? _renderFinished, _compositorFinished;
    private CommandPool _pool;
    private CommandBuffer _cmd;
    private Fence _inFlight;
    private int _frame;
    private readonly List<string> _lines = new();

    public VulkanSurfaceControl(TextBlock log) => _log = log;

    private void Say(string s)
    {
        _lines.Add(s);
        Console.WriteLine(s);
        _log.Text = string.Join("\n", _lines);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _ = StartAsync();
    }

    private async Task StartAsync()
    {
        try
        {
            var selfVisual = ElementComposition.GetElementVisual(this)!;
            var compositor = selfVisual.Compositor;
            _interop = await compositor.TryGetCompositionGpuInterop();
            if (_interop is null) { Say("no GPU interop on this compositor"); return; }
            Say($"interop images: {string.Join(", ", _interop.SupportedImageHandleTypes)}");
            Say($"interop semaphores: {string.Join(", ", _interop.SupportedSemaphoreTypes)}");

            if (!_interop.SupportedImageHandleTypes.Contains(KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaqueNtHandle))
            { Say("compositor does not take Vulkan NT handles here"); return; }

            // Validation on by default here: this program exists to be checked, not to be fast.
            _vk = VulkanContext.Create(_interop.DeviceUuid, _interop.DeviceLuid, validate: true);
            Say($"vulkan device: {_vk.DeviceName}");

            // Wait for a real layout pass: at attach the bounds are still zero, and an image
            // sized from them presents happily while showing a 16-pixel square nobody can see.
            for (int i = 0; i < 100 && (Bounds.Width < 2 || Bounds.Height < 2); i++)
                await Task.Delay(20);
            var w = (int)Math.Max(Bounds.Width, 16);
            var h = (int)Math.Max(Bounds.Height, 16);
            _shared = new SharedImage(_vk, w, h);
            Say($"shared image {w}x{h}, memory {_shared.MemorySize} bytes, handle 0x{_shared.ImageHandle:X}");

            CreateCommandPool();

            _imported = _interop.ImportImage(
                new PlatformHandle(_shared.ImageHandle, KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaqueNtHandle),
                new PlatformGraphicsExternalImageProperties
                {
                    Width = w,
                    Height = h,
                    Format = PlatformGraphicsExternalImageFormat.R8G8B8A8UNorm,
                    MemorySize = _shared.MemorySize,
                    MemoryOffset = 0,
                    TopLeftOrigin = true,
                    VulkanProperties = new PlatformGraphicsExternalImageVulkanProperties
                    {
                        // The layout the image is left in when we hand it over.
                        Layout = (int)ImageLayout.ShaderReadOnlyOptimal,
                        IsDedicatedAllocation = true,
                    },
                });
            _renderFinished = _interop.ImportSemaphore(
                new PlatformHandle(_shared.RenderFinishedHandle, KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaqueNtHandle));
            _compositorFinished = _interop.ImportSemaphore(
                new PlatformHandle(_shared.CompositorFinishedHandle, KnownPlatformGraphicsExternalImageHandleTypes.VulkanOpaqueNtHandle));
            Say("imported image and both semaphores");

            _surface = compositor.CreateDrawingSurface();
            var visual = compositor.CreateSurfaceVisual();
            visual.Surface = _surface;
            visual.Size = new Avalonia.Vector(w, h);
            ElementComposition.SetElementChildVisual(this, visual);
            Say("surface visual attached");

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += async (_, _) => await RenderOnce();
            timer.Start();
        }
        catch (Exception ex) { Say("FAILED: " + ex.Message); Console.WriteLine(ex); }
    }

    private unsafe void CreateCommandPool()
    {
        var pci = new CommandPoolCreateInfo
        {
            SType = StructureType.CommandPoolCreateInfo,
            QueueFamilyIndex = _vk!.QueueFamily,
            Flags = CommandPoolCreateFlags.ResetCommandBufferBit,
        };
        VulkanContext.Check(_vk.Api.CreateCommandPool(_vk.Device, &pci, null, out _pool), "vkCreateCommandPool");

        // One command buffer, reused, and a fence to say when the GPU has finished with it.
        // Freeing or re-recording a buffer that is still executing is undefined, and this driver
        // happened to tolerate it: the validation layer did not.
        var ai = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _pool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1,
        };
        VulkanContext.Check(_vk.Api.AllocateCommandBuffers(_vk.Device, &ai, out _cmd), "vkAllocateCommandBuffers");

        // Created signalled, so the first frame does not wait for work that never happened.
        var fci = new FenceCreateInfo { SType = StructureType.FenceCreateInfo, Flags = FenceCreateFlags.SignaledBit };
        VulkanContext.Check(_vk.Api.CreateFence(_vk.Device, &fci, null, out _inFlight), "vkCreateFence");
    }

    private bool _busy;

    private async Task RenderOnce()
    {
        if (_busy || _vk is null || _shared is null || _surface is null || _imported is null) return;
        _busy = true;
        try
        {
            // A colour that changes every frame, so a static picture cannot be mistaken for a
            // working one.
            var t = _frame++ / 20.0;
            var colour = new ClearColorValue(
                (float)(0.5 + 0.5 * Math.Sin(t)),
                (float)(0.5 + 0.5 * Math.Sin(t + 2.1)),
                (float)(0.5 + 0.5 * Math.Sin(t + 4.2)), 1f);

            RecordAndSubmit(in colour);
            await _surface.UpdateWithSemaphoresAsync(_imported, _renderFinished!, _compositorFinished!);
            if (_frame == 1) Say("first frame presented");
            if (_frame % 20 == 0)
                // "0 errors" with no layer loaded means nothing was checked, not that nothing
                // was wrong, and the two read identically if you do not say so.
                Say(_vk!.ValidationLayerMissing
                    ? $"frames presented: {_frame}   validation: NOT RUN (VK_LAYER_KHRONOS_validation is not installed)"
                    : $"frames presented: {_frame}   validation: {_vk.ValidationErrors} errors, {_vk.ValidationWarnings} warnings");
        }
        catch (Exception ex) { Say("render failed: " + ex.Message); Console.WriteLine(ex); }
        finally { _busy = false; }
    }

    private unsafe void RecordAndSubmit(in ClearColorValue colourIn)
    {
        var colour = colourIn;
        var vk = _vk!.Api;

        // Wait for the previous submission before touching the buffer again.
        var fence = _inFlight;
        vk.WaitForFences(_vk.Device, 1, &fence, true, ulong.MaxValue);
        vk.ResetFences(_vk.Device, 1, &fence);
        vk.ResetCommandBuffer(_cmd, CommandBufferResetFlags.None);
        var cmd = _cmd;

        var bi = new CommandBufferBeginInfo { SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit };
        vk.BeginCommandBuffer(cmd, &bi);

        var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);

        // Into a layout that can be cleared. The first frame comes from UNDEFINED; later ones
        // from the layout the compositor read it in.
        var toTransfer = new ImageMemoryBarrier
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = _shared!.EverRendered ? ImageLayout.ShaderReadOnlyOptimal : ImageLayout.Undefined,
            NewLayout = ImageLayout.TransferDstOptimal,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = _shared.Image,
            SubresourceRange = range,
            SrcAccessMask = AccessFlags.None,
            DstAccessMask = AccessFlags.TransferWriteBit,
        };
        vk.CmdPipelineBarrier(cmd, PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit,
            0, 0, null, 0, null, 1, &toTransfer);

        vk.CmdClearColorImage(cmd, _shared.Image, ImageLayout.TransferDstOptimal, &colour, 1, &range);

        // And back into the layout we promised the compositor it would find.
        var toRead = new ImageMemoryBarrier
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = ImageLayout.TransferDstOptimal,
            NewLayout = ImageLayout.ShaderReadOnlyOptimal,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = _shared.Image,
            SubresourceRange = range,
            SrcAccessMask = AccessFlags.TransferWriteBit,
            DstAccessMask = AccessFlags.ShaderReadBit,
        };
        vk.CmdPipelineBarrier(cmd, PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit,
            0, 0, null, 0, null, 1, &toRead);

        vk.EndCommandBuffer(cmd);

        var signal = _shared.RenderFinished;
        var wait = _shared.CompositorFinished;
        var waitStage = PipelineStageFlags.AllCommandsBit;
        var si = new SubmitInfo
        {
            SType = StructureType.SubmitInfo,
            CommandBufferCount = 1,
            PCommandBuffers = &cmd,
            SignalSemaphoreCount = 1,
            PSignalSemaphores = &signal,
            // Nothing has signalled the compositor's semaphore before the first present.
            WaitSemaphoreCount = _shared.EverRendered ? 1u : 0u,
            PWaitSemaphores = _shared.EverRendered ? &wait : null,
            PWaitDstStageMask = _shared.EverRendered ? &waitStage : null,
        };
        VulkanContext.Check(vk.QueueSubmit(_vk.Queue, 1, &si, _inFlight), "vkQueueSubmit");
        _shared.EverRendered = true;
    }
}
