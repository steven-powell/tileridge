using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace MapGl.Vulkan;

/// <summary>A device-local buffer and the memory behind it.</summary>
public struct GpuBuffer
{
    public Buffer Handle;
    public DeviceMemory Memory;
    public ulong Size;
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
    private readonly List<GpuBuffer> _retired = new();
    private readonly Stack<GpuBuffer> _spare = new();

    public VulkanAllocator(VulkanContext c) => _c = c;

    public GpuBuffer CreateBuffer(ulong size, BufferUsageFlags usage, MemoryPropertyFlags props)
    {
        if (size == 0) size = 4;
        var bci = new BufferCreateInfo
        {
            SType = StructureType.BufferCreateInfo,
            Size = size,
            Usage = usage,
            SharingMode = SharingMode.Exclusive,
        };
        VulkanContext.Check(_c.Api.CreateBuffer(_c.Device, &bci, null, out var buffer), "vkCreateBuffer");
        _c.Api.GetBufferMemoryRequirements(_c.Device, buffer, out var req);
        var ai = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = req.Size,
            MemoryTypeIndex = _c.FindMemoryType(req.MemoryTypeBits, props),
        };
        VulkanContext.Check(_c.Api.AllocateMemory(_c.Device, &ai, null, out var memory), "vkAllocateMemory");
        VulkanContext.Check(_c.Api.BindBufferMemory(_c.Device, buffer, memory, 0), "vkBindBufferMemory");
        return new GpuBuffer { Handle = buffer, Memory = memory, Size = req.Size };
    }

    public void Destroy(in GpuBuffer b)
    {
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

        void* mapped;
        VulkanContext.Check(_c.Api.MapMemory(_c.Device, staging.Memory, 0, (ulong)bytes.Length, 0, &mapped), "vkMapMemory");
        bytes.CopyTo(new Span<byte>(mapped, bytes.Length));
        _c.Api.UnmapMemory(_c.Device, staging.Memory);

        _retired.Add(staging);
        return staging;
    }

    /// <summary>Called once the frame's fence has signalled: the copies have happened.</summary>
    public void RecycleStaging()
    {
        foreach (var b in _retired) _spare.Push(b);
        _retired.Clear();
        // Keep a handful; a frame that staged a hundred buffers should not hold them for ever.
        while (_spare.Count > 16) Destroy(_spare.Pop());
    }

    public void Dispose()
    {
        foreach (var b in _retired) Destroy(b);
        while (_spare.Count > 0) Destroy(_spare.Pop());
        _retired.Clear();
    }
}
