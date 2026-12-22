using Semaphore = Silk.NET.Vulkan.Semaphore;
using Silk.NET.Vulkan;

namespace VkPresent;

using TileRidge.Vulkan;

/// <summary>
/// A Vulkan image another process's compositor can read, plus the two semaphores that say when
/// each side may touch it.
///
/// The image's memory is allocated exportable, and the handle handed over is an NT handle, which
/// is what Avalonia reported it accepts when it is itself running on Vulkan.
/// </summary>
public sealed unsafe class SharedImage : IDisposable
{
    private readonly VulkanContext _c;
    public Image Image;
    public DeviceMemory Memory;
    public ulong MemorySize;
    public nint ImageHandle;        // Win32 NT handle for the memory
    public Semaphore RenderFinished;    // we signal, the compositor waits
    public Semaphore CompositorFinished; // the compositor signals, we wait
    public nint RenderFinishedHandle, CompositorFinishedHandle;
    public readonly int Width, Height;
    public bool EverRendered;

    public SharedImage(VulkanContext c, int width, int height)
    {
        _c = c; Width = width; Height = height;
        var vk = c.Api;

        // ---- an image whose memory can leave this process ----
        var ext = new ExternalMemoryImageCreateInfo
        {
            SType = StructureType.ExternalMemoryImageCreateInfo,
            HandleTypes = ExternalMemoryHandleTypeFlags.OpaqueWin32Bit,
        };
        var ici = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            PNext = &ext,
            ImageType = ImageType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            Extent = new Extent3D((uint)width, (uint)height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.SampledBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined,
        };
        VulkanContext.Check(vk.CreateImage(c.Device, &ici, null, out Image), "vkCreateImage");

        vk.GetImageMemoryRequirements(c.Device, Image, out var req);
        MemorySize = req.Size;

        // Dedicated allocation: the usual requirement for an image that is going to be shared,
        // and what Avalonia's import path expects to be told about.
        var dedicated = new MemoryDedicatedAllocateInfo
        {
            SType = StructureType.MemoryDedicatedAllocateInfo,
            Image = Image,
        };
        var exportInfo = new ExportMemoryAllocateInfo
        {
            SType = StructureType.ExportMemoryAllocateInfo,
            PNext = &dedicated,
            HandleTypes = ExternalMemoryHandleTypeFlags.OpaqueWin32Bit,
        };
        var alloc = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            PNext = &exportInfo,
            AllocationSize = req.Size,
            MemoryTypeIndex = c.FindMemoryType(req.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
        };
        VulkanContext.Check(vk.AllocateMemory(c.Device, &alloc, null, out Memory), "vkAllocateMemory");
        VulkanContext.Check(vk.BindImageMemory(c.Device, Image, Memory, 0), "vkBindImageMemory");

        var getHandle = new MemoryGetWin32HandleInfoKHR
        {
            SType = StructureType.MemoryGetWin32HandleInfoKhr,
            Memory = Memory,
            HandleType = ExternalMemoryHandleTypeFlags.OpaqueWin32Bit,
        };
        nint h;
        VulkanContext.Check(c.MemWin32.GetMemoryWin32Handle(c.Device, &getHandle, &h), "vkGetMemoryWin32HandleKHR");
        ImageHandle = h;

        RenderFinished = CreateExportableSemaphore(out RenderFinishedHandle);
        CompositorFinished = CreateExportableSemaphore(out CompositorFinishedHandle);
    }

    private Semaphore CreateExportableSemaphore(out nint handle)
    {
        var vk = _c.Api;
        var export = new ExportSemaphoreCreateInfo
        {
            SType = StructureType.ExportSemaphoreCreateInfo,
            HandleTypes = ExternalSemaphoreHandleTypeFlags.OpaqueWin32Bit,
        };
        var sci = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo, PNext = &export };
        VulkanContext.Check(vk.CreateSemaphore(_c.Device, &sci, null, out var sem), "vkCreateSemaphore");

        var get = new SemaphoreGetWin32HandleInfoKHR
        {
            SType = StructureType.SemaphoreGetWin32HandleInfoKhr,
            Semaphore = sem,
            HandleType = ExternalSemaphoreHandleTypeFlags.OpaqueWin32Bit,
        };
        nint h;
        VulkanContext.Check(_c.SemWin32.GetSemaphoreWin32Handle(_c.Device, &get, &h), "vkGetSemaphoreWin32HandleKHR");
        handle = h;
        return sem;
    }

    public void Dispose()
    {
        var vk = _c.Api;
        vk.DeviceWaitIdle(_c.Device);
        if (RenderFinished.Handle != 0) vk.DestroySemaphore(_c.Device, RenderFinished, null);
        if (CompositorFinished.Handle != 0) vk.DestroySemaphore(_c.Device, CompositorFinished, null);
        if (Image.Handle != 0) vk.DestroyImage(_c.Device, Image, null);
        if (Memory.Handle != 0) vk.FreeMemory(_c.Device, Memory, null);
    }
}
