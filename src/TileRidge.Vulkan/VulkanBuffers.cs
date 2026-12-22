using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace TileRidge.Vulkan;

/// <summary>A device-local buffer and the memory behind it.</summary>
public struct GpuBuffer
{
    public Buffer Handle;
    public DeviceMemory Memory;
    public ulong Size;
    public BufferUsageFlags Usage;
    public MemoryPropertyFlags Properties;
    /// <summary>Host-visible memory stays mapped; mapping per write is a syscall each time.</summary>
    public nint Mapped;
}

/// <summary>
/// Buffers, images and the staging needed to get data into them.
///
/// Every upload goes through a host-visible staging buffer and a copy recorded into the frame's
/// setup command buffer, which is submitted before the drawing. Staging buffers are kept until
/// the frame's fence says the copy has happened, then reused — allocating one per upload and
/// freeing it immediately is the classic way to write a renderer that corrupts under load.
/// </summary>
public sealed unsafe class VulkanAllocator : IDisposable
{
    private readonly VulkanContext _c;
    /// <summary>
    /// Buffers handed back, kept for reuse rather than freed.
    ///
    /// Every vkAllocateMemory is slow and implementations cap how many may exist at once, so a
    /// renderer that allocates per tile is the classic way to make Vulkan slower than the OpenGL
    /// it replaced. The tile height buffers are all exactly the same size and churn constantly as
    /// the view moves, which is precisely the case a pool answers.
    /// </summary>
    private readonly Dictionary<(ulong Size, BufferUsageFlags Usage, MemoryPropertyFlags Props), Stack<GpuBuffer>> _pool = new();
    public long Allocations, Reuses;

    private readonly List<GpuBuffer> _staged = new();     // written, copy not yet submitted
    private readonly List<GpuBuffer> _inFlight = new();   // submitted, GPU may still be reading
    private readonly Stack<GpuBuffer> _spare = new();

    public VulkanAllocator(VulkanContext c) => _c = c;

    public GpuBuffer CreateBuffer(ulong size, BufferUsageFlags usage, MemoryPropertyFlags props)
    {
        if (size == 0) size = 4;
        // Rounded up, so buffers that differ by a few bytes still share a pool bucket.
        size = (size + 4095) & ~4095UL;

        var key = (size, usage, props);
        if (_pool.TryGetValue(key, out var spare) && spare.Count > 0)
        {
            Reuses++;
            return spare.Pop();
        }
        Allocations++;
        var bci = new BufferCreateInfo
        {
            SType = StructureType.BufferCreateInfo,
            Size = size,
            Usage = usage,
            SharingMode = SharingMode.Exclusive,
        };
        VulkanContext.Check(_c.Api.CreateBuffer(_c.Device, &bci, null, out var buffer), "vkCreateBuffer");
        _c.Api.GetBufferMemoryRequirements(_c.Device, buffer, out var req);

        // A buffer whose address is taken needs its memory allocated to allow that, not just the
        // buffer created to allow it. Validation names this precisely; without it the address
        // would be returned and be subtly wrong.
        var flags = new MemoryAllocateFlagsInfo
        {
            SType = StructureType.MemoryAllocateFlagsInfo,
            Flags = MemoryAllocateFlags.DeviceAddressBitKhr,
        };
        var wantsAddress = (usage & BufferUsageFlags.ShaderDeviceAddressBit) != 0;
        var ai = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            PNext = wantsAddress ? &flags : null,
            AllocationSize = req.Size,
            MemoryTypeIndex = _c.FindMemoryType(req.MemoryTypeBits, props),
        };
        VulkanContext.Check(_c.Api.AllocateMemory(_c.Device, &ai, null, out var memory), "vkAllocateMemory");
        VulkanContext.Check(_c.Api.BindBufferMemory(_c.Device, buffer, memory, 0), "vkBindBufferMemory");

        nint mapped = 0;
        if ((props & MemoryPropertyFlags.HostVisibleBit) != 0)
        {
            // Mapped once and left mapped: it is legal while the memory lives, and mapping on
            // every write is a syscall per upload.
            void* p;
            VulkanContext.Check(_c.Api.MapMemory(_c.Device, memory, 0, Vk.WholeSize, 0, &p), "vkMapMemory");
            mapped = (nint)p;
        }
        return new GpuBuffer
        {
            Handle = buffer, Memory = memory, Size = size,
            Usage = usage, Properties = props, Mapped = mapped,
        };
    }

    /// <summary>Returns a buffer to the pool rather than freeing it.</summary>
    public void Destroy(in GpuBuffer b)
    {
        if (b.Handle.Handle == 0) return;
        var key = (b.Size, b.Usage, b.Properties);
        if (!_pool.TryGetValue(key, out var spare)) _pool[key] = spare = new Stack<GpuBuffer>();
        // A bucket that grows without bound would be a leak rather than a pool.
        if (spare.Count < 64) { spare.Push(b); return; }
        Free(b);
    }

    private void Free(in GpuBuffer b)
    {
        if (b.Mapped != 0) _c.Api.UnmapMemory(_c.Device, b.Memory);
        if (b.Handle.Handle != 0) _c.Api.DestroyBuffer(_c.Device, b.Handle, null);
        if (b.Memory.Handle != 0) _c.Api.FreeMemory(_c.Device, b.Memory, null);
    }

    /// <summary>A host-visible buffer holding the bytes, to be copied from on the GPU.</summary>
    public GpuBuffer Stage(ReadOnlySpan<byte> bytes)
    {
        GpuBuffer staging = default;
        // Reuse one that is large enough rather than churning allocations every frame.
        if (_spare.Count > 0)
        {
            var candidates = new List<GpuBuffer>();
            while (_spare.Count > 0)
            {
                var s = _spare.Pop();
                if (staging.Handle.Handle == 0 && s.Size >= (ulong)bytes.Length) staging = s;
                else candidates.Add(s);
            }
            foreach (var s in candidates) _spare.Push(s);
        }
        if (staging.Handle.Handle == 0)
            staging = CreateBuffer((ulong)Math.Max(bytes.Length, 65536),
                BufferUsageFlags.TransferSrcBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);

        bytes.CopyTo(new Span<byte>((void*)staging.Mapped, bytes.Length));

        _staged.Add(staging);
        return staging;
    }

    /// <summary>
    /// Called when the copies recorded so far have been submitted.
    ///
    /// Until then a staging buffer must not be handed out again. CreateResources stages the grid
    /// mesh before any frame exists, so its copies sit unsubmitted in the setup buffer; recycling
    /// them at the first BeginFrame would let that frame's own uploads overwrite the grid before
    /// the copy of it had run.
    /// </summary>
    public void MarkSubmitted()
    {
        _inFlight.AddRange(_staged);
        _staged.Clear();
    }

    /// <summary>Called once the fence has signalled: the submitted copies have happened.</summary>
    public void RecycleStaging()
    {
        foreach (var b in _inFlight) _spare.Push(b);
        _inFlight.Clear();
        // Keep a handful; a frame that staged a hundred buffers should not hold them for ever.
        while (_spare.Count > 16) Free(_spare.Pop());
    }

    public void Dispose()
    {
        foreach (var b in _staged) Free(b);
        foreach (var b in _inFlight) Free(b);
        while (_spare.Count > 0) Free(_spare.Pop());
        foreach (var bucket in _pool.Values) while (bucket.Count > 0) Free(bucket.Pop());
        _pool.Clear();
        _staged.Clear();
        _inFlight.Clear();
    }
}
