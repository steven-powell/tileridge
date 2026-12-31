using System.Numerics;
using System.Runtime.InteropServices;
using TileRidge.Gl;
using Silk.NET.Vulkan;

namespace TileRidge.Vulkan;

public sealed unsafe partial class VulkanGlDevice
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct TileFrameBlock
    {
        public Matrix4x4 ViewProj;
        public Vector4 Light;   // xyz direction, w hillshade
        public Vector4 Fade;    // x start, y end, z opacity, w overlay opacity
        public Vector4 Shadow;  // x strength, y ray start offset, z ray length
        public Vector4 VectorParams;  // x opacity of the Mapsui vector layer
        public Vector4 Globe;   // x blend, y radius in map units, z centre y over R, w 1/R
        public Vector4 Sun;     // xyz the sun, unclamped, in the tangent frame; w night-lights opacity
        public Vector4 Polar;   // rgb what the hole at each pole is filled with
        public Vector4 Data;    // x data-field opacity, y whether the field takes the light
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TilePushBlock
    {
        public Vector4 Rect, ColorUv, OverlayUv, Params, VectorUv, NightUv, DataUv;
    }

    [StructLayout(LayoutKind.Sequential)]
    /// <summary>
    /// The weather pass's whole input, 128 bytes: a matrix and four vec4. Laid out to match
    /// <see cref="WeatherUniforms"/> field for field and the WeatherPush block in weather.vert.
    /// </summary>
    /// <summary>Matches <see cref="SkyUniforms"/> field for field, and SkyPush in sky.frag.</summary>
    private struct SkyPushBlock
    {
        public Vector4 Forward, Right, Up, Sun;
    }

    private struct WeatherPushBlock
    {
        public Matrix4x4 ViewProj;
        public Vector4 Box0;     // xyz low corner, w half width in NDC x
        public Vector4 BoxSize;  // xyz span, w half width in NDC y
        public Vector4 Phase;    // xyz drift through the box, w brightness
        public Vector4 Along;    // xyz what a particle stretches along, w particle count
    }

    private struct ScenePushBlock
    {
        public Matrix4x4 ViewProj;
        public Vector4 Anchor;  // xy anchor, z units/metre, w ground units/metre
        public Vector4 Light;   // xyz direction, w base shade metres
        public Vector4 Fade;    // x start, y end
        public Vector4 Shadow;  // x strength, y normal offset in world units, z ray length
    }

    /// <summary>
    /// The command buffer that transfers run into, begun on first use.
    ///
    /// Separate from the drawing buffer because a copy cannot be recorded inside a rendering
    /// scope, and the engine creates textures and meshes in the middle of a frame.
    /// </summary>
    private CommandBuffer SetupCommands()
    {
        if (!_setupStarted)
        {
            _vk.ResetCommandBuffer(_setupCmd, CommandBufferResetFlags.None);
            var bi = new CommandBufferBeginInfo
            {
                SType = StructureType.CommandBufferBeginInfo,
                Flags = CommandBufferUsageFlags.OneTimeSubmitBit,
            };
            _vk.BeginCommandBuffer(_setupCmd, &bi);
            _setupStarted = true;
        }
        return _setupCmd;
    }

    /// <summary>Milliseconds the last frame spent waiting for the one before it to finish.</summary>
    public double FenceWaitMs { get; private set; }

    /// <summary>
    /// Tiles the engine asked for whose texture handle this device does not know.
    ///
    /// Should be zero always. It is the thing a worker-thread upload breaks if the readiness
    /// test is wrong, and a settled frame cannot see it: by the time the picture is still, every
    /// upload has landed and the hole has filled itself in.
    /// </summary>
    public long TilesSkippedForMissingTexture { get; private set; }

    /// <summary>Zeroes the counter above, for a measurement over a known stretch of frames.</summary>
    public void ResetSkippedTileCount() => TilesSkippedForMissingTexture = 0;

    public void BeginFrame(int framebuffer, int pixelWidth, int pixelHeight, float r, float g, float b, float a)
    {
        var w = Math.Max(pixelWidth, 1);
        var h = Math.Max(pixelHeight, 1);

        // Wait for the previous frame before touching anything it might still be reading.
        //
        // Timed because this is the other candidate for where an upload-heavy frame goes: the
        // transfers are submitted ahead of the drawing in the same submission, so a frame that
        // uploads a lot can be waiting here for the previous frame's copies and blits.
        var waitFrom = System.Diagnostics.Stopwatch.GetTimestamp();
        var fence = _frameFence;
        _vk.WaitForFences(_c.Device, 1, &fence, true, ulong.MaxValue);
        _vk.ResetFences(_c.Device, 1, &fence);
        FenceWaitMs = System.Diagnostics.Stopwatch.GetElapsedTime(waitFrom).TotalMilliseconds;
        ResetUploadTiming();
        // Before anything is drawn, and on this thread: what the worker finished since the last
        // frame becomes drawable now, so a tile stops borrowing its ancestor at a frame boundary
        // rather than part way through one.
        CollectFinishedUploads();

        CollectTimestamp();

        // Everything retired during the frame that has now finished is safe to destroy.
        foreach (var destroy in _retirePending) destroy();
        _retirePending.Clear();
        _retirePending.AddRange(_retireNow);
        _retireNow.Clear();
        _alloc.RecycleStaging();

        _frameInstances.Clear();
        _writtenThisFrame.Clear();
        ShadowsThisFrame = false;
        PrepareShadows();

        var samples = _requestedSamples > 1 && _requestedSamples <= _c.MaxSampleCount ? _requestedSamples : 1;
        var resized = !_target.Matches(w, h, samples);
        _target.Resize(w, h, samples);
        EnsurePipelines(samples);
        _pixelWidth = w; _pixelHeight = h;

        _vk.ResetCommandBuffer(_drawCmd, CommandBufferResetFlags.None);
        var begin = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.OneTimeSubmitBit,
        };
        _vk.BeginCommandBuffer(_drawCmd, &begin);
        _vk.CmdResetQueryPool(_drawCmd, _timestamps, 0, 2);
        if (_timingOn) _vk.CmdWriteTimestamp(_drawCmd, PipelineStageFlags.TopOfPipeBit, _timestamps, 0);

        // Into a layout that can be rendered into. A fresh image comes from UNDEFINED; one the
        // compositor has read comes from SHADER_READ_ONLY.
        var colourFrom = _target.EverDrawn && !resized ? ImageLayout.ShaderReadOnlyOptimal : ImageLayout.Undefined;
        Barrier(_drawCmd, _target.Colour, ImageAspectFlags.ColorBit, 0, 1,
            colourFrom, ImageLayout.ColorAttachmentOptimal,
            AccessFlags.None, AccessFlags.ColorAttachmentWriteBit,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.ColorAttachmentOutputBit);
        Barrier(_drawCmd, _target.Depth, ImageAspectFlags.DepthBit, 0, 1,
            ImageLayout.Undefined, ImageLayout.DepthAttachmentOptimal,
            AccessFlags.None, AccessFlags.DepthStencilAttachmentWriteBit,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.EarlyFragmentTestsBit);
        if (samples > 1)
        {
            Barrier(_drawCmd, _target.MsaaColour, ImageAspectFlags.ColorBit, 0, 1,
                ImageLayout.Undefined, ImageLayout.ColorAttachmentOptimal,
                AccessFlags.None, AccessFlags.ColorAttachmentWriteBit,
                PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.ColorAttachmentOutputBit);
            Barrier(_drawCmd, _target.MsaaDepth, ImageAspectFlags.DepthBit, 0, 1,
                ImageLayout.Undefined, ImageLayout.DepthAttachmentOptimal,
                AccessFlags.None, AccessFlags.DepthStencilAttachmentWriteBit,
                PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.EarlyFragmentTestsBit);
        }

        var colour = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = samples > 1 ? _target.MsaaColourView : _target.ColourView,
            ImageLayout = ImageLayout.ColorAttachmentOptimal,
            LoadOp = AttachmentLoadOp.Clear,
            StoreOp = AttachmentStoreOp.Store,
            ClearValue = new ClearValue(new ClearColorValue(r, g, b, a)),
            // With multisampling the single-sample image is the resolve target, which is what
            // makes the resolve part of the render rather than a separate blit.
            ResolveMode = samples > 1 ? ResolveModeFlags.AverageBit : ResolveModeFlags.None,
            ResolveImageView = samples > 1 ? _target.ColourView : default,
            ResolveImageLayout = samples > 1 ? ImageLayout.ColorAttachmentOptimal : ImageLayout.Undefined,
        };
        var depth = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = samples > 1 ? _target.MsaaDepthView : _target.DepthView,
            ImageLayout = ImageLayout.DepthAttachmentOptimal,
            LoadOp = AttachmentLoadOp.Clear,
            StoreOp = AttachmentStoreOp.DontCare,
            ClearValue = new ClearValue(depthStencil: new ClearDepthStencilValue(1f, 0)),
        };
        var info = new RenderingInfo
        {
            SType = StructureType.RenderingInfo,
            RenderArea = new Rect2D(new Offset2D(0, 0), new Extent2D((uint)w, (uint)h)),
            LayerCount = 1,
            ColorAttachmentCount = 1,
            PColorAttachments = &colour,
            PDepthAttachment = &depth,
        };
        _vk.CmdBeginRendering(_drawCmd, &info);
        _renderingOpen = true;
        _frameOpen = true;
        _target.EverDrawn = true;

        SetViewport(_drawCmd, w, h);
    }

    /// <summary>
    /// A viewport with negative height, which is how Vulkan is told that Y runs up.
    ///
    /// The alternative — negating Y in the shader — also reverses which way a triangle winds,
    /// and the scene pass culls back faces, so every solid would turn inside out.
    /// </summary>
    private void SetViewport(CommandBuffer cmd, int w, int h)
    {
        var viewport = new Viewport { X = 0, Y = h, Width = w, Height = -h, MinDepth = 0f, MaxDepth = 1f };
        var scissor = new Rect2D(new Offset2D(0, 0), new Extent2D((uint)w, (uint)h));
        _vk.CmdSetViewport(cmd, 0, 1, &viewport);
        _vk.CmdSetScissor(cmd, 0, 1, &scissor);
    }

    public void EndFrame()
    {
        if (!_frameOpen) return;
        _frameOpen = false;

        if (_renderingOpen) { _vk.CmdEndRendering(_drawCmd); _renderingOpen = false; }

        // Into the setup buffer, which is submitted ahead of the drawing: the structure the
        // fragment shader traces against is built from the very draws it shades.
        BuildTlas();

        // Leave it where everyone who reads it expects to find it: the compositor samples it,
        // and a readback copies from it after its own barrier.
        Barrier(_drawCmd, _target.Colour, ImageAspectFlags.ColorBit, 0, 1,
            ImageLayout.ColorAttachmentOptimal, ImageLayout.ShaderReadOnlyOptimal,
            AccessFlags.ColorAttachmentWriteBit, AccessFlags.ShaderReadBit,
            PipelineStageFlags.ColorAttachmentOutputBit, PipelineStageFlags.FragmentShaderBit);

        if (_timingOn) _vk.CmdWriteTimestamp(_drawCmd, PipelineStageFlags.BottomOfPipeBit, _timestamps, 1);
        _vk.EndCommandBuffer(_drawCmd);

        var buffers = stackalloc CommandBuffer[2];
        uint count = 0;
        if (_setupStarted)
        {
            // Everything the setup buffer wrote, made visible to the drawing that reads it.
            //
            // Submission order puts this command buffer first, which orders execution and
            // nothing else: an index or vertex buffer written here by vkCmdCopyBuffer is not
            // guaranteed visible to a vkCmdDrawIndexed in the next buffer without a barrier.
            // Images already carry their own, inside the upload; buffers had none at all.
            //
            // Missing since the backend was written, and found only when synchronisation
            // validation went on for the upload work. This driver was ordering them anyway.
            var ready = new MemoryBarrier
            {
                SType = StructureType.MemoryBarrier,
                SrcAccessMask = AccessFlags.TransferWriteBit,
                DstAccessMask = AccessFlags.IndexReadBit | AccessFlags.VertexAttributeReadBit
                              | AccessFlags.UniformReadBit | AccessFlags.ShaderReadBit,
            };
            _vk.CmdPipelineBarrier(_setupCmd,
                PipelineStageFlags.TransferBit,
                PipelineStageFlags.VertexInputBit | PipelineStageFlags.VertexShaderBit
                    | PipelineStageFlags.FragmentShaderBit,
                0, 1, &ready, 0, null, 0, null);
            _vk.EndCommandBuffer(_setupCmd);
            buffers[count++] = _setupCmd;      // transfers first: the drawing reads what they wrote
            _setupStarted = false;
        }
        buffers[count++] = _drawCmd;

        var submit = new SubmitInfo
        {
            SType = StructureType.SubmitInfo,
            CommandBufferCount = count,
            PCommandBuffers = buffers,
        };
        if (_waitSemaphore.Handle != 0 && _waitEnabled)
        {
            var wait = _waitSemaphore;
            var stage = PipelineStageFlags.ColorAttachmentOutputBit;
            submit.WaitSemaphoreCount = 1;
            submit.PWaitSemaphores = &wait;
            submit.PWaitDstStageMask = &stage;
        }
        if (_signalSemaphore.Handle != 0)
        {
            var signal = _signalSemaphore;
            submit.SignalSemaphoreCount = 1;
            submit.PSignalSemaphores = &signal;
        }
        VulkanContext.Check(_vk.QueueSubmit(_c.Queue, 1, &submit, _frameFence), "vkQueueSubmit");
        // Asked at the end of the frame, not the start: the uploads this frame queued were
        // queued after BeginFrame had already looked, so asking there could only ever see the
        // previous frame's. This is what keeps the chain going on a draw-when-asked host, and
        // it is driven from this thread rather than from the worker's flag — a flag written on
        // another thread can land just after this one has read and cleared it, and then the
        // frame that would have shown the last arrival never happens.
        if (TextureUploadsPending > 0) _needsRedraw = true;
        _alloc.MarkSubmitted();
        _timingPending = _timingOn;

        // A GPU timing result needs another frame to collect, and another to show.
        if (_timingOn) _needsRedraw = true;
    }

    // ---- drawing -------------------------------------------------------------

    public int DrawTiles(in TileFrameUniforms frame, ReadOnlySpan<TileDrawRecord> tiles)
    {
        if (tiles.Length == 0 || !_renderingOpen) return 0;

        var block = new TileFrameBlock
        {
            ViewProj = frame.ViewProjection,
            Light = new Vector4(frame.LightX, frame.LightY, frame.LightZ, frame.Hillshade),
            Fade = new Vector4(frame.FadeStart, frame.FadeEnd, frame.Opacity, frame.OverlayOpacity),
            // The ray starts a little above the surface, or every point shadows itself, and
            // stops at the distance the ground is drawn to: nothing beyond it is in the scene.
            // Full strength; the shader mixes the finished daytime colour towards night once,
            // rather than fading each effect separately, which brightens the ground at dusk.
            Shadow = new Vector4(ShadowsThisFrame ? _shadowStrength : 0f,
                                 ShadowRayOffsetMetres * MathF.Max(TileUnitsPerMetre(tiles), 1e-6f),
                                 frame.FadeEnd * 1.5f, frame.Daylight),
            VectorParams = new Vector4(frame.VectorOpacity, 0, 0, 0),
            Globe = new Vector4(frame.Globe, frame.GlobeRadius, frame.GlobeYr, frame.GlobeInvR),
            Sun = new Vector4(frame.SunGeoX, frame.SunGeoY, frame.SunGeoZ, frame.NightOpacity),
            Polar = new Vector4(frame.PolarR, frame.PolarG, frame.PolarB, 0),
            Data = new Vector4(frame.DataOpacity, frame.DataLit, 0, 0),
        };
        *(TileFrameBlock*)_tileFrameUbo.Mapped = block;

        _vk.CmdBindPipeline(_drawCmd, PipelineBindPoint.Graphics,
            ShadowsThisFrame ? _tilePipelineRt : _tilePipeline);
        var set = _tileFrameSet;
        _vk.CmdBindDescriptorSets(_drawCmd, PipelineBindPoint.Graphics, _tileLayout, 0, 1, &set, 0, null);
        _vk.CmdBindIndexBuffer(_drawCmd, _indexBuffer.Handle, 0, IndexType.Uint16);

        // Hoisted out of the loop: a frame draws up to a couple of hundred tiles, and a
        // stackalloc inside the loop would allocate for each of them in the same stack frame.
        var images = stackalloc DescriptorImageInfo[5];
        var writes = stackalloc WriteDescriptorSet[5];
        var vertexBuffers = stackalloc Silk.NET.Vulkan.Buffer[2];
        var offsets = stackalloc ulong[2] { 0, 0 };
        // Five, matching the push below. Left at four when the data field was added, the fifth
        // write was pushed uninitialised: a validation error, and whatever the stack held.
        for (uint i = 0; i < 5; i++)
            writes[i] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstBinding = i,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = &images[i],
            };

        int drawn = 0;
        foreach (ref readonly var t in tiles)
        {
            if (!_textures.TryGetValue(t.Texture, out var colour))
            {
                // A tile the engine chose and this device cannot draw. With uploads on a worker
                // this is the failure to watch for: the handle exists but its pixels have not
                // landed, the tile stops borrowing its coarser ancestor, and a hole opens where
                // it used to be. IsTextureReady exists to keep this at zero.
                TilesSkippedForMissingTexture++;
                continue;
            }
            var overlay = t.Overlay != 0 && _textures.TryGetValue(t.Overlay, out var o) ? o : _blankOverlay;
            var vector = t.Vector != 0 && _textures.TryGetValue(t.Vector, out var vt) ? vt : _blankOverlay;
            // Every binding in the set must be written on every draw: a push descriptor set is
            // not remembered between draws, and a sampler left unwritten is what the validation
            // layer exists to catch. Most tiles on a globe have no city lights, so the blank
            // 1x1 the other two fall back to does this one's work as well.
            var night = t.Night != 0 && _textures.TryGetValue(t.Night, out var nt) ? nt : _blankOverlay;
            var data = t.Data != 0 && _textures.TryGetValue(t.Data, out var dt) ? dt : _blankOverlay;

            images[0] = new DescriptorImageInfo { Sampler = _sampler, ImageView = colour.View, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
            images[1] = new DescriptorImageInfo { Sampler = _sampler, ImageView = overlay.View, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
            images[2] = new DescriptorImageInfo { Sampler = _sampler, ImageView = vector.View, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
            images[3] = new DescriptorImageInfo { Sampler = _sampler, ImageView = night.View, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
            images[4] = new DescriptorImageInfo { Sampler = _sampler, ImageView = data.View, ImageLayout = ImageLayout.ShaderReadOnlyOptimal };
            _c.PushDescriptor.CmdPushDescriptorSet(_drawCmd, PipelineBindPoint.Graphics, _tileLayout, 1, 5, writes);

            var push = new TilePushBlock
            {
                Rect = new Vector4(t.RectX, t.RectY, t.RectW, t.RectH),
                ColorUv = new Vector4(t.ColorScale, t.ColorU0, t.ColorV0, 0),
                OverlayUv = new Vector4(t.OverlayScale, t.OverlayU0, t.OverlayV0, 0),
                // w: how far apart this tile's terrain posts are, in render units. The shadow
                // ray's clearance is set from it, because the ray leaves on the smooth
                // interpolated normal while the thing it can hit is the flat triangle under
                // it, and the two part company by about the rise of one quad.
                Params = new Vector4(t.UnitsPerMetre, t.SkirtDepthMetres, t.BaseHeightMetres,
                                     MathF.Max(t.RectW, t.RectH) / Math.Max(_grid?.Resolution ?? 1, 1)),
                VectorUv = new Vector4(t.VectorScale, t.VectorU0, t.VectorV0, 0),
                NightUv = new Vector4(t.NightScale, t.NightU0, t.NightV0, 0),
                DataUv = new Vector4(t.DataScale, t.DataU0, t.DataV0, 0),
            };
            _vk.CmdPushConstants(_drawCmd, _tileLayout, ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit, 0, TilePushBytes, &push);

            CollectTerrainOccluder(t);
            var heights = t.HeightBuffer != 0 && _buffers.TryGetValue(t.HeightBuffer, out var hb) ? hb : _flatHeights;
            vertexBuffers[0] = _gridBuffer.Handle;
            vertexBuffers[1] = heights.Handle;
            _vk.CmdBindVertexBuffers(_drawCmd, 0, 2, vertexBuffers, offsets);
            _vk.CmdDrawIndexed(_drawCmd, (uint)_indexCount, 1, 0, 0, 0);
            drawn++;
        }
        return drawn;
    }

    /// <summary>The quad every particle is drawn from: four corners, made once.</summary>
    private uint _weatherQuad;

    public int DrawSky(in SkyUniforms sky)
    {
        if (sky.Enabled <= 0f || !_renderingOpen || _skyPipeline.Handle == 0) return 0;

        var push = new SkyPushBlock
        {
            Forward = new Vector4(sky.ForwardX, sky.ForwardY, sky.ForwardZ, sky.Daylight),
            Right = new Vector4(sky.RightX, sky.RightY, sky.RightZ, sky.Haze),
            Up = new Vector4(sky.UpX, sky.UpY, sky.UpZ, sky.SunDisc),
            Sun = new Vector4(sky.SunX, sky.SunY, sky.SunZ, 0f),
        };

        _vk.CmdBindPipeline(_drawCmd, PipelineBindPoint.Graphics, _skyPipeline);
        // No descriptor sets and no vertex buffer: this layout declares neither, and the
        // triangle is built from the vertex index.
        _vk.CmdPushConstants(_drawCmd, _skyLayout,
            ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit, 0, SkyPushBytes, &push);
        _vk.CmdDraw(_drawCmd, 3, 1, 0, 0);
        return 1;
    }

    public int DrawWeather(in WeatherUniforms weather)
    {
        var count = (int)weather.Count;
        if (count <= 0 || !_renderingOpen || _weatherPipeline.Handle == 0) return 0;

        if (_weatherQuad == 0)
            _weatherQuad = CreateVertexBuffer(TileRidge.Rendering.WeatherShaders.QuadCorners);
        if (!_buffers.TryGetValue(_weatherQuad, out var quad)) return 0;

        var push = new WeatherPushBlock
        {
            ViewProj = weather.ViewProjection,
            Box0 = new Vector4(weather.BoxOriginX, weather.BoxOriginY, weather.BoxOriginZ, weather.HalfWidthNdcX),
            BoxSize = new Vector4(weather.BoxSizeX, weather.BoxSizeY, weather.BoxSizeZ, weather.HalfWidthNdcY),
            Phase = new Vector4(weather.PhaseX, weather.PhaseY, weather.PhaseZ, weather.Brightness),
            Along = new Vector4(weather.AlongX, weather.AlongY, weather.AlongZ, weather.Count),
        };

        _vk.CmdBindPipeline(_drawCmd, PipelineBindPoint.Graphics, _weatherPipeline);
        // No descriptor sets at all: this layout declares none, so there is nothing to bind.
        _vk.CmdPushConstants(_drawCmd, _weatherLayout,
            ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit, 0, WeatherPushBytes, &push);

        var buffers = stackalloc Silk.NET.Vulkan.Buffer[1] { quad.Handle };
        var offsets = stackalloc ulong[1] { 0 };
        _vk.CmdBindVertexBuffers(_drawCmd, 0, 1, buffers, offsets);
        _vk.CmdDraw(_drawCmd, 6, (uint)count, 0, 0);
        return count;
    }

    public int DrawScene(in SceneFrameUniforms frame, ReadOnlySpan<SceneDrawRecord> draws)
    {
        if (draws.Length == 0 || !_renderingOpen) return 0;

        var push = new ScenePushBlock
        {
            ViewProj = frame.ViewProjection,
            Anchor = new Vector4(frame.AnchorX, frame.AnchorY, frame.UnitsPerMetre, frame.GroundUnitsPerMetre),
            Light = new Vector4(frame.LightX, frame.LightY, frame.LightZ, frame.BaseShadeMetres),
            Fade = new Vector4(frame.FadeStart, frame.FadeEnd, frame.Daylight, FacadeDetail),
            // The offset is along the surface normal here, so it is a horizontal step out of a
            // wall rather than a lift off the ground, and it has to stay well under the gap
            // between neighbouring buildings or a tower stops shadowing the one beside it.
            // w was the push block's one spare float. It carries whether the lamps on the map
            // may brighten this pass, which has to be per pass rather than frame-wide: the
            // marker and shape passes switch them off, and the buffer the other frame-wide
            // values live in is shared by every pass of the frame.
            Shadow = new Vector4(ShadowsThisFrame && frame.ReceivesShadows > 0f ? _shadowStrength : 0f,
                                 SceneShadowOffsetMetres * MathF.Max(frame.UnitsPerMetre, 1e-6f),
                                 frame.FadeEnd * 1.5f, frame.LitByLamps),
        };
        // Whether to colour by style rides in the first palette entry's unused w, rather than
        // costing another binding or the one spare float in a push block already at the limit.
        var extras = (float*)_stylePaletteUbo.Mapped;
        extras[3] = frame.StyleColouring;
        // The two vec4 after the palette: where the eye is with the reflection strength, and
        // the colour behind the map. In the buffer rather than the push block, which is full.
        extras[32] = frame.EyeX; extras[33] = frame.EyeY; extras[34] = frame.EyeZ;
        extras[35] = frame.Reflections;
        extras[36] = frame.SkyR; extras[37] = frame.SkyG; extras[38] = frame.SkyB;
        // w was this vec4's spare float. It carries how far a reflection off glass is the sky's
        // own colour rather than the approximation built from the backdrop.
        extras[39] = frame.SkyStrength;
        // One more vec4, after the lights: where the sun really is, and how dusty its sky is.
        extras[SkySunFloat + 0] = frame.SunX;
        extras[SkySunFloat + 1] = frame.SunY;
        extras[SkySunFloat + 2] = frame.SunZ;
        extras[SkySunFloat + 3] = frame.SkyHaze;

        var solidPipeline = ShadowsThisFrame ? _scenePipelineRt : _scenePipeline;
        var glassPipeline = ShadowsThisFrame ? _sceneGlassPipelineRt : _sceneGlassPipeline;
        if (glassPipeline.Handle == 0) glassPipeline = solidPipeline;
        var boundGlass = false;
        _vk.CmdBindPipeline(_drawCmd, PipelineBindPoint.Graphics, solidPipeline);
        // Bound again for this layout. The tile pass bound the same set, but the two layouts
        // declare different push-constant ranges and so are not compatible for set 0.
        var frameSet = _tileFrameSet;
        _vk.CmdBindDescriptorSets(_drawCmd, PipelineBindPoint.Graphics, _sceneLayout, 0, 1, &frameSet, 0, null);
        _vk.CmdPushConstants(_drawCmd, _sceneLayout,
            ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit, 0, ScenePushBytes, &push);

        var sceneBuffers = stackalloc Silk.NET.Vulkan.Buffer[2];
        var sceneOffsets = stackalloc ulong[2] { 0, 0 };

        int drawn = 0;
        foreach (ref readonly var d in draws)
        {
            if (d.InstanceCount <= 0 || !_meshes.TryGetValue(d.Mesh, out var mesh)) continue;
            if (!_buffers.TryGetValue(d.InstanceBuffer, out var instances)) continue;

            // For this frame, not the next one. The top-level structure is built in EndFrame
            // into the setup buffer, which is submitted ahead of the drawing, so a tile
            // collected here is already an occluder for the very frame that draws it. Checked:
            // switching shadows on over a settled city needs exactly one frame.
            CollectBuildingOccluder(d, frame);

            // Depth write and back-face culling are pipeline state here, not a pair of calls, so
            // a see-through draw means a second pipeline rather than a flag. Bound only when the
            // kind of draw changes, which for a map is once or twice a frame.
            if (d.Translucent != boundGlass)
            {
                boundGlass = d.Translucent;
                _vk.CmdBindPipeline(_drawCmd, PipelineBindPoint.Graphics,
                    boundGlass ? glassPipeline : solidPipeline);
            }

            sceneBuffers[0] = mesh.Vertices.Handle;
            sceneBuffers[1] = instances.Handle;
            _vk.CmdBindVertexBuffers(_drawCmd, 0, 2, sceneBuffers, sceneOffsets);
            _vk.CmdBindIndexBuffer(_drawCmd, mesh.Indices.Handle, 0, IndexType.Uint32);
            _vk.CmdDrawIndexed(_drawCmd, (uint)mesh.IndexCount, (uint)d.InstanceCount, 0, 0, 0);
            drawn += d.InstanceCount;
        }
        return drawn;
    }
}
