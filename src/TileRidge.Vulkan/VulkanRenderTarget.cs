using Silk.NET.Vulkan;

namespace TileRidge.Vulkan;

/// <summary>
/// What the renderer draws into: a colour image, a depth image, and optionally a multisampled
/// pair resolved into the colour image at the end of the frame.
///
/// Deliberately not a swapchain. Nothing here needs a window, which is what lets the same device
/// serve the offscreen render checks, a future frame-by-frame recorder, and an Avalonia control
/// that presents the finished image through the compositor.
/// </summary>
public sealed unsafe class VulkanRenderTarget : IDisposable
{
    private readonly VulkanContext _c;
    private readonly bool _exportable;

    public Image Colour;
    public ImageView ColourView;
    public DeviceMemory ColourMemory;
    public ulong ColourMemorySize;
    public nint SharedHandle;          // Win32 NT handle, when exportable

    public Image Depth;
    public ImageView DepthView;
    public DeviceMemory DepthMemory;

    public Image MsaaColour;
    public ImageView MsaaColourView;
    public DeviceMemory MsaaColourMemory;
    public Image MsaaDepth;
    public ImageView MsaaDepthView;
    public DeviceMemory MsaaDepthMemory;

    public int Width, Height, Samples = 1;
    public const Format ColourFormat = Format.R8G8B8A8Unorm;
    public Format DepthFormat { get; private set; } = Format.D32Sfloat;

    /// <summary>True once the colour image has been drawn into at least once.</summary>
    public bool EverDrawn;

    public VulkanRenderTarget(VulkanContext c, bool exportable)
    {
        _c = c;
        _exportable = exportable;
        DepthFormat = c.PickDepthFormat();
    }

    public bool Matches(int width, int height, int samples) =>
        Colour.Handle != 0 && Width == width && Height == height && Samples == samples;

    public void Resize(int width, int height, int samples)
    {
        if (Matches(width, height, samples)) return;
        Release();
        Width = Math.Max(width, 1);
        Height = Math.Max(height, 1);
        Samples = Math.Max(samples, 1);

        // The colour image is what everyone else reads: sampled by the compositor, copied from
        // for a readback, and resolved into when multisampling is on.
        (Colour, ColourMemory, ColourMemorySize, SharedHandle) = CreateImage(
            ColourFormat, SampleCountFlags.Count1Bit,
            ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransferSrcBit
            | ImageUsageFlags.TransferDstBit | ImageUsageFlags.SampledBit,
            _exportable);
        ColourView = CreateView(Colour, ColourFormat, ImageAspectFlags.ColorBit);

        (Depth, DepthMemory, _, _) = CreateImage(DepthFormat, SampleCountFlags.Count1Bit,
            ImageUsageFlags.DepthStencilAttachmentBit, false);
        DepthView = CreateView(Depth, DepthFormat, ImageAspectFlags.DepthBit);

        if (Samples > 1)
        {
            var s = (SampleCountFlags)Samples;
            (MsaaColour, MsaaColourMemory, _, _) = CreateImage(ColourFormat, s,
                ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransientAttachmentBit, false);
            MsaaColourView = CreateView(MsaaColour, ColourFormat, ImageAspectFlags.ColorBit);
            (MsaaDepth, MsaaDepthMemory, _, _) = CreateImage(DepthFormat, s,
                ImageUsageFlags.DepthStencilAttachmentBit | ImageUsageFlags.TransientAttachmentBit, false);
            MsaaDepthView = CreateView(MsaaDepth, DepthFormat, ImageAspectFlags.DepthBit);
        }
        EverDrawn = false;
    }

    private (Image, DeviceMemory, ulong, nint) CreateImage(
        Format format, SampleCountFlags samples, ImageUsageFlags usage, bool exportable)
    {
        var ext = new ExternalMemoryImageCreateInfo
        {
            SType = StructureType.ExternalMemoryImageCreateInfo,
            HandleTypes = ExternalMemoryHandleTypeFlags.OpaqueWin32Bit,
        };
        var ici = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            PNext = exportable ? &ext : null,
            ImageType = ImageType.Type2D,
            Format = format,
            Extent = new Extent3D((uint)Width, (uint)Height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = samples,
            Tiling = ImageTiling.Optimal,
            Usage = usage,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined,
        };
        VulkanContext.Check(_c.Api.CreateImage(_c.Device, &ici, null, out var image), "vkCreateImage");
        _c.Api.GetImageMemoryRequirements(_c.Device, image, out var req);

        var dedicated = new MemoryDedicatedAllocateInfo { SType = StructureType.MemoryDedicatedAllocateInfo, Image = image };
        var export = new ExportMemoryAllocateInfo
        {
            SType = StructureType.ExportMemoryAllocateInfo,
            PNext = &dedicated,
            HandleTypes = ExternalMemoryHandleTypeFlags.OpaqueWin32Bit,
        };
        var ai = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            PNext = exportable ? &export : &dedicated,
            AllocationSize = req.Size,
            MemoryTypeIndex = _c.FindMemoryType(req.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
        };
        VulkanContext.Check(_c.Api.AllocateMemory(_c.Device, &ai, null, out var memory), "vkAllocateMemory");
        VulkanContext.Check(_c.Api.BindImageMemory(_c.Device, image, memory, 0), "vkBindImageMemory");

        nint handle = 0;
        if (exportable)
        {
            var get = new MemoryGetWin32HandleInfoKHR
            {
                SType = StructureType.MemoryGetWin32HandleInfoKhr,
                Memory = memory,
                HandleType = ExternalMemoryHandleTypeFlags.OpaqueWin32Bit,
            };
            VulkanContext.Check(_c.MemWin32.GetMemoryWin32Handle(_c.Device, &get, &handle), "vkGetMemoryWin32HandleKHR");
        }
        return (image, memory, req.Size, handle);
    }

    private ImageView CreateView(Image image, Format format, ImageAspectFlags aspect)
    {
        var vci = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = image,
            ViewType = ImageViewType.Type2D,
            Format = format,
            SubresourceRange = new ImageSubresourceRange(aspect, 0, 1, 0, 1),
        };
        VulkanContext.Check(_c.Api.CreateImageView(_c.Device, &vci, null, out var view), "vkCreateImageView");
        return view;
    }

    public void Release()
    {
        var vk = _c.Api;
        void Drop(ref Image i, ref ImageView v, ref DeviceMemory m)
        {
            if (v.Handle != 0) { vk.DestroyImageView(_c.Device, v, null); v = default; }
            if (i.Handle != 0) { vk.DestroyImage(_c.Device, i, null); i = default; }
            if (m.Handle != 0) { vk.FreeMemory(_c.Device, m, null); m = default; }
        }
        Drop(ref Colour, ref ColourView, ref ColourMemory);
        Drop(ref Depth, ref DepthView, ref DepthMemory);
        Drop(ref MsaaColour, ref MsaaColourView, ref MsaaColourMemory);
        Drop(ref MsaaDepth, ref MsaaDepthView, ref MsaaDepthMemory);
        SharedHandle = 0;
        Width = Height = 0;
        EverDrawn = false;
    }

    public void Dispose() => Release();
}
