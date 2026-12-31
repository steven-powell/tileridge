using System.Reflection;
using Silk.NET.Vulkan;

namespace TileRidge.Vulkan;

public sealed unsafe partial class VulkanGlDevice
{
    private DescriptorSetLayout _tileFrameLayout;    // set 0: the per-frame uniform block
    private DescriptorSetLayout _tileTextureLayout;  // set 1: pushed, two samplers per tile
    private PipelineLayout _tileLayout, _sceneLayout, _weatherLayout, _skyLayout;
    private Pipeline _tilePipeline, _tilePipelineRt, _scenePipeline, _scenePipelineRt;
    /// <summary>Rain and snow: no descriptor sets at all, and one shared quad for every drop.</summary>
    private Pipeline _weatherPipeline;
    private Pipeline _skyPipeline;
    // The same scene, for things you can see through: the depth buffer is read but not written,
    // so a translucent thing never hides what is drawn after it. Back faces are still culled -
    // a draped shape carries every triangle in both windings, and without culling each of its
    // pixels blends twice.
    private Pipeline _sceneGlassPipeline, _sceneGlassPipelineRt;
    private int _pipelineSamples = -1;

    private static byte[] Spv(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        var full = asm.GetManifestResourceNames().First(n => n.EndsWith(name, StringComparison.Ordinal));
        using var s = asm.GetManifestResourceStream(full)!;
        var bytes = new byte[s.Length];
        s.ReadExactly(bytes);
        return bytes;
    }

