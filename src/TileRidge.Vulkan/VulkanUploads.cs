using System.Collections.Concurrent;
using Silk.NET.Vulkan;

namespace TileRidge.Vulkan;

/// <summary>One texture on its way to the card, and everything that has to outlive the handing over.</summary>
internal sealed class PendingUpload
{
    public uint Handle;
    public GpuTexture Texture;
    public GpuBuffer Staging;
    public int Width, Height;
    public uint Mips;

    /// <summary>Set when the engine deletes the handle before the upload lands.</summary>
    public bool Cancelled;
}

public sealed unsafe partial class VulkanGlDevice
{
    // ---- uploading on a second queue ----------------------------------------
    //
    // Without this, creating a texture records its copy and its mip blits into the frame's own
    // command buffer, on the thread that is drawing, and the frame's submission carries them in
    // front of the drawing. Measured on a travel pan with the image pool on, that is 0.118 ms of
    // drawing-thread time a texture, of which about 0.02 ms is the copy into staging memory and
    // cannot move: CreateTexture is handed a span, which does not outlive the call.
    //
    // So: the render thread still takes the image from the pool and fills the staging buffer,
    // and a worker records, submits to the second queue and waits for its fence. The handle
    // comes back at once but is not drawable until the worker publishes it, which is what
    // IsTextureReady is for — a tile holding one goes on borrowing its coarser ancestor instead
    // of drawing nothing.

    private Thread? _uploadWorker;
    private readonly BlockingCollection<PendingUpload> _uploadQueue = new();
    private readonly ConcurrentQueue<PendingUpload> _uploadDone = new();
    private readonly Dictionary<uint, PendingUpload> _pendingUploads = new();
    private CommandPool _uploadPool;
    private CommandBuffer _uploadCmd;
    private Fence _uploadFence;
    private long _uploadsPublished, _uploadsCancelled;

    /// <summary>
    /// Upload textures on a second queue from a worker thread, where the device has one.
    ///
    /// On by default. What is left on the drawing thread is then the copy into staging memory,
    /// which cannot move: CreateTexture is handed a span, and a span does not outlive the call.
    ///
    /// Switched off where the graphics family offers a single queue, which plenty do. Changing
    /// it is honoured from the next texture onwards; anything in flight finishes as it started.
    /// </summary>
    public bool UseTransferQueue
    {
        get => _useTransferQueue && _c.HasTransferQueue;
        set => _useTransferQueue = value;
    }
    private bool _useTransferQueue = true;

    /// <summary>Textures handed out whose pixels have not reached the card yet.</summary>
    public int TextureUploadsPending => _pendingUploads.Count;

    /// <summary>
    /// How many uploads may be outstanding before the worker is bypassed and the next texture
    /// is uploaded on the drawing thread instead.
    ///
    /// The per-frame upload cap does not bound this on its own: with the worker, an upload does
    /// not finish inside the frame that queued it, so a worker slower than the tiles arrive
    /// accumulates them without limit — each one holding an image and a staging buffer. Forced
    /// to 30 ms an upload, a cold start queued 7,003 and published 226.
    ///
    /// Going inline is the backpressure: it costs the drawing thread the time the worker was
    /// there to save, which is exactly the right thing for a device that cannot keep up, and it
    /// paces the producer to the consumer without a queue depth to tune.
    /// </summary>
    public int MaxPendingUploads { get; set; } = 64;

    /// <summary>How many uploads the worker finished, and how many were deleted before it could.</summary>
    public (long Published, long Cancelled) UploadQueueCounts => (_uploadsPublished, _uploadsCancelled);

    /// <summary>True unless this handle is still on its way to the card.</summary>
    public bool IsTextureReady(uint handle) => !_pendingUploads.ContainsKey(handle);

    private void StartUploadWorker()
    {
        if (_uploadWorker is not null || !_c.HasTransferQueue) return;

        var pci = new CommandPoolCreateInfo
        {
            SType = StructureType.CommandPoolCreateInfo,
            QueueFamilyIndex = _c.QueueFamily,
            Flags = CommandPoolCreateFlags.ResetCommandBufferBit,
        };
        VulkanContext.Check(_vk.CreateCommandPool(_c.Device, &pci, null, out _uploadPool), "upload command pool");

        var ai = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _uploadPool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1,
        };
        VulkanContext.Check(_vk.AllocateCommandBuffers(_c.Device, &ai, out _uploadCmd), "upload command buffer");

        var fci = new FenceCreateInfo { SType = StructureType.FenceCreateInfo };
        VulkanContext.Check(_vk.CreateFence(_c.Device, &fci, null, out _uploadFence), "upload fence");

