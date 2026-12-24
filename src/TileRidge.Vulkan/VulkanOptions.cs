using TileRidge.Gl;
using Silk.NET.Vulkan;
using Semaphore = Silk.NET.Vulkan.Semaphore;

namespace TileRidge.Vulkan;

public sealed unsafe partial class VulkanGlDevice
{
    /// <summary>
    /// Strength of the procedural window-and-wall detail, 0 to 1, read by the scene shader.
    ///
    /// Nothing to negotiate with the device: it is arithmetic in the fragment shader, so unlike
    /// anisotropy, multisampling or ray query there is no capability to check.
    /// </summary>
    internal float FacadeDetail { get; private set; }

    private int _requestedSamples = 1;
    private bool _timingOn, _timingPending;
    private double? _lastGpuMs;
    private GpuFeatureReport _report = GpuFeatureReport.Empty;
    private GpuOptions _lastOptions = new();
    private int _appliedVersion = -1;
    private bool _needsRedraw;

    // Set by a host that presents the image: it signals when the renderer has finished, and
    // waits before drawing over something the compositor is still reading.
    private Semaphore _signalSemaphore, _waitSemaphore;
    private bool _waitEnabled;

    /// <summary>Buffer allocations made, and reuses from the pool. Reuses should dominate.</summary>
    public (long Allocations, long Reuses) BufferPoolCounts => (_alloc.Allocations, _alloc.Reuses);

    public GpuFeatureReport GpuFeatures => _report;
    public double? LastGpuMilliseconds => _lastGpuMs;

    /// <summary>
    /// Free video memory in MB. Unlike the GL backend's NVIDIA-only query, VK_EXT_memory_budget
    /// is a Khronos extension that any vendor may implement.
    /// </summary>
    public int? FreeVideoMemoryMb
    {
        get
        {
            if (!_c.HasMemoryBudget) return null;
            var budget = new PhysicalDeviceMemoryBudgetPropertiesEXT
            {
                SType = StructureType.PhysicalDeviceMemoryBudgetPropertiesExt,
            };
            var props = new PhysicalDeviceMemoryProperties2
            {
                SType = StructureType.PhysicalDeviceMemoryProperties2,
                PNext = &budget,
            };
            _vk.GetPhysicalDeviceMemoryProperties2(_c.Physical, &props);

            ulong free = 0;
            for (int i = 0; i < props.MemoryProperties.MemoryHeapCount; i++)
            {
                // Device-local heaps only: host memory is not what a texture cache competes for.
                if ((props.MemoryProperties.MemoryHeaps[i].Flags & MemoryHeapFlags.DeviceLocalBit) == 0) continue;
                var heapBudget = budget.HeapBudget[i];
                var heapUsage = budget.HeapUsage[i];
                if (heapBudget > heapUsage) free += heapBudget - heapUsage;
            }
            return free == 0 ? null : (int)(free / (1024 * 1024));
        }
    }

    public bool TakeNeedsRedraw()
    {
        var v = _needsRedraw;
        _needsRedraw = false;
        return v;
    }

    /// <summary>Hands the renderer the two semaphores a compositor synchronises with.</summary>
    public void SetPresentSemaphores(Semaphore signalWhenDone, Semaphore waitBeforeDrawing)
    {
        _signalSemaphore = signalWhenDone;
        _waitSemaphore = waitBeforeDrawing;
    }

    /// <summary>After the first present, the compositor's semaphore is worth waiting on.</summary>
    public void EnableWait(bool enabled) => _waitEnabled = enabled;

    public void ApplyGpuOptions(GpuOptions options)
    {
        if (options.Version == _appliedVersion && ReferenceEquals(options, _lastOptions)) return;
        _appliedVersion = options.Version;
        _lastOptions = options;
        Apply(options);
    }

    /// <summary>Rebuilds the report from the options last applied.</summary>
    internal void RefreshReport() => Apply(_lastOptions);

