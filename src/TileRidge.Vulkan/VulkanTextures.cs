using Silk.NET.Vulkan;

namespace TileRidge.Vulkan;

/// <summary>An image, its view and the sampler bound with it.</summary>
public struct GpuTexture
{
    public Image Image;
    public ImageView View;
    public DeviceMemory Memory;
    public uint MipLevels;
    public int Width, Height;
}

public sealed unsafe partial class VulkanGlDevice
{
    /// <summary>
    /// Uploads a tile texture and builds its mipmap chain on the GPU.
    ///
    /// The chain is made by blitting each level into the next rather than on the CPU, which is
    /// what <c>glGenerateMipmap</c> does underneath. All of it is recorded into the frame's setup
    /// command buffer, which runs before any drawing in the same submission.
    /// </summary>
    /// <summary>
    /// Milliseconds spent on the calling thread inside texture creation this frame, and the
    /// share of it in vkCreateImage and vkAllocateMemory.
    ///
    /// Measured before deciding anything about a transfer queue. A worker thread moves the
    /// recording and the submission off this thread but not the staging copy, which the span
    /// argument pins here; an image pool would move the allocation. Which of those is worth
    /// doing depends on where the time actually is, and the frame timings alone cannot say.
    /// </summary>
    public double UploadCpuMs { get; private set; }
    public double UploadAllocMs { get; private set; }
    public double UploadStageMs { get; private set; }
    public int UploadsThisFrame { get; private set; }

    internal void ResetUploadTiming()
    {
        UploadCpuMs = 0; UploadAllocMs = 0; UploadStageMs = 0; UploadsThisFrame = 0;
    }

    private GpuTexture CreateTextureInternal(int width, int height, ReadOnlySpan<byte> rgba)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var w = Math.Max(width, 1);
        var h = Math.Max(height, 1);
        var mips = (uint)(Math.Floor(Math.Log2(Math.Max(w, h))) + 1);

        var ici = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            Extent = new Extent3D((uint)w, (uint)h, 1),
            MipLevels = mips,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            // TransferSrc as well as Dst: generating the chain reads level n to write level n+1.
            Usage = ImageUsageFlags.TransferDstBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.SampledBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined,
        };
        var allocFrom = System.Diagnostics.Stopwatch.GetTimestamp();
        VulkanContext.Check(_vk.CreateImage(_c.Device, &ici, null, out var image), "vkCreateImage");
        _vk.GetImageMemoryRequirements(_c.Device, image, out var req);
        var ai = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = req.Size,
            MemoryTypeIndex = _c.FindMemoryType(req.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
        };
        VulkanContext.Check(_vk.AllocateMemory(_c.Device, &ai, null, out var memory), "vkAllocateMemory");
        VulkanContext.Check(_vk.BindImageMemory(_c.Device, image, memory, 0), "vkBindImageMemory");
        UploadAllocMs += System.Diagnostics.Stopwatch.GetElapsedTime(allocFrom).TotalMilliseconds;

        var stageFrom = System.Diagnostics.Stopwatch.GetTimestamp();
        var staging = _alloc.Stage(rgba);
        UploadStageMs += System.Diagnostics.Stopwatch.GetElapsedTime(stageFrom).TotalMilliseconds;
        var cmd = SetupCommands();

        // Whole chain to TRANSFER_DST, then level 0 receives the upload.
        Barrier(cmd, image, ImageAspectFlags.ColorBit, 0, mips,
            ImageLayout.Undefined, ImageLayout.TransferDstOptimal,
            AccessFlags.None, AccessFlags.TransferWriteBit,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit);

        var region = new BufferImageCopy
        {
            BufferOffset = 0,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageExtent = new Extent3D((uint)w, (uint)h, 1),
        };
        _vk.CmdCopyBufferToImage(cmd, staging.Handle, image, ImageLayout.TransferDstOptimal, 1, &region);

        int mipW = w, mipH = h;
        for (uint level = 1; level < mips; level++)
        {
            // The level just written becomes the source for the next.
            Barrier(cmd, image, ImageAspectFlags.ColorBit, level - 1, 1,
                ImageLayout.TransferDstOptimal, ImageLayout.TransferSrcOptimal,
                AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit,
                PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit);

            var nextW = Math.Max(mipW / 2, 1);
            var nextH = Math.Max(mipH / 2, 1);
            var blit = new ImageBlit
            {
                SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, level - 1, 0, 1),
                DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, level, 0, 1),
            };
            blit.SrcOffsets.Element0 = new Offset3D(0, 0, 0);
            blit.SrcOffsets.Element1 = new Offset3D(mipW, mipH, 1);
            blit.DstOffsets.Element0 = new Offset3D(0, 0, 0);
            blit.DstOffsets.Element1 = new Offset3D(nextW, nextH, 1);
            _vk.CmdBlitImage(cmd, image, ImageLayout.TransferSrcOptimal, image, ImageLayout.TransferDstOptimal,
                1, &blit, Filter.Linear);

            mipW = nextW; mipH = nextH;
        }

        // Everything but the last level is TRANSFER_SRC by now; the last is still TRANSFER_DST.
        if (mips > 1)
            Barrier(cmd, image, ImageAspectFlags.ColorBit, 0, mips - 1,
                ImageLayout.TransferSrcOptimal, ImageLayout.ShaderReadOnlyOptimal,
                AccessFlags.TransferReadBit, AccessFlags.ShaderReadBit,
                PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit);
        Barrier(cmd, image, ImageAspectFlags.ColorBit, mips - 1, 1,
            ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal,
            AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit);

        var vci = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = image,
            ViewType = ImageViewType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, mips, 0, 1),
        };
        VulkanContext.Check(_vk.CreateImageView(_c.Device, &vci, null, out var view), "vkCreateImageView");

        UploadsThisFrame++;
        UploadCpuMs += System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return new GpuTexture { Image = image, View = view, Memory = memory, MipLevels = mips, Width = w, Height = h };
    }

    private void Barrier(CommandBuffer cmd, Image image, ImageAspectFlags aspect,
        uint baseMip, uint mipCount, ImageLayout from, ImageLayout to,
        AccessFlags srcAccess, AccessFlags dstAccess,
        PipelineStageFlags srcStage, PipelineStageFlags dstStage)
    {
        var b = new ImageMemoryBarrier
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = from,
            NewLayout = to,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = image,
            SubresourceRange = new ImageSubresourceRange(aspect, baseMip, mipCount, 0, 1),
            SrcAccessMask = srcAccess,
            DstAccessMask = dstAccess,
        };
        _vk.CmdPipelineBarrier(cmd, srcStage, dstStage, 0, 0, null, 0, null, 1, &b);
    }

    private void DestroyTexture(in GpuTexture t)
    {
        if (t.View.Handle != 0) _vk.DestroyImageView(_c.Device, t.View, null);
        if (t.Image.Handle != 0) _vk.DestroyImage(_c.Device, t.Image, null);
        if (t.Memory.Handle != 0) _vk.FreeMemory(_c.Device, t.Memory, null);
    }
}
