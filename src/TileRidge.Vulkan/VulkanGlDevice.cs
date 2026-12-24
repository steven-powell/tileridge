using System.Numerics;
using System.Runtime.InteropServices;
using TileRidge.Gl;
using TileRidge.Terrain;
using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace TileRidge.Vulkan;

/// <summary>
/// The Vulkan backend: a third implementation of <see cref="IGlDevice"/> beside the desktop GL
/// one and the browser's.
///
/// Built without a window on purpose. It draws into images it owns, so the same device serves
/// the offscreen render checks and an Avalonia control that presents the finished image through
/// the compositor — and would serve a frame-by-frame recorder with no display at all.
///
/// The engine interleaves uploads with draws: building meshes are created after the tiles have
/// been recorded. Copies cannot be recorded inside a rendering scope, so each frame records two
/// command buffers — everything that transfers, then everything that draws — and submits them in
/// that order.
/// </summary>
public sealed unsafe partial class VulkanGlDevice : IGlDevice
{
    private readonly VulkanContext _c;
    private readonly Vk _vk;
    private readonly VulkanAllocator _alloc;
    private readonly VulkanRenderTarget _target;
    private readonly bool _ownsContext;

    private CommandPool _pool;
    private CommandBuffer _setupCmd, _drawCmd;
    private Fence _frameFence;
    private QueryPool _timestamps;
    private bool _frameOpen, _setupStarted, _renderingOpen;
    private int _pixelWidth, _pixelHeight;

    private Sampler _sampler;
    private float _samplerAnisotropy = -1f;

    private GpuBuffer _gridBuffer, _indexBuffer, _flatHeights, _tileFrameUbo;
    private TileRidge.Terrain.TerrainGrid? _grid;
    private int _indexCount;
    private GpuTexture _blankOverlay;
    private DescriptorPool _descriptorPool;
    private DescriptorSet _tileFrameSet;

    private readonly Dictionary<uint, GpuTexture> _textures = new();
    private readonly Dictionary<uint, GpuBuffer> _buffers = new();
    private readonly Dictionary<uint, (GpuBuffer Vertices, GpuBuffer Indices, int IndexCount)> _meshes = new();
    private uint _nextHandle = 1;
    private GpuBuffer _stylePaletteUbo;

    /// <summary>
    /// Eight vec4 of palette, which is what std140 makes of eight rgb entries, then two more --
    /// where the eye is with the reflection strength, and the colour behind the map -- then the
    /// map lights: one vec4 holding how many there are, and three vec4 for each of four.
    ///
    /// All of it lives here rather than in the push block because that block is already at
    /// 128 bytes, the limit every Vulkan implementation guarantees. The tile pipeline shares
    /// this layout, which is what lets the ground read the same lights the buildings do.
    /// </summary>
    /// <inheritdoc/>
    public unsafe void SetLights(ReadOnlySpan<GpuLight> lights)
    {
        if (_stylePaletteUbo.Mapped == 0) return;
        var dst = (float*)_stylePaletteUbo.Mapped;
        var count = Math.Min(lights.Length, TileRidge.Rendering.LightShaders.Capacity);
        // Written even when it is zero: this is how the lights are switched off again.
        dst[LightCountFloat] = count;
        for (var i = 0; i < count; i++)
        {
            var l = lights[i];
            var at = LightsFloat + i * 12;
            dst[at + 0] = l.X;    dst[at + 1] = l.Y;    dst[at + 2] = l.Z;    dst[at + 3] = l.RangeUnits;
            dst[at + 4] = l.DirX; dst[at + 5] = l.DirY; dst[at + 6] = l.DirZ; dst[at + 7] = l.CosOuter;
            dst[at + 8] = l.R;    dst[at + 9] = l.G;    dst[at + 10] = l.B;   dst[at + 11] = l.CosInner;
        }
    }

    private const int SceneExtraVec4s = 24;

    /// <summary>Float index of the light count in that buffer: eight palette, eye, sky.</summary>
    private const int LightCountFloat = (8 + 1 + 1) * 4;

    /// <summary>Float index of the first light's first vec4.</summary>
    private const int LightsFloat = LightCountFloat + 4;