    private void Apply(GpuOptions options)
    {

        var wantSamples = options.Multisampling;
        var samplesReason = "";
        if (wantSamples > 1 && wantSamples > _c.MaxSampleCount)
        {
            wantSamples = _c.MaxSampleCount;
            samplesReason = $"capped to the device maximum of {_c.MaxSampleCount}";
        }
        _requestedSamples = wantSamples <= 1 ? 1 : wantSamples;

        var wantAniso = _c.SupportsAnisotropy ? Math.Clamp(options.Anisotropy, 1f, _c.MaxAnisotropy) : 1f;
        if (Math.Abs(wantAniso - _samplerAnisotropy) > 0.01f && _sampler.Handle != 0)
        {
            // One sampler serves every texture, so this is a single object to rebuild rather
            // than a parameter to re-apply to each image as the GL backend must.
            CreateSampler(wantAniso);
        }

        var wantShadows = _c.SupportsRayQuery ? options.RayTracedShadows : 0f;
        if (wantShadows > 0f && _shadowStrength <= 0f) _shadowsJustEnabled = true;
        _shadowStrength = wantShadows;

        // Nothing to negotiate with the device: it is arithmetic in the fragment shader, so it
        // works wherever the backend does.
        FacadeDetail = options.BuildingFacades;

        _timingOn = options.GpuTiming && _c.TimestampPeriodNs > 0;
        if (!_timingOn) _lastGpuMs = null;

        var vram = FreeVideoMemoryMb;
        _report = new GpuFeatureReport(new[]
        {
            // 1x is what "off" means, so it has to read "off" on both sides. Reported as
            // "asked 1x, got off" it counts as a feature the device refused, which is what a
            // caller checking for refusals acts on.
            new GpuFeatureStatus("anisotropy",
                options.Anisotropy > 1f ? $"{options.Anisotropy:0.#}x" : "off",
                _samplerAnisotropy > 1f ? $"{_samplerAnisotropy:0.#}x" : "off",
                _c.SupportsAnisotropy ? "" : "the device does not support anisotropic filtering"),
            new GpuFeatureStatus("msaa",
                options.Multisampling > 1 ? $"{options.Multisampling}x" : "off",
                _requestedSamples > 1 ? $"{_requestedSamples}x" : "off",
                samplesReason),
            new GpuFeatureStatus("gpu timing", options.GpuTiming ? "on" : "off",
                _timingOn ? "on" : "off",
                options.GpuTiming && !_timingOn ? "this device has no timestamp support" : ""),
            new GpuFeatureStatus("ray shadows",
                options.RayTracedShadows > 0f ? $"{options.RayTracedShadows:0.##}" : "off",
                ShadowsActive ? $"{_shadowStrength:0.##}" : "off",
                options.RayTracedShadows > 0f && !_c.SupportsRayQuery
                    ? "this device has no VK_KHR_ray_query"
                    : options.RayTracedShadows > 0f && !ShadowsActive
                        ? "no occluders built yet" : ""),
            new GpuFeatureStatus("building facades",
                options.BuildingFacades > 0f ? $"{options.BuildingFacades:0.##}" : "off",
                FacadeDetail > 0f ? $"{FacadeDetail:0.##}" : "off", ""),
            new GpuFeatureStatus("vram sizing",
                options.SizeCachesFromVideoMemory ? "on" : "off",
                options.SizeCachesFromVideoMemory && vram is not null ? "on" : "off",
                options.SizeCachesFromVideoMemory && vram is null
                    ? "the device does not report a memory budget" : "",
                vram is not null ? $"{vram} MB free" : ""),
        });
    }

    /// <summary>
    /// Reads back the two timestamps written around the previous frame.
    ///
    /// Never waits: a result that is not ready is left for the next frame. The period is in
    /// nanoseconds per tick and varies by device, which is why it is queried rather than assumed.
    /// </summary>
    private void CollectTimestamp()
    {
        if (!_timingPending) return;
        _timingPending = false;
        var values = stackalloc ulong[2];
        var r = _vk.GetQueryPoolResults(_c.Device, _timestamps, 0, 2,
            (nuint)(2 * sizeof(ulong)), values, (ulong)sizeof(ulong),
            QueryResultFlags.Result64Bit);
        if (r == Result.Success && values[1] > values[0])
            _lastGpuMs = (values[1] - values[0]) * _c.TimestampPeriodNs / 1_000_000.0;
    }

