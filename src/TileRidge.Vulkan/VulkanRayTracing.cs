using System.Numerics;
using TileRidge.Gl;
using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace TileRidge.Vulkan;

/// <summary>What one acceleration-structure build cost, for deciding whether to have them at all.</summary>
public readonly record struct AccelerationStructureCost(
    int Meshes, int Triangles, ulong StructureBytes, ulong ScratchBytes,
    double BuildMs, double LargestBuildMs, int LargestTriangles);

/// <summary>A bottom-level structure and everything that keeps it alive.</summary>
internal struct Blas
{
    public AccelerationStructureKHR Handle;
    public GpuBuffer Backing;
    public GpuBuffer Positions;     // the baked geometry it was built from
    public ulong Address;
    public bool Valid;
}

public sealed unsafe partial class VulkanGlDevice
{
    // ---- ray-traced shadows -------------------------------------------------
    //
    // Terrain and buildings become occluders by being given a bottom-level structure each, and a
    // single top-level structure is rebuilt every frame from the draws the frame actually made.
    // That last point matters: the top-level transforms are relative to the render origin, which
    // moves with the camera, so taking them from the frame's own draw records is what keeps the
    // shadows in the same space as the picture.

    private readonly Dictionary<uint, Blas> _terrainBlas = new();   // keyed by height buffer handle
    private GpuBuffer _asIndices;          // the grid's interior triangles, skirts left out
    private int _asIndexCount;
    private GpuBuffer _tlasBacking, _tlasScratch, _tlasInstances;
    private AccelerationStructureKHR _tlas;
    private int _tlasCapacity;
    private readonly List<AccelerationStructureInstanceKHR> _frameInstances = new();

    /// <summary>True when shadows are switched on and the device can trace them.</summary>
    public bool ShadowsActive => _c.SupportsRayQuery && _shadowStrength > 0f && _tlas.Handle != 0;

    private float _shadowStrength;
    private bool _shadowsJustEnabled;

    /// <summary>
    /// True when the last frame drew without occluder geometry it wanted, because the per-frame
    /// build cap stopped it.
    ///
    /// Interactive hosts do not need this: the cap exists so switching shadows on spreads a
    /// hundred structure builds over a few frames instead of stalling one, and the next frame
    /// picks up where this one left off. A recorder writing frames to a video does need it. It
    /// draws each frame once and keeps it, so a frame taken mid-backlog is kept forever with
    /// some of its shadows missing — and the number of frames that happens to depends on how
    /// fast the tiles arrived, which is how a render stops being reproducible.
    /// </summary>
    public bool OccluderBuildsPending { get; private set; }

    /// <summary>
    /// The heights each terrain tile was uploaded with, kept so an occluder can be built later.
    ///
    /// Shadows can be switched on long after the tiles arrived, and by then the heights exist
    /// only in GPU memory in a layout no acceleration structure can read. About 13 KB a tile,
    /// which against the hundreds of megabytes the textures already hold is not the thing to
    /// economise on.
    /// </summary>
    private readonly Dictionary<uint, float[]> _terrainHeights = new();

    /// <summary>Height above the surface a shadow ray starts, in metres.</summary>
    public const float ShadowRayOffsetMetres = 2.0f;

    /// <summary>
    /// How far along its own normal a building fragment's shadow ray starts, in metres.
    ///
    /// Smaller than the terrain's, and along the normal rather than straight up, because on a
    /// wall it is a sideways step into the street: too large and a tower stops shadowing the
    /// building it is standing against, which in a dense city is most of them.
    /// </summary>
    public const float SceneShadowOffsetMetres = 0.5f;

    /// <summary>True when this frame is being drawn with the ray-traced pipeline.</summary>
    internal bool ShadowsThisFrame;

    /// <summary>
    /// Vertical scale of the tiles in this frame, used to lift the ray start off the ground.
    ///
    /// Taken from the draw list rather than a uniform because the offset has to be in the same
    /// units as the geometry, and that scale carries both the Mercator stretch and the
    /// exaggeration.
    /// </summary>
    private static float TileUnitsPerMetre(ReadOnlySpan<TileDrawRecord> tiles)
    {
        foreach (ref readonly var t in tiles)
            if (t.UnitsPerMetre > 0) return t.UnitsPerMetre;
        return 1f;
    }

    /// <summary>
    /// Builds the index buffer the occluder geometry uses: the grid's interior quads only.
    ///
    /// The skirt ring is a wall hanging below each tile edge, there to hide the crack between
    /// tiles drawn at different levels. Left in, every tile edge would cast a wall's shadow
    /// across its neighbour — the same seam this renderer has twice been bitten by, in a new
    /// place.
    /// </summary>
    private void CreateRayResources(TileRidge.Terrain.TerrainGrid grid)
    {
        if (!_c.SupportsRayQuery) return;

        var span = grid.Span;
        var indices = new List<uint>((span - 3) * (span - 3) * 6);
        for (int j = 1; j < span - 2; j++)
            for (int i = 1; i < span - 2; i++)
            {
                uint a = (uint)(j * span + i);
                uint b = (uint)(j * span + i + 1);
                uint c = (uint)((j + 1) * span + i + 1);
                uint d = (uint)((j + 1) * span + i);
                indices.Add(a); indices.Add(b); indices.Add(c);
                indices.Add(a); indices.Add(c); indices.Add(d);
            }
        _asIndexCount = indices.Count;
        _asIndices = Upload(System.Runtime.InteropServices.MemoryMarshal.AsBytes<uint>(
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(indices)),
            BufferUsageFlags.IndexBufferBit | RayInputUsage);
    }