    /// <summary>Float index of the vec4 after the lights: the real sun, and its sky's haze.</summary>
    private const int SkySunFloat = LightsFloat + TileRidge.Rendering.LightShaders.Capacity * 12;
    private const ulong StylePaletteBytes = SceneExtraVec4s * 4 * sizeof(float);

    /// <summary>
    /// Writes the palette into its mapped buffer, as vec4 rather than packed rgb: a std140
    /// array pads every element to sixteen bytes, and a packed one would read every colour but
    /// the first from the wrong offset.
    /// </summary>
    public void SetStylePalette(ReadOnlySpan<float> rgb)
    {
        if (_stylePaletteUbo.Mapped == 0) return;
        var dst = new Span<float>((void*)_stylePaletteUbo.Mapped, 8 * 4);
        for (var i = 0; i < 8 && i * 3 + 2 < rgb.Length; i++)
        {
            dst[i * 4] = rgb[i * 3];
            dst[i * 4 + 1] = rgb[i * 3 + 1];
            dst[i * 4 + 2] = rgb[i * 3 + 2];
        }
    }

    // Destroyed only once the frame that might still be using them has finished.
    private readonly List<Action> _retireNow = new();
    private readonly List<Action> _retirePending = new();

    public GlCapabilities Capabilities { get; }
    public VulkanRenderTarget Target => _target;
    public VulkanContext Context => _c;

    public VulkanGlDevice(VulkanContext context, bool exportable, bool ownsContext = false)
    {
        _c = context;
        _vk = context.Api;
        _ownsContext = ownsContext;
        _alloc = new VulkanAllocator(context);
        _target = new VulkanRenderTarget(context, exportable);

        Capabilities = new GlCapabilities(
            Version: $"Vulkan 1.3 ({context.DeviceName})",
            Renderer: context.DeviceName,
            Vendor: "Vulkan",
            ShadingLanguageVersion: "SPIR-V 1.6",
            IsGles: false,
            MajorVersion: 1,
            MinorVersion: 3,
            MaxTextureSize: 16384,
            MaxAnisotropy: context.SupportsAnisotropy ? context.MaxAnisotropy : 1f)
        {
            MaxSamples = context.MaxSampleCount,
            DeviceClass = context.DeviceClass,
            SupportsRayQuery = context.SupportsRayQuery,
            // VK_EXT_memory_budget, where the driver offers it. Not a GL extension, so it has to
            // be stated rather than read out of the extension set.
            SupportsGpuMemoryInfo = context.HasMemoryBudget,
            // Timestamp queries, which every Vulkan device with a non-zero timestamp period has.
            // No GL version or extension names this, so it has to be stated.
            SupportsTimerQuery = context.TimestampPeriodNs > 0,
            // This backend's scene shader draws them; the other two have no such shader.
            SupportsBuildingFacades = true,
            Extensions = new HashSet<string>(StringComparer.Ordinal)
            {
                "VK_KHR_push_descriptor", "VK_KHR_dynamic_rendering",
                "VK_KHR_external_memory_win32", "VK_KHR_external_semaphore_win32",
            },
        };

        var pci = new CommandPoolCreateInfo
        {
            SType = StructureType.CommandPoolCreateInfo,
            QueueFamilyIndex = context.QueueFamily,
            Flags = CommandPoolCreateFlags.ResetCommandBufferBit,
        };
        VulkanContext.Check(_vk.CreateCommandPool(_c.Device, &pci, null, out _pool), "vkCreateCommandPool");

        var ai = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _pool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1,
        };
        VulkanContext.Check(_vk.AllocateCommandBuffers(_c.Device, &ai, out _setupCmd), "alloc setup cmd");
        VulkanContext.Check(_vk.AllocateCommandBuffers(_c.Device, &ai, out _drawCmd), "alloc draw cmd");

