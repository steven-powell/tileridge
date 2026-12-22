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

    // ---- the image pool ------------------------------------------------------
    //
    // Measured on a 240-frame travel pan with the cap binding: 0.357 ms of calling-thread time
    // per texture, of which 0.154 ms is vkCreateImage and vkAllocateMemory. Tiles are all the
    // same size, so almost every one of those allocations is for an image identical to one the
    // renderer threw away a moment ago.
    //
    // Safe because a texture only reaches DestroyTexture through Retire, which runs two frames
    // after the delete and behind the frame fence: by then nothing is sampling it. And the
    // upload barriers it straight from UNDEFINED, which discards whatever was in it.
    private readonly Dictionary<(int W, int H, uint Mips), Stack<GpuTexture>> _imagePool = new();
    private int _pooledImages;
    private long _imageAllocations, _imageReuses;

    /// <summary>How many images were created, and how many came back out of the pool.</summary>
    public (long Allocations, long Reuses) ImagePoolCounts => (_imageAllocations, _imageReuses);

    /// <summary>
    /// How many images to keep for reuse. A tile with its mip chain is about 350 KB, so the
    /// default is a ceiling on roughly 67 MB — enough to cover the churn of a pan without
    /// holding a cache of its own. Zero switches the pool off, which is how it is measured
    /// against itself in the same process rather than across two runs.
    /// </summary>
    public int MaxPooledImages
    {
        get => _maxPooledImages;
        set
        {
            _maxPooledImages = Math.Max(0, value);
            if (_pooledImages > _maxPooledImages) DrainImagePool();
        }
    }
    private int _maxPooledImages = 192;

    public void ResetImagePoolCounts() { _imageAllocations = 0; _imageReuses = 0; }

    private bool TryTakePooledImage(int w, int h, uint mips, out GpuTexture texture)
    {
        if (_imagePool.TryGetValue((w, h, mips), out var stack) && stack.Count > 0)
        {
            texture = stack.Pop();
            _pooledImages--;
            _imageReuses++;
            return true;
        }
        texture = default;
        return false;
    }

    private bool TryReturnPooledImage(in GpuTexture t)
    {
        if (_pooledImages >= _maxPooledImages || t.Image.Handle == 0 || t.View.Handle == 0) return false;
        var key = (t.Width, t.Height, t.MipLevels);
        if (!_imagePool.TryGetValue(key, out var stack)) _imagePool[key] = stack = new Stack<GpuTexture>();
        stack.Push(t);
        _pooledImages++;
        return true;
    }

    private void DrainImagePool()
    {
        foreach (var stack in _imagePool.Values)
            while (stack.Count > 0)
            {
                var t = stack.Pop();
                if (t.View.Handle != 0) _vk.DestroyImageView(_c.Device, t.View, null);
                if (t.Image.Handle != 0) _vk.DestroyImage(_c.Device, t.Image, null);
                if (t.Memory.Handle != 0) _vk.FreeMemory(_c.Device, t.Memory, null);
            }
        _imagePool.Clear();
        _pooledImages = 0;
    }

    private GpuTexture CreateTextureInternal(int width, int height, ReadOnlySpan<byte> rgba)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var w = Math.Max(width, 1);
        var h = Math.Max(height, 1);
        var mips = (uint)(Math.Floor(Math.Log2(Math.Max(w, h))) + 1);

        var texture = TakeOrCreateImage(w, h, mips);
        UploadFromStaging(texture.Image, w, h, mips, rgba);
        UploadsThisFrame++;
        UploadCpuMs += System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return texture;
    }

    /// <summary>
    /// An image, its memory and its view, out of the pool where there is one to be had.
    ///
    /// Shared by the inline path and the worker path rather than copied into both: the pool and
    /// the allocator are only safe from the render thread, and this is the part of making a
    /// texture that touches them.
    /// </summary>
    private GpuTexture TakeOrCreateImage(int w, int h, uint mips)
    {
        var allocFrom = System.Diagnostics.Stopwatch.GetTimestamp();
        if (TryTakePooledImage(w, h, mips, out var pooled))
        {
            UploadAllocMs += System.Diagnostics.Stopwatch.GetElapsedTime(allocFrom).TotalMilliseconds;
            return pooled;
        }
        _imageAllocations++;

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

        var vci = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = image,
            ViewType = ImageViewType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, mips, 0, 1),
        };
        VulkanContext.Check(_vk.CreateImageView(_c.Device, &vci, null, out var view), "vkCreateImageView");
        UploadAllocMs += System.Diagnostics.Stopwatch.GetElapsedTime(allocFrom).TotalMilliseconds;

        return new GpuTexture { Image = image, View = view, Memory = memory, MipLevels = mips, Width = w, Height = h };
    }


    /// <summary>
    /// Puts the pixels into level 0 and blits the mip chain out of it, into the frame's setup
    /// command buffer, which runs before any drawing in the same submission.
    ///
    /// Split out so a pooled image takes exactly this path and nothing else: an image that comes
    /// back from the pool needs the upload but not the creation, and leaving the two tangled is
    /// how one of them ends up subtly different from the other.
    /// </summary>
    private void UploadFromStaging(Image image, int w, int h, uint mips, ReadOnlySpan<byte> rgba)
    {
        var stageFrom = System.Diagnostics.Stopwatch.GetTimestamp();
        var staging = _alloc.Stage(rgba);
        UploadStageMs += System.Diagnostics.Stopwatch.GetElapsedTime(stageFrom).TotalMilliseconds;
        RecordUpload(SetupCommands(), image, w, h, mips, staging);
    }

    /// <summary>
    /// The commands themselves, into whichever buffer is passed: the frame's setup buffer on the
    /// inline path, the worker's own on the other. Identical either way, deliberately — this is
    /// the part that would otherwise exist twice and drift.
    /// </summary>
    private void RecordUpload(CommandBuffer cmd, Image image, int w, int h, uint mips, in GpuBuffer staging)
    {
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
        // Back into the pool rather than destroyed, while there is room. This only runs through
        // Retire, two frames after the delete and behind the frame fence, so the image is not
        // being sampled by anything by the time it is offered for reuse.
        if (TryReturnPooledImage(t)) return;

        if (t.View.Handle != 0) _vk.DestroyImageView(_c.Device, t.View, null);
        if (t.Image.Handle != 0) _vk.DestroyImage(_c.Device, t.Image, null);
        if (t.Memory.Handle != 0) _vk.FreeMemory(_c.Device, t.Memory, null);
    }
}