    /// <summary>
    /// Copies the rendered image back into system memory, rows top-down and RGBA.
    ///
    /// Needed by the render checks, which have no window and compare frames pixel by pixel; the
    /// same path is what a frame recorder would write to a stream.
    /// </summary>
    public void Readback(Span<byte> rgba)
    {
        var w = _target.Width;
        var h = _target.Height;
        // Loudly, because the alternative is worse than a crash. Returning quietly leaves
        // whatever the caller's buffer already held, and a frame recorder would write the
        // previous frame again — a duplicated frame in a video, with nothing anywhere saying so.
        if (w == 0 || h == 0)
            throw new InvalidOperationException(
                $"nothing has been rendered yet: the target is {w}x{h}");
        if (rgba.Length < w * h * 4)
            throw new ArgumentException(
                $"buffer holds {rgba.Length} bytes; a {w}x{h} frame needs {w * h * 4}", nameof(rgba));

        // The frame has to have finished before its pixels can be read.
        var fence = _frameFence;
        _vk.WaitForFences(_c.Device, 1, &fence, true, ulong.MaxValue);

        var size = (ulong)(w * h * 4);
        var readback = _alloc.CreateBuffer(size, BufferUsageFlags.TransferDstBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        try
        {
            var cmd = BeginOneOff();
            Barrier(cmd, _target.Colour, ImageAspectFlags.ColorBit, 0, 1,
                ImageLayout.ShaderReadOnlyOptimal, ImageLayout.TransferSrcOptimal,
                AccessFlags.ShaderReadBit, AccessFlags.TransferReadBit,
                PipelineStageFlags.FragmentShaderBit, PipelineStageFlags.TransferBit);
            var region = new BufferImageCopy
            {
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageExtent = new Extent3D((uint)w, (uint)h, 1),
            };
            _vk.CmdCopyImageToBuffer(cmd, _target.Colour, ImageLayout.TransferSrcOptimal,
                readback.Handle, 1, &region);
            Barrier(cmd, _target.Colour, ImageAspectFlags.ColorBit, 0, 1,
                ImageLayout.TransferSrcOptimal, ImageLayout.ShaderReadOnlyOptimal,
                AccessFlags.TransferReadBit, AccessFlags.ShaderReadBit,
                PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit);
            EndOneOff(cmd);

            new Span<byte>((void*)readback.Mapped, (int)size).CopyTo(rgba);
        }
        finally { _alloc.Destroy(readback); }
    }

    private CommandBuffer BeginOneOff()
    {
        var ai = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _pool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1,
        };
        VulkanContext.Check(_vk.AllocateCommandBuffers(_c.Device, &ai, out var cmd), "alloc one-off");
        var bi = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.OneTimeSubmitBit,
        };
        _vk.BeginCommandBuffer(cmd, &bi);
        return cmd;
    }

    private void EndOneOff(CommandBuffer cmd)
    {
        _vk.EndCommandBuffer(cmd);
        var submit = new SubmitInfo
        {
            SType = StructureType.SubmitInfo,
            CommandBufferCount = 1,
            PCommandBuffers = &cmd,
        };
        // A fence of its own, because the frame fence belongs to the frame.
        var fci = new FenceCreateInfo { SType = StructureType.FenceCreateInfo };
        VulkanContext.Check(_vk.CreateFence(_c.Device, &fci, null, out var fence), "one-off fence");
        VulkanContext.Check(_vk.QueueSubmit(_c.Queue, 1, &submit, fence), "one-off submit");
        _vk.WaitForFences(_c.Device, 1, &fence, true, ulong.MaxValue);
        _vk.DestroyFence(_c.Device, fence, null);
        _vk.FreeCommandBuffers(_c.Device, _pool, 1, &cmd);
    }

    public void Dispose()
    {
        if (_c.Device.Handle == 0) return;
        // Before vkDeviceWaitIdle, not after: the worker can be submitting while this runs, and
        // waiting for a device that is still being given work is a race rather than a wait.
        StopUploadWorker();
        _vk.DeviceWaitIdle(_c.Device);

        foreach (var destroy in _retirePending) destroy();
        foreach (var destroy in _retireNow) destroy();
        _retirePending.Clear();
        _retireNow.Clear();

        ReleaseRayResources();
        foreach (var t in _textures.Values) DestroyTexture(t);
        DestroyTexture(_blankOverlay);
        foreach (var b in _buffers.Values) _alloc.Destroy(b);
        foreach (var m in _meshes.Values) { _alloc.Destroy(m.Vertices); _alloc.Destroy(m.Indices); }
        _textures.Clear(); _buffers.Clear(); _meshes.Clear();
        // After the loops above, not before: DestroyTexture hands an image back to the pool
        // rather than destroying it, so every one of them is sitting in there by now. Without
        // this the device teardown reports every pooled image as still alive.
        DrainImagePool();

        _alloc.Destroy(_gridBuffer);
        _alloc.Destroy(_indexBuffer);
        _alloc.Destroy(_flatHeights);
        _alloc.Destroy(_tileFrameUbo);
        _alloc.Destroy(_stylePaletteUbo);
        _alloc.Dispose();

        DestroyPipelines();
        if (_tileLayout.Handle != 0) _vk.DestroyPipelineLayout(_c.Device, _tileLayout, null);
        if (_sceneLayout.Handle != 0) _vk.DestroyPipelineLayout(_c.Device, _sceneLayout, null);
        if (_weatherLayout.Handle != 0) _vk.DestroyPipelineLayout(_c.Device, _weatherLayout, null);
        if (_skyLayout.Handle != 0) _vk.DestroyPipelineLayout(_c.Device, _skyLayout, null);
        if (_tileFrameLayout.Handle != 0) _vk.DestroyDescriptorSetLayout(_c.Device, _tileFrameLayout, null);
        if (_tileTextureLayout.Handle != 0) _vk.DestroyDescriptorSetLayout(_c.Device, _tileTextureLayout, null);
        if (_descriptorPool.Handle != 0) _vk.DestroyDescriptorPool(_c.Device, _descriptorPool, null);
        if (_sampler.Handle != 0) _vk.DestroySampler(_c.Device, _sampler, null);
        if (_timestamps.Handle != 0) _vk.DestroyQueryPool(_c.Device, _timestamps, null);
        if (_frameFence.Handle != 0) _vk.DestroyFence(_c.Device, _frameFence, null);
        if (_pool.Handle != 0) _vk.DestroyCommandPool(_c.Device, _pool, null);

        _target.Dispose();
        if (_ownsContext) _c.Dispose();
    }
}