    /// <summary>
    /// How many occluders may be built in one frame when shadows are switched on.
    ///
    /// Everything resident at that moment needs one, and building a hundred at once stalled the
    /// frame for 107 ms — visible as a lurch the first time the slider moves. Spread over a few
    /// frames the shadows fill in over a fraction of a second instead.
    /// </summary>
    public int MaxOccluderBuildsPerFrame { get; set; } = 8;

    /// <summary>Builds occluders for tiles that were already resident when shadows were turned on.</summary>
    private void BuildPendingOccluders()
    {
        if (!_c.SupportsRayQuery || _shadowStrength <= 0f) { _shadowsJustEnabled = false; return; }
        if (!_shadowsJustEnabled) return;

        var built = 0;
        var remaining = false;
        foreach (var (handle, heights) in _terrainHeights)
        {
            if (_terrainBlas.ContainsKey(handle)) continue;
            if (built >= MaxOccluderBuildsPerFrame) { remaining = true; break; }
            BuildTerrainBlas(handle, heights);
            built++;
        }
        _shadowsJustEnabled = remaining;
        // On-demand hosts draw nothing unless asked, so the rest would never be built.
        if (remaining) { _needsRedraw = true; OccluderBuildsPending = true; }
    }

    // ---- buildings as occluders ----------------------------------------------
    //
    // Terrain geometry is (u, v, metres) and everything that places it is linear, so one
    // structure serves every exaggeration. A building cannot do that: each vertex carries the
    // ground height under it, and the exaggeration multiplies that but not the building's own
    // height, which is not an affine function of the vertex alone. So the ground is folded into
    // the geometry at build time and the structure is rebuilt when the exaggeration moves.

    /// <summary>Positions and ground heights kept for rebaking, four floats a vertex.</summary>
    private readonly Dictionary<uint, (float[] PosAndGround, int Vertices)> _meshSource = new();
    private readonly Dictionary<uint, Blas> _meshBlas = new();
    private readonly Dictionary<uint, float> _meshBlasRatio = new();
    /// <summary>The single instance of a one-instance buffer, which is what a building tile is.</summary>
    private readonly Dictionary<uint, SceneInstance> _singleInstance = new();

    /// <summary>Keeps what a mesh's occluder would need, if this device can trace at all.</summary>
    private void RememberMeshSource(uint handle, ReadOnlySpan<float> positionsAndNormals)
    {
        if (!_c.SupportsRayQuery) return;      // nothing would ever read it
        // The scene vertex layout, taken from where it is defined rather than repeated: this
        // bake reads positions out of the drawn vertices, so a stride that drifts from the real
        // one silently builds an acceleration structure from the wrong floats.
        var Stride = TileRidge.Scene.MeshBuilder.Stride;
        var vertices = positionsAndNormals.Length / Stride;
        if (vertices == 0) return;
        var kept = new float[vertices * 4];
        for (var i = 0; i < vertices; i++)
        {
            kept[i * 4 + 0] = positionsAndNormals[i * Stride + 0];
            kept[i * 4 + 1] = positionsAndNormals[i * Stride + 1];
            kept[i * 4 + 2] = positionsAndNormals[i * Stride + 2];
            kept[i * 4 + 3] = positionsAndNormals[i * Stride + 6];
        }
        _meshSource[handle] = (kept, vertices);
    }

    private void ForgetMesh(uint handle)
    {
        _meshSource.Remove(handle);
        _meshBlasRatio.Remove(handle);
        ReleaseMeshBlas(handle);
    }

    private void ReleaseMeshBlas(uint handle)
    {
        if (!_meshBlas.Remove(handle, out var old)) return;
        var accel = _c.AccelerationStructure;
        var h = old.Handle;
        var backing = old.Backing;
        var positions = old.Positions;
        Retire(() =>
        {
            if (h.Handle != 0) accel?.DestroyAccelerationStructure(_c.Device, h, null);
            _alloc.Destroy(backing);
            _alloc.Destroy(positions);
        });
    }

