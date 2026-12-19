using System.Numerics;
using Silk.NET.OpenGL;
using MapGl.Rendering;
using MapGl.Scene;
using MapGl.Terrain;

namespace MapGl.Gl;

/// <summary>
/// The desktop backend: real OpenGL through Silk.NET, for WGL on Windows and ANGLE under Avalonia.
///
/// Here a GL call is a direct function-pointer call, so the per-tile loop stays in C#. The browser
/// backend implements the same interface by handing the whole list to JavaScript instead.
/// </summary>
public sealed class SilkGlDevice : IGlDevice
{
    private readonly GL _gl;
    private ShaderProgram? _program;
    private TerrainGrid? _grid;
    private uint _vao, _gridVbo, _ebo, _flatHeights, _blankOverlay;
    private uint _gridAttrib, _terrainAttrib;
    private int _indexCount;
    private int _locRect, _locColorUv, _locOverlayUv, _locHeight, _locSkirt, _locBase;

    // Solid models share one program and one VAO; the mesh and instance buffers are rebound per
    // draw, which is a handful of calls for a handful of meshes.
    private ShaderProgram? _sceneProgram;
    private uint _sceneVao;
    private readonly Dictionary<uint, (uint Vbo, uint Ebo, int IndexCount)> _meshes = new();
    private uint _nextMesh = 1;

    public GlCapabilities Capabilities { get; }

    public SilkGlDevice(GL gl)
    {
        _gl = gl;
        Capabilities = GlCapabilities.Query(gl);
    }

    public int QueryDepthBits(int framebuffer) => GlCapabilities.QueryDepthBits(_gl, framebuffer);