        // Signalled, so the first frame does not wait for work that never happened.
        var fci = new FenceCreateInfo { SType = StructureType.FenceCreateInfo, Flags = FenceCreateFlags.SignaledBit };
        VulkanContext.Check(_vk.CreateFence(_c.Device, &fci, null, out _frameFence), "vkCreateFence");
    }

    public int QueryDepthBits(int framebuffer) => VulkanContext.DepthBitsOf(_target.DepthFormat);

    // ---- resources -----------------------------------------------------------

    public void CreateResources(TerrainGrid grid)
    {
        _grid = grid;
        CreateLayouts();
        CreateSampler(_samplerAnisotropy > 0 ? _samplerAnisotropy : 8f);

        _gridBuffer = Upload(MemoryMarshal.AsBytes(grid.Vertices.AsSpan()), BufferUsageFlags.VertexBufferBit);
        // The grid's indices are 16-bit, as the GL backend uses.
        _indexBuffer = Upload(MemoryMarshal.AsBytes(grid.Indices.AsSpan()), BufferUsageFlags.IndexBufferBit);
        _indexCount = grid.Indices.Length;

        var zeros = new float[grid.VertexCount * TerrainGrid.Stride];
        _flatHeights = Upload(MemoryMarshal.AsBytes(zeros.AsSpan()), BufferUsageFlags.VertexBufferBit);

        // A tile with no overlay still samples one, so give it something harmless.
        var clear = new byte[4];
        _blankOverlay = CreateTextureInternal(1, 1, clear);

        _tileFrameUbo = _alloc.CreateBuffer(TileFrameBytes, BufferUsageFlags.UniformBufferBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        // Eight vec4: rgb per building style, with the first entry's w carrying whether to use
        // them at all. vec4 rather than vec3 because a std140 array pads each element to 16
        // bytes anyway, and a packed vec3 array would read every colour but the first wrong.
        _stylePaletteUbo = _alloc.CreateBuffer(StylePaletteBytes, BufferUsageFlags.UniformBufferBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);

        // Zeroed, or the tile pass reads whatever the allocation held and lights the ground from
        // nowhere. SetLights only writes the count when there are lights to write, by design:
        // a map with none should cost nothing a frame.
        unsafe
        {
            if (_stylePaletteUbo.Mapped != 0)
                new Span<float>((void*)_stylePaletteUbo.Mapped, (int)(StylePaletteBytes / sizeof(float))).Clear();
        }

        var poolSizes = stackalloc DescriptorPoolSize[2]
        {
            new() { Type = DescriptorType.UniformBuffer, DescriptorCount = 2 },
            new() { Type = DescriptorType.AccelerationStructureKhr, DescriptorCount = 1 },
        };
        var dpci = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = 1,
            PoolSizeCount = _c.SupportsRayQuery ? 2u : 1u,
            PPoolSizes = poolSizes,
        };
        VulkanContext.Check(_vk.CreateDescriptorPool(_c.Device, &dpci, null, out _descriptorPool), "descriptor pool");

        var layout = _tileFrameLayout;
        var dsai = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _descriptorPool,
            DescriptorSetCount = 1,
            PSetLayouts = &layout,
        };
        VulkanContext.Check(_vk.AllocateDescriptorSets(_c.Device, &dsai, out _tileFrameSet), "descriptor set");

        var bufferInfo = new DescriptorBufferInfo { Buffer = _tileFrameUbo.Handle, Offset = 0, Range = TileFrameBytes };
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _tileFrameSet,
            DstBinding = 0,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.UniformBuffer,
            PBufferInfo = &bufferInfo,
        };
        var paletteInfo = new DescriptorBufferInfo { Buffer = _stylePaletteUbo.Handle, Offset = 0, Range = StylePaletteBytes };
        var paletteWrite = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _tileFrameSet,
            DstBinding = 2,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.UniformBuffer,
            PBufferInfo = &paletteInfo,
        };
        var frameWrites = stackalloc WriteDescriptorSet[2] { write, paletteWrite };
        _vk.UpdateDescriptorSets(_c.Device, 2, frameWrites, 0, null);

        var qpci = new QueryPoolCreateInfo
        {
            SType = StructureType.QueryPoolCreateInfo,
            QueryType = QueryType.Timestamp,
            QueryCount = 2,
        };
        VulkanContext.Check(_vk.CreateQueryPool(_c.Device, &qpci, null, out _timestamps), "query pool");

        CreateRayResources(grid);
    }

    private void CreateSampler(float anisotropy)
    {
        if (_sampler.Handle != 0) { var old = _sampler; Retire(() => _vk.DestroySampler(_c.Device, old, null)); }
        var level = _c.SupportsAnisotropy ? Math.Clamp(anisotropy, 1f, _c.MaxAnisotropy) : 1f;
        var sci = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = Filter.Linear,
            MinFilter = Filter.Linear,
            MipmapMode = SamplerMipmapMode.Linear,
            // Clamp to edge, or the wrap seam shows as a bright line along every tile border.
            AddressModeU = SamplerAddressMode.ClampToEdge,
            AddressModeV = SamplerAddressMode.ClampToEdge,
            AddressModeW = SamplerAddressMode.ClampToEdge,
            AnisotropyEnable = level > 1f,
            MaxAnisotropy = level,
            MaxLod = Vk.LodClampNone,
            BorderColor = BorderColor.FloatTransparentBlack,
        };
        VulkanContext.Check(_vk.CreateSampler(_c.Device, &sci, null, out _sampler), "vkCreateSampler");
        _samplerAnisotropy = level;
    }

    /// <summary>A device-local buffer filled from a staging copy recorded into this frame.</summary>
    private GpuBuffer Upload(ReadOnlySpan<byte> bytes, BufferUsageFlags usage)
    {
        var buffer = _alloc.CreateBuffer((ulong)Math.Max(bytes.Length, 4),
            usage | BufferUsageFlags.TransferDstBit, MemoryPropertyFlags.DeviceLocalBit);
        if (bytes.Length > 0) WriteInto(buffer, bytes);
        return buffer;
    }

    /// <summary>Buffers already written into this frame, so a second write can be ordered after the first.</summary>
    private readonly HashSet<ulong> _writtenThisFrame = new();

    private void WriteInto(in GpuBuffer buffer, ReadOnlySpan<byte> bytes)
    {
        var staging = _alloc.Stage(bytes);
        var cmd = SetupCommands();

        // A buffer written twice in one frame — a traffic instance buffer refilled after the
        // movers step, say — gets two copies into it with nothing ordering them. Copies within
        // one command buffer are not ordered against each other, so the second can land first.
        //
        // Only on the repeat: a barrier before every copy would serialise the whole frame's
        // transfers for the sake of the handful that overlap.
        if (!_writtenThisFrame.Add(buffer.Handle.Handle))
        {
            var again = new MemoryBarrier
            {
                SType = StructureType.MemoryBarrier,
                SrcAccessMask = AccessFlags.TransferWriteBit,
                DstAccessMask = AccessFlags.TransferWriteBit,
            };
            _vk.CmdPipelineBarrier(cmd, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit,
                0, 1, &again, 0, null, 0, null);
        }

        var copy = new BufferCopy { Size = (ulong)bytes.Length };
        _vk.CmdCopyBuffer(cmd, staging.Handle, buffer.Handle, 1, &copy);
    }

    private void Retire(Action destroy) => _retireNow.Add(destroy);

    public uint CreateTexture(int width, int height, ReadOnlySpan<byte> rgba)
    {
        // Past the ceiling, this one goes inline. That costs this thread the time the worker
        // was there to save, which is the point: it paces the tiles arriving to the rate the
        // device can take them, instead of letting them pile up an image each.
        if (UseTransferQueue && TextureUploadsPending < MaxPendingUploads)
        {
            StartUploadWorker();
            return CreateTextureOnWorker(width, height, rgba);
        }
        var t = CreateTextureInternal(width, height, rgba);
        var handle = _nextHandle++;
        _textures[handle] = t;
        return handle;
    }

    public void DeleteTexture(uint handle)
    {
        // Deleted while the worker still has it. The image cannot be touched until its fence
        // signals, so it is marked instead and destroyed when the upload comes back.
        if (CancelPendingUpload(handle)) return;
        if (!_textures.Remove(handle, out var t)) return;
        Retire(() => DestroyTexture(t));
    }

    public uint CreateVertexBuffer(ReadOnlySpan<float> data)
    {
        var handle = _nextHandle++;
        _buffers[handle] = Upload(MemoryMarshal.AsBytes(data), BufferUsageFlags.VertexBufferBit);
        if (_c.SupportsRayQuery) _terrainHeights[handle] = data.ToArray();
        if (_shadowStrength > 0f) BuildTerrainBlas(handle, data);
        return handle;
    }

    public void UpdateVertexBuffer(uint handle, ReadOnlySpan<float> data)
    {
        if (!_buffers.TryGetValue(handle, out var b)) return;
        var bytes = MemoryMarshal.AsBytes(data);
        if ((ulong)bytes.Length > b.Size)
        {
            Retire(() => _alloc.Destroy(b));
            _buffers[handle] = Upload(bytes, BufferUsageFlags.VertexBufferBit);
        }
        else WriteInto(b, bytes);
        // The heights changed, so the occluder built from them is stale. Dropped even when
        // shadows are off, or switching them on later would resurrect the old shape.
        if (_c.SupportsRayQuery) _terrainHeights[handle] = data.ToArray();
        if (_shadowStrength > 0f) BuildTerrainBlas(handle, data);
        else ReleaseBlas(handle);
    }

    public void DeleteVertexBuffer(uint handle)
    {
        ReleaseBlas(handle);
        _terrainHeights.Remove(handle);
        _singleInstance.Remove(handle);
        if (!_buffers.Remove(handle, out var b)) return;
        Retire(() => _alloc.Destroy(b));
    }

    /// <summary>Extra usage a buffer needs to be readable by an acceleration structure build.</summary>
    private BufferUsageFlags RayInputUsage => _c.SupportsRayQuery
        ? BufferUsageFlags.ShaderDeviceAddressBit | BufferUsageFlags.AccelerationStructureBuildInputReadOnlyBitKhr
        : 0;

    public uint CreateMesh(ReadOnlySpan<float> positionsAndNormals, ReadOnlySpan<uint> indices)
    {
        var handle = _nextHandle++;
        _meshes[handle] = (
            Upload(MemoryMarshal.AsBytes(positionsAndNormals), BufferUsageFlags.VertexBufferBit | RayInputUsage),
            Upload(MemoryMarshal.AsBytes(indices), BufferUsageFlags.IndexBufferBit | RayInputUsage),
            indices.Length);
        // Kept so the mesh can become a ray-tracing occluder later: the drawn buffer interleaves
        // normals and cannot be read as positions, and the ground has to be folded into z.
        RememberMeshSource(handle, positionsAndNormals);
        return handle;
    }

    public void DeleteMesh(uint handle)
    {
        if (!_meshes.Remove(handle, out var m)) return;
        ForgetMesh(handle);
        Retire(() => { _alloc.Destroy(m.Vertices); _alloc.Destroy(m.Indices); });
    }

    public uint CreateInstanceBuffer(ReadOnlySpan<SceneInstance> instances)
    {
        var handle = _nextHandle++;
        _buffers[handle] = Upload(MemoryMarshal.AsBytes(instances), BufferUsageFlags.VertexBufferBit);
        // A building tile is one instance. Kept on the CPU so its position can go into a
        // top-level transform without reading back from the GPU.
        if (instances.Length == 1) _singleInstance[handle] = instances[0];
        return handle;
    }

    public void UpdateInstanceBuffer(uint handle, ReadOnlySpan<SceneInstance> instances)
    {
        if (!_buffers.TryGetValue(handle, out var b)) return;
        var bytes = MemoryMarshal.AsBytes(instances);
        if ((ulong)bytes.Length > b.Size)
        {
            Retire(() => _alloc.Destroy(b));
            _buffers[handle] = Upload(bytes, BufferUsageFlags.VertexBufferBit);
            return;
        }
        WriteInto(b, bytes);
    }

    public void DeleteInstanceBuffer(uint handle) => DeleteVertexBuffer(handle);

    public void Forget()
    {
        // The device is gone; drop every handle without touching it.
        _textures.Clear();
        _buffers.Clear();
        _meshes.Clear();
        _retireNow.Clear();
        _retirePending.Clear();
    }
}