    /// <summary>
    /// Builds a mesh's occluder with the ground folded into z.
    ///
    /// <paramref name="groundRatio"/> is how much taller the ground is than the model, which is
    /// the exaggeration. Stored alongside, so a move on that slider rebuilds rather than leaving
    /// shadows standing where the ground used to be.
    /// </summary>
    private void BuildMeshBlas(uint handle, float groundRatio)
    {
        if (!_c.SupportsRayQuery) return;
        if (!_meshSource.TryGetValue(handle, out var src)) return;
        if (!_meshes.TryGetValue(handle, out var mesh) || mesh.IndexCount == 0) return;

        var positions = new float[src.Vertices * 3];
        for (var i = 0; i < src.Vertices; i++)
        {
            positions[i * 3 + 0] = src.PosAndGround[i * 4 + 0];
            positions[i * 3 + 1] = src.PosAndGround[i * 4 + 1];
            positions[i * 3 + 2] = src.PosAndGround[i * 4 + 2] + src.PosAndGround[i * 4 + 3] * groundRatio;
        }

        ReleaseMeshBlas(handle);
        var buffer = Upload(System.Runtime.InteropServices.MemoryMarshal.AsBytes<float>(positions),
            BufferUsageFlags.VertexBufferBit | RayInputUsage);
        var blas = BuildBlas(buffer, (uint)src.Vertices, mesh.Indices, mesh.IndexCount, 3 * sizeof(float));
        blas.Positions = buffer;
        _meshBlas[handle] = blas;
        _meshBlasRatio[handle] = groundRatio;
    }

    /// <summary>
    /// Remembers a building tile as an occluder for this frame, building its structure if it has
    /// none or if the exaggeration has moved since it was built.
    ///
    /// Only single-instance draws: a building tile is one instance, while traffic is hundreds
    /// whose positions live only on the GPU and which move every frame anyway.
    /// </summary>
    private void CollectBuildingOccluder(in SceneDrawRecord d, in SceneFrameUniforms frame)
    {
        if (!_c.SupportsRayQuery || _shadowStrength <= 0f) return;
        if (frame.BaseShadeMetres <= 0f) return;        // markers and traffic are not buildings
        if (d.InstanceCount != 1) return;
        if (frame.UnitsPerMetre <= 0f) return;
        if (!_singleInstance.TryGetValue(d.InstanceBuffer, out var inst)) return;

        var ratio = frame.GroundUnitsPerMetre / frame.UnitsPerMetre;
        if (!_meshBlas.TryGetValue(d.Mesh, out var blas)
            || !blas.Valid
            || !_meshBlasRatio.TryGetValue(d.Mesh, out var builtAt)
            || Math.Abs(builtAt - ratio) > 1e-4f)
        {
            if (_buildingBuildsThisFrame >= MaxOccluderBuildsPerFrame)
            {
                _needsRedraw = true;
                OccluderBuildsPending = true;
                return;
            }
            BuildMeshBlas(d.Mesh, ratio);
            _buildingBuildsThisFrame++;
            if (!_meshBlas.TryGetValue(d.Mesh, out blas) || !blas.Valid) return;
        }

        var s = frame.UnitsPerMetre;
        var g = frame.GroundUnitsPerMetre;
        var transform = new TransformMatrixKHR();
        // Row-major 3x4. The geometry already carries the ground, so this is a uniform scale by
        // units-per-metre plus the tile's own offset; the instance's own z is a ground height
        // and takes the ground scale.
        transform.Matrix[0] = s; transform.Matrix[1] = 0; transform.Matrix[2]  = 0; transform.Matrix[3]  = frame.AnchorX + inst.EastMetres * s;
        transform.Matrix[4] = 0; transform.Matrix[5] = s; transform.Matrix[6]  = 0; transform.Matrix[7]  = frame.AnchorY + inst.NorthMetres * s;
        transform.Matrix[8] = 0; transform.Matrix[9] = 0; transform.Matrix[10] = s; transform.Matrix[11] = inst.UpMetres * g;

        _frameInstances.Add(new AccelerationStructureInstanceKHR
        {
            Transform = transform,
            InstanceCustomIndex = 0,
            Mask = 0xFF,
            Flags = GeometryInstanceFlagsKHR.TriangleFacingCullDisableBitKhr,
            AccelerationStructureReference = blas.Address,
        });
    }

    private int _buildingBuildsThisFrame;

    /// <summary>How many occluders went into the last top-level structure.</summary>
    public int OccluderCount { get; private set; }

    /// <summary>
    /// Bytes of mesh geometry kept on the CPU so buildings can become occluders.
    ///
    /// Worth reporting because it is paid on any card that can trace, whether or not shadows
    /// are ever switched on: the meshes arrive long before the slider is touched, and the drawn
    /// buffer interleaves normals and cannot be read as positions.
    /// </summary>
    public long OccluderSourceBytes
    {
        get
        {
            long n = 0;
            foreach (var (_, src) in _meshSource) n += src.PosAndGround.Length * sizeof(float);
            return n;
        }
    }