    public unsafe void CreateResources(TerrainGrid grid)
    {
        _grid = grid;
        _program = new ShaderProgram(_gl, Capabilities, TileShaders.Vertex, TileShaders.Fragment);

        _vao = _gl.GenVertexArray();
        _gl.BindVertexArray(_vao);

        _gridVbo = _gl.GenBuffer();
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _gridVbo);
        fixed (float* p = grid.Vertices)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(grid.Vertices.Length * sizeof(float)), p, BufferUsageARB.StaticDraw);
        _gridAttrib = (uint)_gl.GetAttribLocation(_program.Handle, "aGrid");
        _gl.EnableVertexAttribArray(_gridAttrib);
        _gl.VertexAttribPointer(_gridAttrib, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), (void*)0);

        _ebo = _gl.GenBuffer();
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _ebo);
        fixed (ushort* p = grid.Indices)
            _gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(grid.Indices.Length * sizeof(ushort)), p, BufferUsageARB.StaticDraw);
        _indexCount = grid.Indices.Length;

        _terrainAttrib = (uint)_gl.GetAttribLocation(_program.Handle, "aTerrain");
        _gl.EnableVertexAttribArray(_terrainAttrib);

        _flatHeights = _gl.GenBuffer();
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _flatHeights);
        var zeros = new float[grid.VertexCount * TerrainGrid.Stride];
        fixed (float* p = zeros)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(zeros.Length * sizeof(float)), p, BufferUsageARB.StaticDraw);

        // A tile with no overlay still samples uOverlay, so give it something harmless rather
        // than branching in the shader or leaving whatever texture was last bound.
        _blankOverlay = _gl.GenTexture();
        _gl.BindTexture(TextureTarget.Texture2D, _blankOverlay);
        var clear = new byte[4];
        fixed (byte* p = clear)
            _gl.TexImage2D(TextureTarget.Texture2D, 0, (int)InternalFormat.Rgba8, 1, 1, 0,
                PixelFormat.Rgba, PixelType.UnsignedByte, p);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.Nearest);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Nearest);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);

        _gl.BindVertexArray(0);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);

        _sceneProgram = new ShaderProgram(_gl, Capabilities, SceneShaders.Vertex, SceneShaders.Fragment);
        _sceneVao = _gl.GenVertexArray();

        _locRect = _program.Uniform("uTileRect");
        _locColorUv = _program.Uniform("uColorUv");
        _locOverlayUv = _program.Uniform("uOverlayUv");
        _locHeight = _program.Uniform("uUnitsPerMetre");
        _locSkirt = _program.Uniform("uSkirtDepth");
        _locBase = _program.Uniform("uBaseHeight");
    }

    public void BeginFrame(int framebuffer, int pixelWidth, int pixelHeight, float r, float g, float b, float a)
    {
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)framebuffer);
        _gl.Viewport(0, 0, (uint)Math.Max(pixelWidth, 1), (uint)Math.Max(pixelHeight, 1));
        _gl.ClearColor(r, g, b, a);
        _gl.Clear((uint)(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit));
    }

    public unsafe uint CreateTexture(int width, int height, ReadOnlySpan<byte> rgba)
    {
        var tex = _gl.GenTexture();
        _gl.BindTexture(TextureTarget.Texture2D, tex);

        fixed (byte* p = rgba)
            _gl.TexImage2D(TextureTarget.Texture2D, 0, (int)InternalFormat.Rgba8,
                (uint)width, (uint)height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, p);

        // Clamp to edge, or the wrap seam shows as a bright line along every tile border.
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)GLEnum.ClampToEdge);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)GLEnum.ClampToEdge);
        // Mipmaps matter most when tilted: distant tiles are minified hard and shimmer without them.
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)GLEnum.LinearMipmapLinear);
        _gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)GLEnum.Linear);
        _gl.GenerateMipmap(TextureTarget.Texture2D);

        if (Capabilities.SupportsAnisotropy)
        {
            // Anisotropic filtering is what keeps ground texture legible at a shallow angle.
            var level = Math.Min(8f, Capabilities.MaxAnisotropy);
            _gl.TexParameter(TextureTarget.Texture2D, (TextureParameterName)0x84FE /* TEXTURE_MAX_ANISOTROPY */, level);
        }

        _gl.BindTexture(TextureTarget.Texture2D, 0);
        return tex;
    }

    public void DeleteTexture(uint handle) => _gl.DeleteTexture(handle);

    public unsafe uint CreateVertexBuffer(ReadOnlySpan<float> data)
    {
        var buf = _gl.GenBuffer();
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, buf);
        fixed (float* p = data)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(data.Length * sizeof(float)), p, BufferUsageARB.DynamicDraw);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        return buf;
    }

    public unsafe void UpdateVertexBuffer(uint handle, ReadOnlySpan<float> data)
    {
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, handle);
        fixed (float* p = data)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(data.Length * sizeof(float)), p, BufferUsageARB.DynamicDraw);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    public void DeleteVertexBuffer(uint handle) => _gl.DeleteBuffer(handle);

    public unsafe int DrawTiles(in TileFrameUniforms frame, ReadOnlySpan<TileDrawRecord> tiles)
    {
        if (_program is null || tiles.Length == 0) return 0;

        // Terrain self-occludes, so ordering alone cannot decide visibility any more.
        _gl.Enable(EnableCap.DepthTest);
        _gl.DepthFunc(DepthFunction.Lequal);
        _gl.DepthMask(true);
        _gl.Enable(EnableCap.Blend);
        _gl.BlendFuncSeparate(
            BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha,
            BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        _gl.Disable(EnableCap.CullFace);   // skirts are visible from either side

        _program.Use();
        _gl.BindVertexArray(_vao);
        _gl.Uniform1(_program.Uniform("uTexture"), 0);
        _gl.Uniform1(_program.Uniform("uOverlay"), 1);
        _gl.Uniform1(_program.Uniform("uOpacity"), frame.Opacity);
        _gl.Uniform1(_program.Uniform("uOverlayOpacity"), frame.OverlayOpacity);
        _gl.Uniform1(_program.Uniform("uHillshade"), frame.Hillshade);
        _gl.Uniform3(_program.Uniform("uLightDir"), frame.LightX, frame.LightY, frame.LightZ);
        _gl.Uniform1(_program.Uniform("uFadeStart"), frame.FadeStart);
        _gl.Uniform1(_program.Uniform("uFadeEnd"), frame.FadeEnd);

        var m = frame.ViewProjection;
        _gl.UniformMatrix4(_program.Uniform("uViewProj"), 1, false, (float*)&m);

        int drawn = 0;
        foreach (ref readonly var d in tiles)
        {
            if (d.Texture == 0) continue;

            _gl.ActiveTexture(TextureUnit.Texture0);
            _gl.BindTexture(TextureTarget.Texture2D, d.Texture);
            _gl.ActiveTexture(TextureUnit.Texture1);
            _gl.BindTexture(TextureTarget.Texture2D, d.Overlay == 0 ? _blankOverlay : d.Overlay);

            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, d.HeightBuffer == 0 ? _flatHeights : d.HeightBuffer);
            _gl.VertexAttribPointer(_terrainAttrib, TerrainGrid.Stride, VertexAttribPointerType.Float, false,
                TerrainGrid.Stride * sizeof(float), (void*)0);

            _gl.Uniform4(_locRect, d.RectX, d.RectY, d.RectW, d.RectH);
            _gl.Uniform3(_locColorUv, d.ColorScale, d.ColorU0, d.ColorV0);
            _gl.Uniform3(_locOverlayUv, d.OverlayScale, d.OverlayU0, d.OverlayV0);
            _gl.Uniform1(_locHeight, d.UnitsPerMetre);
            _gl.Uniform1(_locSkirt, d.SkirtDepthMetres);
            _gl.Uniform1(_locBase, d.BaseHeightMetres);

            _gl.DrawElements(PrimitiveType.Triangles, (uint)_indexCount, DrawElementsType.UnsignedShort, (void*)0);
            drawn++;
        }

        _gl.BindVertexArray(0);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
        _gl.ActiveTexture(TextureUnit.Texture0);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        return drawn;
    }

    public unsafe uint CreateMesh(ReadOnlySpan<float> positionsAndNormals, ReadOnlySpan<uint> indices)
    {
        var vbo = _gl.GenBuffer();
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, vbo);
        fixed (float* p = positionsAndNormals)
            _gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(positionsAndNormals.Length * sizeof(float)), p, BufferUsageARB.StaticDraw);

        var ebo = _gl.GenBuffer();
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, ebo);
        fixed (uint* p = indices)
            _gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(indices.Length * sizeof(uint)), p, BufferUsageARB.StaticDraw);

        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, 0);

        var handle = _nextMesh++;
        _meshes[handle] = (vbo, ebo, indices.Length);
        return handle;
    }

    public void DeleteMesh(uint handle)
    {
        if (!_meshes.Remove(handle, out var m)) return;
        _gl.DeleteBuffer(m.Vbo);
        _gl.DeleteBuffer(m.Ebo);
    }

    public unsafe uint CreateInstanceBuffer(ReadOnlySpan<SceneInstance> instances)
    {
        var buf = _gl.GenBuffer();
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, buf);
        fixed (SceneInstance* p = instances)
            _gl.BufferData(BufferTargetARB.ArrayBuffer,
                (nuint)(instances.Length * sizeof(SceneInstance)), p, BufferUsageARB.DynamicDraw);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        return buf;
    }

    public unsafe void UpdateInstanceBuffer(uint handle, ReadOnlySpan<SceneInstance> instances)
    {
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, handle);
        fixed (SceneInstance* p = instances)
            _gl.BufferData(BufferTargetARB.ArrayBuffer,
                (nuint)(instances.Length * sizeof(SceneInstance)), p, BufferUsageARB.DynamicDraw);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    public void DeleteInstanceBuffer(uint handle) => _gl.DeleteBuffer(handle);

    public unsafe int DrawScene(in SceneFrameUniforms frame, ReadOnlySpan<SceneDrawRecord> draws)
    {
        if (_sceneProgram is null || draws.Length == 0) return 0;

        _gl.Enable(EnableCap.DepthTest);
        _gl.DepthFunc(DepthFunction.Lequal);
        _gl.DepthMask(true);
        _gl.Enable(EnableCap.Blend);
        _gl.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha,
                              BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        // Solids, unlike the terrain skirts, have an inside that should never be drawn.
        _gl.Enable(EnableCap.CullFace);
        _gl.CullFace(TriangleFace.Back);
        _gl.FrontFace(FrontFaceDirection.Ccw);

        _sceneProgram.Use();
        _gl.BindVertexArray(_sceneVao);

        var m = frame.ViewProjection;
        _gl.UniformMatrix4(_sceneProgram.Uniform("uViewProj"), 1, false, (float*)&m);
        _gl.Uniform2(_sceneProgram.Uniform("uAnchor"), frame.AnchorX, frame.AnchorY);
        _gl.Uniform1(_sceneProgram.Uniform("uUnitsPerMetre"), frame.UnitsPerMetre);
        _gl.Uniform1(_sceneProgram.Uniform("uGroundUnitsPerMetre"), frame.GroundUnitsPerMetre);
        _gl.Uniform3(_sceneProgram.Uniform("uLightDir"), frame.LightX, frame.LightY, frame.LightZ);
        _gl.Uniform1(_sceneProgram.Uniform("uFadeStart"), frame.FadeStart);
        _gl.Uniform1(_sceneProgram.Uniform("uFadeEnd"), frame.FadeEnd);
        _gl.Uniform1(_sceneProgram.Uniform("uBaseShadeMetres"), frame.BaseShadeMetres);

        var aPos = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "aPos");
        var aNormal = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "aNormal");
        var aGround = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "aGround");
        var iPos = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "iPos");
        var iYaw = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "iYaw");
        var iScale = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "iScale");
        var iColor = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "iColor");

        int drawn = 0;
        foreach (ref readonly var d in draws)
        {
            if (d.InstanceCount <= 0 || !_meshes.TryGetValue(d.Mesh, out var mesh)) continue;

            const uint meshStride = MeshBuilder.Stride * sizeof(float);
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, mesh.Vbo);
            _gl.EnableVertexAttribArray(aPos);
            _gl.VertexAttribPointer(aPos, 3, VertexAttribPointerType.Float, false, meshStride, (void*)0);
            _gl.EnableVertexAttribArray(aNormal);
            _gl.VertexAttribPointer(aNormal, 3, VertexAttribPointerType.Float, false, meshStride, (void*)(3 * sizeof(float)));
            _gl.EnableVertexAttribArray(aGround);
            _gl.VertexAttribPointer(aGround, 1, VertexAttribPointerType.Float, false, meshStride, (void*)(6 * sizeof(float)));
            _gl.VertexAttribDivisor(aPos, 0);
            _gl.VertexAttribDivisor(aNormal, 0);
            _gl.VertexAttribDivisor(aGround, 0);

            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, d.InstanceBuffer);
            int stride = sizeof(SceneInstance);
            _gl.EnableVertexAttribArray(iPos);
            _gl.VertexAttribPointer(iPos, 3, VertexAttribPointerType.Float, false, (uint)stride, (void*)0);
            _gl.VertexAttribDivisor(iPos, 1);
            _gl.EnableVertexAttribArray(iYaw);
            _gl.VertexAttribPointer(iYaw, 1, VertexAttribPointerType.Float, false, (uint)stride, (void*)(3 * sizeof(float)));
            _gl.VertexAttribDivisor(iYaw, 1);
            _gl.EnableVertexAttribArray(iScale);
            _gl.VertexAttribPointer(iScale, 1, VertexAttribPointerType.Float, false, (uint)stride, (void*)(4 * sizeof(float)));
            _gl.VertexAttribDivisor(iScale, 1);
            _gl.EnableVertexAttribArray(iColor);
            _gl.VertexAttribPointer(iColor, 3, VertexAttribPointerType.Float, false, (uint)stride, (void*)(5 * sizeof(float)));
            _gl.VertexAttribDivisor(iColor, 1);

            _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, mesh.Ebo);
            _gl.DrawElementsInstanced(PrimitiveType.Triangles, (uint)mesh.IndexCount,
                DrawElementsType.UnsignedInt, (void*)0, (uint)d.InstanceCount);
            drawn += d.InstanceCount;
        }

        _gl.Disable(EnableCap.CullFace);
        _gl.BindVertexArray(0);
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, 0);
        return drawn;
    }

    public void Forget()
    {
        _program = null;
        _sceneProgram = null;
        _meshes.Clear();
        _sceneVao = 0;
        _vao = _gridVbo = _ebo = _flatHeights = _blankOverlay = 0;
    }

    public void Dispose()
    {
        if (_vao != 0) _gl.DeleteVertexArray(_vao);
        if (_gridVbo != 0) _gl.DeleteBuffer(_gridVbo);
        if (_ebo != 0) _gl.DeleteBuffer(_ebo);
        if (_flatHeights != 0) _gl.DeleteBuffer(_flatHeights);
        if (_blankOverlay != 0) _gl.DeleteTexture(_blankOverlay);
        foreach (var m in _meshes.Values) { _gl.DeleteBuffer(m.Vbo); _gl.DeleteBuffer(m.Ebo); }
        if (_sceneVao != 0) _gl.DeleteVertexArray(_sceneVao);
        _sceneProgram?.Dispose();
        _program?.Dispose();
        Forget();
    }
}
