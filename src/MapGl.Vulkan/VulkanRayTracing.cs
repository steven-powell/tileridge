using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace MapGl.Vulkan;

/// <summary>What one acceleration-structure build cost, for deciding whether to have them at all.</summary>
public readonly record struct AccelerationStructureCost(
    int Meshes, int Triangles, ulong StructureBytes, ulong ScratchBytes,
    double BuildMs, double LargestBuildMs, int LargestTriangles);

public sealed unsafe partial class VulkanGlDevice
{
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
                        VertexStride = MapGl.Scene.MeshBuilder.Stride * sizeof(float),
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