    /// <summary>
    /// Bakes a terrain tile's occluder geometry and builds its structure.
    ///
    /// The drawn mesh takes its horizontal position from the shared grid and its height from a
    /// per-tile buffer, which no acceleration structure can read as one stream, so the two are
    /// interleaved into (u, v, metres) here. Everything that turns that into world space — the
    /// tile's extent, the vertical scale, the exaggeration — is linear, so it goes into the
    /// top-level instance transform rather than into the geometry, and the structure survives
    /// the exaggeration slider untouched.
    /// </summary>
    private void BuildTerrainBlas(uint heightHandle, ReadOnlySpan<float> heights)
    {
        if (!_c.SupportsRayQuery || _grid is null || _asIndexCount == 0) return;

        var span = _grid.Span;
        var count = span * span;
        var stride = TileRidge.Terrain.TerrainGrid.Stride;
        if (heights.Length < count * stride) return;

        var positions = new float[count * 3];
        for (int k = 0; k < count; k++)
        {
            positions[k * 3 + 0] = _grid.Vertices[k * 3 + 0];       // u
            positions[k * 3 + 1] = _grid.Vertices[k * 3 + 1];       // v
            positions[k * 3 + 2] = heights[k * stride];             // metres
        }

        ReleaseBlas(heightHandle);
        var buffer = Upload(System.Runtime.InteropServices.MemoryMarshal.AsBytes<float>(positions),
            BufferUsageFlags.VertexBufferBit | RayInputUsage);
        var blas = BuildBlas(buffer, (uint)count, _asIndices, _asIndexCount, 3 * sizeof(float));
        blas.Positions = buffer;
        _terrainBlas[heightHandle] = blas;
    }

    private void ReleaseBlas(uint heightHandle)
    {
        if (!_terrainBlas.Remove(heightHandle, out var old)) return;
        var accel = _c.AccelerationStructure;
        var handle = old.Handle;
        var backing = old.Backing;
        var positions = old.Positions;
        Retire(() =>
        {
            if (handle.Handle != 0) accel?.DestroyAccelerationStructure(_c.Device, handle, null);
            _alloc.Destroy(backing);
            _alloc.Destroy(positions);
        });
    }

    /// <summary>Builds one bottom-level structure over an indexed triangle list.</summary>
    private Blas BuildBlas(in GpuBuffer positions, uint vertexCount, in GpuBuffer indices, int indexCount, uint vertexStride)
    {
        var accel = _c.AccelerationStructure!;
        var geometry = new AccelerationStructureGeometryKHR
        {
            SType = StructureType.AccelerationStructureGeometryKhr,
            GeometryType = GeometryTypeKHR.TrianglesKhr,
            Flags = GeometryFlagsKHR.OpaqueBitKhr,
            Geometry = new AccelerationStructureGeometryDataKHR
            {
                Triangles = new AccelerationStructureGeometryTrianglesDataKHR
                {
                    SType = StructureType.AccelerationStructureGeometryTrianglesDataKhr,
                    VertexFormat = Format.R32G32B32Sfloat,
                    VertexData = new DeviceOrHostAddressConstKHR { DeviceAddress = AddressOf(positions.Handle) },
                    VertexStride = vertexStride,
                    MaxVertex = vertexCount - 1,
                    IndexType = IndexType.Uint32,
                    IndexData = new DeviceOrHostAddressConstKHR { DeviceAddress = AddressOf(indices.Handle) },
                },
            },
        };
        var info = new AccelerationStructureBuildGeometryInfoKHR
        {
            SType = StructureType.AccelerationStructureBuildGeometryInfoKhr,
            Type = AccelerationStructureTypeKHR.BottomLevelKhr,
            // Built once and traced against for the life of the tile, so trace speed wins.
            Flags = BuildAccelerationStructureFlagsKHR.PreferFastTraceBitKhr,
            Mode = BuildAccelerationStructureModeKHR.BuildKhr,
            GeometryCount = 1,
            PGeometries = &geometry,
        };
        uint primitives = (uint)(indexCount / 3);
        var sizes = new AccelerationStructureBuildSizesInfoKHR { SType = StructureType.AccelerationStructureBuildSizesInfoKhr };
        accel.GetAccelerationStructureBuildSizes(_c.Device, AccelerationStructureBuildTypeKHR.DeviceKhr,
            &info, &primitives, &sizes);

        var backing = _alloc.CreateBuffer(sizes.AccelerationStructureSize,
            BufferUsageFlags.AccelerationStructureStorageBitKhr | BufferUsageFlags.ShaderDeviceAddressBit,
            MemoryPropertyFlags.DeviceLocalBit);
        var scratch = _alloc.CreateBuffer(sizes.BuildScratchSize,
            BufferUsageFlags.StorageBufferBit | BufferUsageFlags.ShaderDeviceAddressBit,
            MemoryPropertyFlags.DeviceLocalBit);

        var create = new AccelerationStructureCreateInfoKHR
        {
            SType = StructureType.AccelerationStructureCreateInfoKhr,
            Buffer = backing.Handle,
            Size = sizes.AccelerationStructureSize,
            Type = AccelerationStructureTypeKHR.BottomLevelKhr,
        };
        VulkanContext.Check(accel.CreateAccelerationStructure(_c.Device, &create, null, out var handle),
            "vkCreateAccelerationStructureKHR");

        info.DstAccelerationStructure = handle;
        info.ScratchData = new DeviceOrHostAddressKHR { DeviceAddress = AddressOf(scratch.Handle) };
        var range = new AccelerationStructureBuildRangeInfoKHR { PrimitiveCount = primitives };
        var ranges = &range;

        // Into the frame's setup buffer, which runs before any drawing in the same submission.
        var cmd = SetupCommands();
        GeometryReadyBarrier(cmd);
        accel.CmdBuildAccelerationStructures(cmd, 1, &info, &ranges);
        BuildBarrier(cmd);
        // The scratch is only read during the build, which this frame's submit covers.
        Retire(() => _alloc.Destroy(scratch));

        var addressInfo = new AccelerationStructureDeviceAddressInfoKHR
        {
            SType = StructureType.AccelerationStructureDeviceAddressInfoKhr,
            AccelerationStructure = handle,
        };
        return new Blas
        {
            Handle = handle,
            Backing = backing,
            Address = accel.GetAccelerationStructureDeviceAddress(_c.Device, &addressInfo),
            Valid = true,
        };
    }