    private ShaderModule Module(string name)
    {
        var code = Spv(name);
        fixed (byte* p = code)
        {
            var ci = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)code.Length,
                PCode = (uint*)p,
            };
            VulkanContext.Check(_vk.CreateShaderModule(_c.Device, &ci, null, out var m), "vkCreateShaderModule");
            return m;
        }
    }

    private void CreateLayouts()
    {
        // set 0: the tile pass's per-frame block, and where ray tracing is available the
        // structure the shadow rays are traced against. Declared whether or not shadows are on:
        // a binding nothing reads costs nothing, and it keeps one layout for both pipelines.
        var frameBindings = stackalloc DescriptorSetLayoutBinding[3];
        frameBindings[0] = new DescriptorSetLayoutBinding
        {
            Binding = 0,
            DescriptorType = DescriptorType.UniformBuffer,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
        };
        frameBindings[1] = new DescriptorSetLayoutBinding
        {
            Binding = 1,
            DescriptorType = DescriptorType.AccelerationStructureKhr,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit,
        };
        // Binding 2: the building-style palette, read by the scene pass's vertex shader. The
        // tile pass shares this layout and does not declare it, which costs nothing — one
        // layout for both pipelines is simpler than two that have to be kept in step.
        frameBindings[2] = new DescriptorSetLayoutBinding
        {
            Binding = 2,
            DescriptorType = DescriptorType.UniformBuffer,
            DescriptorCount = 1,
            // Both stages: the vertex shader reads the palette, the fragment shader reads the
            // eye and the colour behind the map, which sit in the same buffer after it.
            StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
        };
        var fci = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            // Binding 1 is the acceleration structure, which only exists where the device can
            // trace; the palette after it is always declared, so the count skips nothing.
            BindingCount = 3,
            PBindings = frameBindings,
        };
        VulkanContext.Check(_vk.CreateDescriptorSetLayout(_c.Device, &fci, null, out _tileFrameLayout), "frame layout");

        // set 1: the five textures, pushed per draw — basemap, overlay, Mapsui's vector layer,
        // the city lights and the data field. A pool would have to be sized for the worst frame
        // and reset every frame; pushing has neither problem.
        var texBindings = stackalloc DescriptorSetLayoutBinding[5];
        for (uint i = 0; i < 5; i++)
            texBindings[i] = new DescriptorSetLayoutBinding
            {
                Binding = i,
                DescriptorType = DescriptorType.CombinedImageSampler,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.FragmentBit,
            };
        var tci = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            Flags = DescriptorSetLayoutCreateFlags.PushDescriptorBitKhr,
            BindingCount = 5,
            PBindings = texBindings,
        };
        VulkanContext.Check(_vk.CreateDescriptorSetLayout(_c.Device, &tci, null, out _tileTextureLayout), "texture layout");

        var tileSets = stackalloc DescriptorSetLayout[2] { _tileFrameLayout, _tileTextureLayout };
        // Both stages: the fragment shader reads the post spacing out of it to set how far off
        // the surface a shadow ray starts. A varying would have done the same, but the non-tracing
        // variant of the shader does not read it, the optimiser drops the input, and the pipeline
        // then has a vertex output with nothing to match it.
        var tilePush = new PushConstantRange { StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit, Offset = 0, Size = TilePushBytes };
        var tlci = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 2,
            PSetLayouts = tileSets,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &tilePush,
        };
        VulkanContext.Check(_vk.CreatePipelineLayout(_c.Device, &tlci, null, out _tileLayout), "tile pipeline layout");

        // The scene pass takes set 0 as well, for one reason: the acceleration structure, so a
        // wall can be shadowed by the tower next to it. Everything else it needs is in push
        // constants — including the shadow parameters, which the tile pass reads from the
        // per-frame uniform block instead. Deliberately not shared: that block is written inside
        // DrawTiles, so a frame that draws buildings and no tiles would read the last frame's.
        var sceneSets = stackalloc DescriptorSetLayout[1] { _tileFrameLayout };
        var scenePush = new PushConstantRange
        {
            StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
            Offset = 0,
            Size = ScenePushBytes,
        };
        var slci = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = sceneSets,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &scenePush,
        };
        VulkanContext.Check(_vk.CreatePipelineLayout(_c.Device, &slci, null, out _sceneLayout), "scene pipeline layout");

        // Push constants and nothing else: the weather pass reads no texture, no palette and no
        // per-frame block, so it is given a layout that says so rather than the scene's.
        var weatherPush = new PushConstantRange
        {
            StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
            Offset = 0,
            Size = WeatherPushBytes,
        };
        var wlci = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 0,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &weatherPush,
        };
        VulkanContext.Check(_vk.CreatePipelineLayout(_c.Device, &wlci, null, out _weatherLayout), "weather pipeline layout");

        // The same: four vec4 of camera basis and sun, and nothing else. The sky reads no
        // texture and no shared buffer, so it is given a layout that declares neither.
        var skyPush = new PushConstantRange
        {
            StageFlags = ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit,
            Offset = 0,
            Size = SkyPushBytes,
        };
        var sklci = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 0,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &skyPush,
        };
        VulkanContext.Check(_vk.CreatePipelineLayout(_c.Device, &sklci, null, out _skyLayout), "sky pipeline layout");
    }

    /// <summary>The scene vertex, taken from where it is defined rather than spelled out again.</summary>
    private static readonly uint MeshStrideBytes = (uint)(TileRidge.Scene.MeshBuilder.Stride * sizeof(float));

    private const uint WeatherPushBytes = 128; // mat4 then four vec4
    private const uint SkyPushBytes = 64;      // four vec4: forward, right, up, sun
    private const uint TilePushBytes = 112;    // seven vec4, of the 128 bytes a device must offer
    private const uint ScenePushBytes = 128;   // mat4 plus four vec4 — exactly the guaranteed limit

    /// <summary>
    /// Builds both pipelines for a sample count. Multisampling is baked into a pipeline, so
    /// changing it rebuilds them — which is why the count is remembered.
    /// </summary>
    private void EnsurePipelines(int samples)
    {
        if (_pipelineSamples == samples && _tilePipeline.Handle != 0) return;
        DestroyPipelines();
        _pipelineSamples = samples;

        var entry = (byte*)System.Runtime.InteropServices.Marshal.StringToHGlobalAnsi("main");
        var tileVert = Module("tile.vert.spv");
        var tileFrag = Module("tile.frag.spv");
        var sceneVert = Module("scene.vert.spv");
        var sceneFrag = Module("scene.frag.spv");

        // ---- tile pipeline ----
        var tileBindings = stackalloc VertexInputBindingDescription[2]
        {
            new() { Binding = 0, Stride = 3 * sizeof(float), InputRate = VertexInputRate.Vertex },  // aGrid
            new() { Binding = 1, Stride = 3 * sizeof(float), InputRate = VertexInputRate.Vertex },  // aTerrain
        };
        var tileAttrs = stackalloc VertexInputAttributeDescription[2]
        {
            new() { Location = 0, Binding = 0, Format = Format.R32G32B32Sfloat, Offset = 0 },
            new() { Location = 1, Binding = 1, Format = Format.R32G32B32Sfloat, Offset = 0 },
        };
        _tilePipeline = BuildPipeline(tileVert, tileFrag, entry, _tileLayout,
            tileBindings, 2, tileAttrs, 2, samples,
            // Tiles are drawn with their skirts, whose inside faces the camera from some angles.
            cull: CullModeFlags.None, depthWrite: true, blend: true);

        if (_c.SupportsRayQuery)
        {
            var tileFragRt = Module("tile_rt.frag.spv");
            _tilePipelineRt = BuildPipeline(tileVert, tileFragRt, entry, _tileLayout,
                tileBindings, 2, tileAttrs, 2, samples,
                cull: CullModeFlags.None, depthWrite: true, blend: true);
            _vk.DestroyShaderModule(_c.Device, tileFragRt, null);
        }

        // ---- scene pipeline ----
        var sceneBindings = stackalloc VertexInputBindingDescription[2]
        {
            new() { Binding = 0, Stride = MeshStrideBytes, InputRate = VertexInputRate.Vertex },
            new() { Binding = 1, Stride = 9 * sizeof(float), InputRate = VertexInputRate.Instance },
        };
        var sceneAttrs = stackalloc VertexInputAttributeDescription[9]
        {
            new() { Location = 0, Binding = 0, Format = Format.R32G32B32Sfloat, Offset = 0 },                 // aPos
            new() { Location = 1, Binding = 0, Format = Format.R32G32B32Sfloat, Offset = 3 * sizeof(float) }, // aNormal
            new() { Location = 2, Binding = 0, Format = Format.R32Sfloat,       Offset = 6 * sizeof(float) }, // aGround
            new() { Location = 3, Binding = 1, Format = Format.R32G32B32Sfloat, Offset = 0 },                 // iPos
            new() { Location = 4, Binding = 1, Format = Format.R32Sfloat,       Offset = 3 * sizeof(float) }, // iYaw
            new() { Location = 5, Binding = 1, Format = Format.R32Sfloat,       Offset = 4 * sizeof(float) }, // iScale
            new() { Location = 6, Binding = 1, Format = Format.R32G32B32A32Sfloat, Offset = 5 * sizeof(float) }, // iColor, with its alpha
            new() { Location = 7, Binding = 0, Format = Format.R32Sfloat,       Offset = 7 * sizeof(float) }, // aStyle
            new() { Location = 8, Binding = 0, Format = Format.R32G32Sfloat,    Offset = 8 * sizeof(float) }, // aWall
        };
        _scenePipeline = BuildPipeline(sceneVert, sceneFrag, entry, _sceneLayout,
            sceneBindings, 2, sceneAttrs, 9, samples,
            // Solids have an inside that should never be drawn.
            cull: CullModeFlags.BackBit, depthWrite: true, blend: true);

        _sceneGlassPipeline = BuildPipeline(sceneVert, sceneFrag, entry, _sceneLayout,
            sceneBindings, 2, sceneAttrs, 9, samples,
            cull: CullModeFlags.BackBit, depthWrite: false, blend: true);

        if (_c.SupportsRayQuery)
        {
            var sceneFragRt = Module("scene_rt.frag.spv");
            _scenePipelineRt = BuildPipeline(sceneVert, sceneFragRt, entry, _sceneLayout,
                sceneBindings, 2, sceneAttrs, 9, samples,
                cull: CullModeFlags.BackBit, depthWrite: true, blend: true);
            _sceneGlassPipelineRt = BuildPipeline(sceneVert, sceneFragRt, entry, _sceneLayout,
                sceneBindings, 2, sceneAttrs, 9, samples,
                cull: CullModeFlags.BackBit, depthWrite: false, blend: true);
            _vk.DestroyShaderModule(_c.Device, sceneFragRt, null);
        }

        // ---- weather pipeline ----
        // One vertex buffer of quad corners, shared by every particle; where each one sits is
        // worked out in the shader from its instance index.
        // ---- sky pipeline ----
        // No vertex input at all: the triangle comes from the vertex index. Depth is neither
        // tested nor written, because this pass stands in for the clear and nothing has been
        // drawn yet for it to be behind. No culling either: a triangle reaching past two corners
        // of the frame winds the opposite way from a quad's.
        var skyVert = Module("sky.vert.spv");
        var skyFrag = Module("sky.frag.spv");
        _skyPipeline = BuildPipeline(skyVert, skyFrag, entry, _skyLayout,
            null, 0, null, 0, samples,
            CullModeFlags.None, depthWrite: false, blend: false, depthTest: false);
        _vk.DestroyShaderModule(_c.Device, skyVert, null);
        _vk.DestroyShaderModule(_c.Device, skyFrag, null);

        var weatherVert = Module("weather.vert.spv");
        var weatherFrag = Module("weather.frag.spv");
        var weatherBindings = stackalloc VertexInputBindingDescription[1]
        {
            new() { Binding = 0, Stride = 2 * sizeof(float), InputRate = VertexInputRate.Vertex },
        };
        var weatherAttrs = stackalloc VertexInputAttributeDescription[1]
        {
            new() { Location = 0, Binding = 0, Format = Format.R32G32Sfloat, Offset = 0 },   // aCorner
        };
        _weatherPipeline = BuildPipeline(weatherVert, weatherFrag, entry, _weatherLayout,
            weatherBindings, 1, weatherAttrs, 1, samples,
            // A quad turned edge-on by the wind would be culled away half the time, and one
            // drop must never mask the one behind it.
            cull: CullModeFlags.None, depthWrite: false, blend: true);
        _vk.DestroyShaderModule(_c.Device, weatherVert, null);
        _vk.DestroyShaderModule(_c.Device, weatherFrag, null);

        _vk.DestroyShaderModule(_c.Device, tileVert, null);
        _vk.DestroyShaderModule(_c.Device, tileFrag, null);
        _vk.DestroyShaderModule(_c.Device, sceneVert, null);
        _vk.DestroyShaderModule(_c.Device, sceneFrag, null);
        System.Runtime.InteropServices.Marshal.FreeHGlobal((nint)entry);
    }

    private Pipeline BuildPipeline(
        ShaderModule vert, ShaderModule frag, byte* entry, PipelineLayout layout,
        VertexInputBindingDescription* bindings, uint bindingCount,
        VertexInputAttributeDescription* attrs, uint attrCount,
        int samples, CullModeFlags cull, bool depthWrite, bool blend, bool depthTest = true)
    {
        var stages = stackalloc PipelineShaderStageCreateInfo[2]
        {
            new() { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.VertexBit, Module = vert, PName = entry },
            new() { SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.FragmentBit, Module = frag, PName = entry },
        };
        var vi = new PipelineVertexInputStateCreateInfo
        {
            SType = StructureType.PipelineVertexInputStateCreateInfo,
            VertexBindingDescriptionCount = bindingCount,
            PVertexBindingDescriptions = bindings,
            VertexAttributeDescriptionCount = attrCount,
            PVertexAttributeDescriptions = attrs,
        };
        var ia = new PipelineInputAssemblyStateCreateInfo
        {
            SType = StructureType.PipelineInputAssemblyStateCreateInfo,
            Topology = PrimitiveTopology.TriangleList,
        };
        var vp = new PipelineViewportStateCreateInfo
        {
            SType = StructureType.PipelineViewportStateCreateInfo,
            ViewportCount = 1,
            ScissorCount = 1,
        };
        var rs = new PipelineRasterizationStateCreateInfo
        {
            SType = StructureType.PipelineRasterizationStateCreateInfo,
            PolygonMode = PolygonMode.Fill,
            CullMode = cull,
            // Counter-clockwise, as the GL backend uses. The negative viewport height set at draw
            // time flips Y without changing which way a front face winds.
            FrontFace = FrontFace.CounterClockwise,
            LineWidth = 1f,
        };
        var ms = new PipelineMultisampleStateCreateInfo
        {
            SType = StructureType.PipelineMultisampleStateCreateInfo,
            RasterizationSamples = (SampleCountFlags)Math.Max(samples, 1),
        };
        var ds = new PipelineDepthStencilStateCreateInfo
        {
            SType = StructureType.PipelineDepthStencilStateCreateInfo,
            DepthTestEnable = depthTest,
            DepthWriteEnable = depthWrite,
            DepthCompareOp = CompareOp.LessOrEqual,
        };
        var attachment = new PipelineColorBlendAttachmentState
        {
            BlendEnable = blend,
            SrcColorBlendFactor = BlendFactor.SrcAlpha,
            DstColorBlendFactor = BlendFactor.OneMinusSrcAlpha,
            ColorBlendOp = BlendOp.Add,
            SrcAlphaBlendFactor = BlendFactor.One,
            DstAlphaBlendFactor = BlendFactor.OneMinusSrcAlpha,
            AlphaBlendOp = BlendOp.Add,
            ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit
                           | ColorComponentFlags.BBit | ColorComponentFlags.ABit,
        };
        var cb = new PipelineColorBlendStateCreateInfo
        {
            SType = StructureType.PipelineColorBlendStateCreateInfo,
            AttachmentCount = 1,
            PAttachments = &attachment,
        };
        var dynStates = stackalloc DynamicState[2] { DynamicState.Viewport, DynamicState.Scissor };
        var dyn = new PipelineDynamicStateCreateInfo
        {
            SType = StructureType.PipelineDynamicStateCreateInfo,
            DynamicStateCount = 2,
            PDynamicStates = dynStates,
        };
        var colourFormat = VulkanRenderTarget.ColourFormat;
        var rendering = new PipelineRenderingCreateInfo
        {
            SType = StructureType.PipelineRenderingCreateInfo,
            ColorAttachmentCount = 1,
            PColorAttachmentFormats = &colourFormat,
            DepthAttachmentFormat = _target.DepthFormat,
        };
        var pci = new GraphicsPipelineCreateInfo
        {
            SType = StructureType.GraphicsPipelineCreateInfo,
            PNext = &rendering,          // dynamic rendering: no render pass object to manage
            StageCount = 2,
            PStages = stages,
            PVertexInputState = &vi,
            PInputAssemblyState = &ia,
            PViewportState = &vp,
            PRasterizationState = &rs,
            PMultisampleState = &ms,
            PDepthStencilState = &ds,
            PColorBlendState = &cb,
            PDynamicState = &dyn,
            Layout = layout,
        };
        VulkanContext.Check(_vk.CreateGraphicsPipelines(_c.Device, default, 1, &pci, null, out var pipeline),
            "vkCreateGraphicsPipelines");
        return pipeline;
    }

    private void DestroyPipelines()
    {
        if (_weatherPipeline.Handle != 0) { _vk.DestroyPipeline(_c.Device, _weatherPipeline, null); _weatherPipeline = default; }
        if (_skyPipeline.Handle != 0) { _vk.DestroyPipeline(_c.Device, _skyPipeline, null); _skyPipeline = default; }
        if (_tilePipeline.Handle != 0) { _vk.DestroyPipeline(_c.Device, _tilePipeline, null); _tilePipeline = default; }
        if (_tilePipelineRt.Handle != 0) { _vk.DestroyPipeline(_c.Device, _tilePipelineRt, null); _tilePipelineRt = default; }
        if (_scenePipeline.Handle != 0) { _vk.DestroyPipeline(_c.Device, _scenePipeline, null); _scenePipeline = default; }
        if (_scenePipelineRt.Handle != 0) { _vk.DestroyPipeline(_c.Device, _scenePipelineRt, null); _scenePipelineRt = default; }
        if (_sceneGlassPipeline.Handle != 0) { _vk.DestroyPipeline(_c.Device, _sceneGlassPipeline, null); _sceneGlassPipeline = default; }
        if (_sceneGlassPipelineRt.Handle != 0) { _vk.DestroyPipeline(_c.Device, _sceneGlassPipelineRt, null); _sceneGlassPipelineRt = default; }
        _pipelineSamples = -1;
    }
}