        _uploadWorker = new Thread(UploadLoop)
        {
            IsBackground = true,
            Name = "TileRidge upload",
        };
        _uploadWorker.Start();
    }

    /// <summary>
    /// One at a time, on purpose. Eight textures a frame at sixty frames a second is 480 a
    /// second, and each is a copy and eight blits of a quarter-megapixel image — microseconds of
    /// device time. Several in flight would buy throughput this does not need and would cost a
    /// command buffer and a fence each to keep straight.
    /// </summary>
    private void UploadLoop()
    {
        // Set TILERIDGE_VK_SLOW_UPLOADS to a number of milliseconds to hold every upload back.
        // The interesting paths here are the ones that only happen while something is in
        // flight — a handle deleted before it lands, a still view waiting for the last tile —
        // and on this hardware an upload is over before anything can get in its way.
        var slow = int.TryParse(Environment.GetEnvironmentVariable("TILERIDGE_VK_SLOW_UPLOADS"), out var ms) ? ms : 0;

        foreach (var item in _uploadQueue.GetConsumingEnumerable())
        {
            if (slow > 0) Thread.Sleep(slow);
            try
            {
                _vk.ResetFences(_c.Device, 1, in _uploadFence);
                _vk.ResetCommandBuffer(_uploadCmd, CommandBufferResetFlags.None);
                var begin = new CommandBufferBeginInfo
                {
                    SType = StructureType.CommandBufferBeginInfo,
                    Flags = CommandBufferUsageFlags.OneTimeSubmitBit,
                };
                _vk.BeginCommandBuffer(_uploadCmd, &begin);
                RecordUpload(_uploadCmd, item.Texture.Image, item.Width, item.Height, item.Mips, item.Staging);
                _vk.EndCommandBuffer(_uploadCmd);

                var cmd = _uploadCmd;
                var submit = new SubmitInfo
                {
                    SType = StructureType.SubmitInfo,
                    CommandBufferCount = 1,
                    PCommandBuffers = &cmd,
                };
                var queue = _c.TransferQueue;
                // Checked, because Vulkan returns a code rather than throwing: a submit that
                // failed would leave the fence unsignalled and the wait below would never
                // return, hanging the worker and then the join that closes the device.
                var submitted = _vk.QueueSubmit(queue, 1, &submit, _uploadFence);
                if (submitted != Result.Success)
                {
                    item.Cancelled = true;
                }
                else
                {
                    var fence = _uploadFence;
                    _vk.WaitForFences(_c.Device, 1, &fence, true, ulong.MaxValue);
                }
            }
            catch (Exception)
            {
                // A failed upload must still come back, or its handle stays pending for ever and
                // every tile that borrowed past it goes on borrowing.
                item.Cancelled = true;
            }
            _uploadDone.Enqueue(item);
            _needsRedraw = true;      // the picture changes when this lands, and nothing else asks
        }
    }

    /// <summary>
    /// Takes in the finished uploads. On the render thread, at the top of a frame, so that the
    /// texture dictionary, the image pool and the allocator are only ever touched from here.
    /// </summary>
    private void CollectFinishedUploads()
    {
        while (_uploadDone.TryDequeue(out var item))
        {
            _pendingUploads.Remove(item.Handle);
            _alloc.Destroy(item.Staging);
            if (item.Cancelled)
            {
                // Deleted while it was in flight. Destroyed now rather than when the delete came
                // in, because until the fence signalled the device was still reading the image.
                DestroyTexture(item.Texture);
                _uploadsCancelled++;
            }
            else
            {
                _textures[item.Handle] = item.Texture;
                _uploadsPublished++;
            }
        }
    }

    /// <summary>
    /// Hands a texture to the worker, having done on this thread the parts that cannot move:
    /// taking the image from the pool, and copying the caller's pixels, which are a span and do
    /// not outlive the call.
    /// </summary>
    private uint CreateTextureOnWorker(int width, int height, ReadOnlySpan<byte> rgba)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var w = Math.Max(width, 1);
        var h = Math.Max(height, 1);
        var mips = (uint)(Math.Floor(Math.Log2(Math.Max(w, h))) + 1);

        var texture = TakeOrCreateImage(w, h, mips);

        // Its own staging buffer, not the frame's. The frame's are recycled behind the frame
        // fence, which says nothing about whether the worker's submission has finished reading.
        var staging = _alloc.CreateBuffer((ulong)rgba.Length,
            BufferUsageFlags.TransferSrcBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        var stageFrom = System.Diagnostics.Stopwatch.GetTimestamp();
        rgba.CopyTo(new Span<byte>((void*)staging.Mapped, rgba.Length));
        UploadStageMs += System.Diagnostics.Stopwatch.GetElapsedTime(stageFrom).TotalMilliseconds;

        UploadsThisFrame++;
        UploadCpuMs += System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        var handle = _nextHandle++;
        var item = new PendingUpload
        {
            Handle = handle,
            Texture = texture,
            Staging = staging,
            Width = w, Height = h, Mips = mips,
        };
        _pendingUploads[handle] = item;
        _uploadQueue.Add(item);
        return handle;
    }

    /// <summary>Marks an in-flight upload for destruction rather than publication.</summary>
    private bool CancelPendingUpload(uint handle)
    {
        if (!_pendingUploads.TryGetValue(handle, out var item)) return false;
        item.Cancelled = true;
        return true;
    }

    private void StopUploadWorker()
    {
        if (_uploadWorker is null) return;
        _uploadQueue.CompleteAdding();
        _uploadWorker.Join();
        _uploadWorker = null;

        // Whatever the worker finished after the last frame still holds an image and a staging
        // buffer, and the device teardown counts every one of them.
        CollectFinishedUploads();
        foreach (var item in _pendingUploads.Values)
        {
            _alloc.Destroy(item.Staging);
            DestroyTexture(item.Texture);
        }
        _pendingUploads.Clear();

        if (_uploadFence.Handle != 0) { _vk.DestroyFence(_c.Device, _uploadFence, null); _uploadFence = default; }
        if (_uploadPool.Handle != 0) { _vk.DestroyCommandPool(_c.Device, _uploadPool, null); _uploadPool = default; }
    }
}