    /// <summary>
    /// Remembers a tile as an occluder for this frame.
    ///
    /// The transform carries everything the vertex shader would have applied: the tile's extent
    /// relative to the render origin, the vertical scale, and the reference plane. Because that
    /// is all linear, the geometry itself never has to be rebuilt when the exaggeration slider
    /// moves — only this matrix changes.
    /// </summary>
    private void CollectTerrainOccluder(in TileDrawRecord t)
    {
        if (!_c.SupportsRayQuery || _shadowStrength <= 0f) return;
        if (t.HeightBuffer == 0 || !_terrainBlas.TryGetValue(t.HeightBuffer, out var blas) || !blas.Valid) return;
        // Exaggeration at zero flattens the ground; the transform would be singular and the tile
        // casts nothing anyway.
        if (t.UnitsPerMetre <= 0f || t.RectW <= 0f || t.RectH <= 0f) return;

        var transform = new TransformMatrixKHR();
        // Row-major 3x4: x = RectX + u*RectW, y = RectY + v*RectH, z = (Base + metres) * scale.
        transform.Matrix[0] = t.RectW;  transform.Matrix[1] = 0;       transform.Matrix[2] = 0;                 transform.Matrix[3] = t.RectX;
        transform.Matrix[4] = 0;        transform.Matrix[5] = t.RectH; transform.Matrix[6] = 0;                 transform.Matrix[7] = t.RectY;
        transform.Matrix[8] = 0;        transform.Matrix[9] = 0;       transform.Matrix[10] = t.UnitsPerMetre;  transform.Matrix[11] = t.BaseHeightMetres * t.UnitsPerMetre;

        _frameInstances.Add(new AccelerationStructureInstanceKHR
        {
            Transform = transform,
            InstanceCustomIndex = 0,
            Mask = 0xFF,
            Flags = GeometryInstanceFlagsKHR.TriangleFacingCullDisableBitKhr,
            AccelerationStructureReference = blas.Address,
        });
    }

    /// <summary>
    /// Rebuilds the top-level structure from this frame's occluders.
    ///
    /// Recorded into the setup command buffer, which is submitted ahead of the drawing in the
    /// same frame, so the structure the fragment shader traces against is the one built from the
    /// very draws it is shading. The handle itself never changes while the capacity holds, which
    /// is what lets the descriptor be bound before any of this is known.
    /// </summary>
    private void BuildTlas()
    {
        OccluderCount = _frameInstances.Count;
        if (!_c.SupportsRayQuery || _c.AccelerationStructure is null) return;
        var accel = _c.AccelerationStructure;
        // Built even with nothing in it. Returning early left whatever was built last frame in
        // place, and the shader went on tracing against ground that is no longer being drawn —
        // visible as shadows persisting after terrain is switched off.
        var count = Math.Min(_frameInstances.Count, _tlasCapacity);
        if (_tlas.Handle == 0) return;

        if (count > 0)
        {
            var dst = new Span<AccelerationStructureInstanceKHR>((void*)_tlasInstances.Mapped, count);
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_frameInstances)[..count].CopyTo(dst);
        }
        // More occluders than the structure can hold: the rest wait for the next frame, which
        // grows it. Growing here would destroy a structure the frame's draws have already bound.
        if (_frameInstances.Count > _tlasCapacity) _needsRedraw = true;

        var geometry = new AccelerationStructureGeometryKHR
        {
            SType = StructureType.AccelerationStructureGeometryKhr,
            GeometryType = GeometryTypeKHR.InstancesKhr,
            Flags = GeometryFlagsKHR.OpaqueBitKhr,
            Geometry = new AccelerationStructureGeometryDataKHR
            {
                Instances = new AccelerationStructureGeometryInstancesDataKHR
                {
                    SType = StructureType.AccelerationStructureGeometryInstancesDataKhr,
                    ArrayOfPointers = false,
                    Data = new DeviceOrHostAddressConstKHR { DeviceAddress = AddressOf(_tlasInstances.Handle) },
                },
            },
        };
        var info = new AccelerationStructureBuildGeometryInfoKHR
        {
            SType = StructureType.AccelerationStructureBuildGeometryInfoKhr,
            Type = AccelerationStructureTypeKHR.TopLevelKhr,
            // Rebuilt every frame, so building quickly is worth more than tracing quickly.
            Flags = BuildAccelerationStructureFlagsKHR.PreferFastBuildBitKhr,
            Mode = BuildAccelerationStructureModeKHR.BuildKhr,
            GeometryCount = 1,
            PGeometries = &geometry,
            DstAccelerationStructure = _tlas,
            ScratchData = new DeviceOrHostAddressKHR { DeviceAddress = AddressOf(_tlasScratch.Handle) },
        };
        var range = new AccelerationStructureBuildRangeInfoKHR { PrimitiveCount = (uint)count };
        var ranges = &range;

        var cmd = SetupCommands();
        // The instance descriptions were written through a mapped pointer on the host this
        // frame; the build reads them on the device.
        GeometryReadyBarrier(cmd);
        accel.CmdBuildAccelerationStructures(cmd, 1, &info, &ranges);
        BuildBarrier(cmd);
    }

    /// <summary>
    /// Bytes in the tile pass's per-frame block.
    ///
    /// Taken from the struct rather than written out, because the two have to agree and nothing
    /// would say so if they stopped: the block is written straight through a mapped pointer, so
    /// a struct that outgrew this figure would write past the buffer and the shader would read
    /// the new field from outside the descriptor's range. That is not a crash — it is a field
    /// that silently reads as nothing, which cost an afternoon once.
    /// </summary>
    internal static readonly ulong TileFrameBytes =
        (ulong)System.Runtime.CompilerServices.Unsafe.SizeOf<TileFrameBlock>();

    /// <summary>
    /// Points the descriptor at the structure, which has to be done again whenever the structure
    /// is recreated — the set is allocated once and outlives it.
    /// </summary>
    private void WriteTlasDescriptor()
    {
        if (!_c.SupportsRayQuery || _tlas.Handle == 0 || _tileFrameSet.Handle == 0) return;
        var tlas = _tlas;
        var asInfo = new WriteDescriptorSetAccelerationStructureKHR
        {
            SType = StructureType.WriteDescriptorSetAccelerationStructureKhr,
            AccelerationStructureCount = 1,
            PAccelerationStructures = &tlas,
        };
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            PNext = &asInfo,
            DstSet = _tileFrameSet,
            DstBinding = 1,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.AccelerationStructureKhr,
        };
        _vk.UpdateDescriptorSets(_c.Device, 1, &write, 0, null);
    }

    /// <summary>
    /// Decides whether this frame draws with shadows, before anything is recorded.
    ///
    /// The structure's contents are built later, in the setup buffer, but the handle has to exist
    /// now because the descriptor is bound with the first draw. On the very first frame with
    /// shadows on there is no handle yet, so that frame draws without them.
    /// </summary>
    private void PrepareShadows()
    {
        _buildingBuildsThisFrame = 0;
        OccluderBuildsPending = false;
        BuildPendingOccluders();
        if (_shadowStrength <= 0f) return;
        // Not "and there is at least one terrain occluder", which is what this used to say.
        // Terrain was simply the first kind of occluder there was; buildings cast perfectly well
        // without it, and with the ground flat they cast onto the ground plane the tile pipeline
        // draws. As it stood, --no-terrain reported shadows as off with the reason "no occluders
        // built yet" — true, in that none ever would be, and unhelpful about why.
        // The capacity below has a floor of 64, so an empty frame costs nothing extra.
        var before = ShadowsActive;
        EnsureTlasCapacity(_terrainBlas.Count);
        ShadowsThisFrame = _tlas.Handle != 0 && _tilePipelineRt.Handle != 0;
        // The report is otherwise only rebuilt when a setting changes, so it would go on saying
        // "no occluders built yet" long after they were.
        if (ShadowsActive != before) RefreshReport();
    }

    private void EnsureTlasCapacity(int count)
    {
        if (_tlas.Handle != 0 && _tlasCapacity >= count) return;
        var accel = _c.AccelerationStructure!;

        // Grown in steps, so a view that drifts by one tile does not rebuild the structure.
        var capacity = Math.Max(64, (int)BitOperations.RoundUpToPowerOf2((uint)count));
        ReleaseTlas();

        var geometry = new AccelerationStructureGeometryKHR
        {
            SType = StructureType.AccelerationStructureGeometryKhr,
            GeometryType = GeometryTypeKHR.InstancesKhr,
            Geometry = new AccelerationStructureGeometryDataKHR
            {
                Instances = new AccelerationStructureGeometryInstancesDataKHR
                {
                    SType = StructureType.AccelerationStructureGeometryInstancesDataKhr,
                },
            },
        };
        var info = new AccelerationStructureBuildGeometryInfoKHR
        {
            SType = StructureType.AccelerationStructureBuildGeometryInfoKhr,
            Type = AccelerationStructureTypeKHR.TopLevelKhr,
            Flags = BuildAccelerationStructureFlagsKHR.PreferFastBuildBitKhr,
            Mode = BuildAccelerationStructureModeKHR.BuildKhr,
            GeometryCount = 1,
            PGeometries = &geometry,
        };
        uint max = (uint)capacity;
        var sizes = new AccelerationStructureBuildSizesInfoKHR { SType = StructureType.AccelerationStructureBuildSizesInfoKhr };
        accel.GetAccelerationStructureBuildSizes(_c.Device, AccelerationStructureBuildTypeKHR.DeviceKhr,
            &info, &max, &sizes);

        _tlasBacking = _alloc.CreateBuffer(sizes.AccelerationStructureSize,
            BufferUsageFlags.AccelerationStructureStorageBitKhr | BufferUsageFlags.ShaderDeviceAddressBit,
            MemoryPropertyFlags.DeviceLocalBit);
        _tlasScratch = _alloc.CreateBuffer(sizes.BuildScratchSize,
            BufferUsageFlags.StorageBufferBit | BufferUsageFlags.ShaderDeviceAddressBit,
            MemoryPropertyFlags.DeviceLocalBit);
        _tlasInstances = _alloc.CreateBuffer(
            (ulong)(capacity * sizeof(AccelerationStructureInstanceKHR)),
            BufferUsageFlags.ShaderDeviceAddressBit | BufferUsageFlags.AccelerationStructureBuildInputReadOnlyBitKhr,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);

        var create = new AccelerationStructureCreateInfoKHR
        {
            SType = StructureType.AccelerationStructureCreateInfoKhr,
            Buffer = _tlasBacking.Handle,
            Size = sizes.AccelerationStructureSize,
            Type = AccelerationStructureTypeKHR.TopLevelKhr,
        };
        VulkanContext.Check(accel.CreateAccelerationStructure(_c.Device, &create, null, out _tlas),
            "vkCreateAccelerationStructureKHR (top level)");
        _tlasCapacity = capacity;
        WriteTlasDescriptor();
    }

    private void ReleaseTlas()
    {
        if (_tlas.Handle != 0)
        {
            _c.AccelerationStructure?.DestroyAccelerationStructure(_c.Device, _tlas, null);
            _tlas = default;
        }
        _alloc.Destroy(_tlasBacking); _tlasBacking = default;
        _alloc.Destroy(_tlasScratch); _tlasScratch = default;
        _alloc.Destroy(_tlasInstances); _tlasInstances = default;
        _tlasCapacity = 0;
    }

    private void ReleaseRayResources()
    {
        foreach (var key in _terrainBlas.Keys.ToArray()) ReleaseBlas(key);
        ReleaseTlas();
        _alloc.Destroy(_asIndices); _asIndices = default;
        _asIndexCount = 0;
    }

    /// <summary>One build must finish before the next reads its scratch, or the top level reads it.</summary>
    /// <summary>
    /// Makes the geometry a build is about to read visible to it.
    ///
    /// The vertex positions and the instance descriptions are written by vkCmdCopyBuffer into
    /// the same command buffer the build goes into, and a build reads them as device memory
    /// rather than as a vertex input, so nothing orders the two on its own.
    ///
    /// Missing since acceleration structures went in, and found only when synchronisation
    /// validation was switched on for the upload work: the ordinary checks say nothing about
    /// whether a read sees a write, and this driver happened to be ordering them anyway.
    /// </summary>
    private void GeometryReadyBarrier(CommandBuffer cmd)
    {
        var barrier = new MemoryBarrier
        {
            SType = StructureType.MemoryBarrier,
            SrcAccessMask = AccessFlags.TransferWriteBit | AccessFlags.HostWriteBit,
            DstAccessMask = AccessFlags.AccelerationStructureReadBitKhr | AccessFlags.ShaderReadBit,
        };
        _vk.CmdPipelineBarrier(cmd,
            PipelineStageFlags.TransferBit | PipelineStageFlags.HostBit,
            PipelineStageFlags.AccelerationStructureBuildBitKhr,
            0, 1, &barrier, 0, null, 0, null);
    }

    private void BuildBarrier(CommandBuffer cmd)
    {
        var barrier = new MemoryBarrier
        {
            SType = StructureType.MemoryBarrier,
            SrcAccessMask = AccessFlags.AccelerationStructureWriteBitKhr,
            DstAccessMask = AccessFlags.AccelerationStructureReadBitKhr | AccessFlags.AccelerationStructureWriteBitKhr,
        };
        _vk.CmdPipelineBarrier(cmd,
            PipelineStageFlags.AccelerationStructureBuildBitKhr,
            PipelineStageFlags.AccelerationStructureBuildBitKhr | PipelineStageFlags.FragmentShaderBit,
            0, 1, &barrier, 0, null, 0, null);
    }

    /// <summary>
    /// Builds a bottom-level acceleration structure for every resident mesh, times it, and
    /// throws them away.
    ///
    /// A measurement, not a feature: it answers whether ray-traced shadows are affordable here
    /// before any of the machinery for them is written. The geometry is read straight from each
    /// mesh's existing vertex buffer, which puts every building at sea level — wrong to look at,
    /// but the triangle count and therefore the cost are exactly what a real build would face.
    /// </summary>
    public AccelerationStructureCost MeasureAccelerationStructures(bool fastTrace)
    {
        if (!_c.SupportsRayQuery || _c.AccelerationStructure is null || _meshes.Count == 0)
            return default;
        var accel = _c.AccelerationStructure;

        var built = new List<(AccelerationStructureKHR Handle, GpuBuffer Backing)>();
        ulong totalStructure = 0, totalScratch = 0;
        int totalTriangles = 0, largestTriangles = 0;
        double largestMs = 0;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var (vertices, indices, indexCount) in _meshes.Values)
        {
            if (indexCount < 3) continue;
            var triangles = indexCount / 3;
            var one = System.Diagnostics.Stopwatch.StartNew();

            var geometry = new AccelerationStructureGeometryKHR
            {
                SType = StructureType.AccelerationStructureGeometryKhr,
                GeometryType = GeometryTypeKHR.TrianglesKhr,
                Flags = GeometryFlagsKHR.OpaqueBitKhr,
                Geometry = new AccelerationStructureGeometryDataKHR
                {
                    Triangles = new AccelerationStructureGeometryTrianglesDataKHR
                    {
                        SType = StructureType.AccelerationStructureGeometryTrianglesDataKhr,
                        VertexFormat = Format.R32G32B32Sfloat,
                        VertexData = new DeviceOrHostAddressConstKHR { DeviceAddress = AddressOf(vertices.Handle) },
                        VertexStride = TileRidge.Scene.MeshBuilder.Stride * sizeof(float),
                        MaxVertex = (uint)Math.Max(indexCount, 1),
                        IndexType = IndexType.Uint32,
                        IndexData = new DeviceOrHostAddressConstKHR { DeviceAddress = AddressOf(indices.Handle) },
                    },
                },
            };
            var info = new AccelerationStructureBuildGeometryInfoKHR
            {
                SType = StructureType.AccelerationStructureBuildGeometryInfoKhr,
                Type = AccelerationStructureTypeKHR.BottomLevelKhr,
                Flags = fastTrace
                    ? BuildAccelerationStructureFlagsKHR.PreferFastTraceBitKhr
                    : BuildAccelerationStructureFlagsKHR.PreferFastBuildBitKhr,
                Mode = BuildAccelerationStructureModeKHR.BuildKhr,
                GeometryCount = 1,
                PGeometries = &geometry,
            };

            uint primitives = (uint)triangles;
            var sizes = new AccelerationStructureBuildSizesInfoKHR
            {
                SType = StructureType.AccelerationStructureBuildSizesInfoKhr,
            };
            accel.GetAccelerationStructureBuildSizes(_c.Device,
                AccelerationStructureBuildTypeKHR.DeviceKhr, &info, &primitives, &sizes);

            var backing = _alloc.CreateBuffer(sizes.AccelerationStructureSize,
                BufferUsageFlags.AccelerationStructureStorageBitKhr | BufferUsageFlags.ShaderDeviceAddressBit,
                MemoryPropertyFlags.DeviceLocalBit);
            var scratch = _alloc.CreateBuffer(sizes.BuildScratchSize,
                BufferUsageFlags.StorageBufferBit | BufferUsageFlags.ShaderDeviceAddressBit,
                MemoryPropertyFlags.DeviceLocalBit);

            var create = new AccelerationStructureCreateInfoKHR
            {
                SType = StructureType.AccelerationStructureCreateInfoKhr,
                Buffer = backing.Handle,
                Size = sizes.AccelerationStructureSize,
                Type = AccelerationStructureTypeKHR.BottomLevelKhr,
            };
            VulkanContext.Check(accel.CreateAccelerationStructure(_c.Device, &create, null, out var handle),
                "vkCreateAccelerationStructureKHR");

            info.DstAccelerationStructure = handle;
            info.ScratchData = new DeviceOrHostAddressKHR { DeviceAddress = AddressOf(scratch.Handle) };

            var range = new AccelerationStructureBuildRangeInfoKHR { PrimitiveCount = primitives };
            var ranges = &range;

            // Built and waited for one at a time: this is measuring a build, not a pipeline.
            var cmd = BeginOneOff();
            GeometryReadyBarrier(cmd);
            accel.CmdBuildAccelerationStructures(cmd, 1, &info, &ranges);
            EndOneOff(cmd);

            _alloc.Destroy(scratch);
            built.Add((handle, backing));
            totalStructure += sizes.AccelerationStructureSize;
            totalScratch = Math.Max(totalScratch, sizes.BuildScratchSize);
            totalTriangles += triangles;

            var ms = one.Elapsed.TotalMilliseconds;
            if (ms > largestMs) { largestMs = ms; largestTriangles = triangles; }
        }
        var totalMs = clock.Elapsed.TotalMilliseconds;

        foreach (var (handle, backing) in built)
        {
            accel.DestroyAccelerationStructure(_c.Device, handle, null);
            _alloc.Destroy(backing);
        }
        return new AccelerationStructureCost(_meshes.Count, totalTriangles, totalStructure,
            totalScratch, totalMs, largestMs, largestTriangles);
    }

    private ulong AddressOf(Buffer buffer)
    {
        var info = new BufferDeviceAddressInfo
        {
            SType = StructureType.BufferDeviceAddressInfo,
            Buffer = buffer,
        };
        return _vk.GetBufferDeviceAddress(_c.Device, &info);
    }
}
