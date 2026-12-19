using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using MapGl.Gl;
using MapGl.Rendering;
using MapGl.Terrain;

namespace MapGl.Web;

/// <summary>
/// The browser backend: WebGL2 through JavaScript interop.
///
/// WebGL2 is GLES 3.0, so the shader text is the one the desktop uses — only the way the calls
/// get there differs. The whole per-frame draw list crosses into JavaScript as one block of
/// bytes, because a crossing costs about 4.6 microseconds and a tilted frame touches thousands
/// of GL calls. See docs/web-spikes.md.
/// </summary>
public sealed class WebGlDevice : IGlDevice
{
    private bool _disposed;

    private WebGlDevice(GlCapabilities capabilities) => Capabilities = capabilities;

    public GlCapabilities Capabilities { get; }

    /// <summary>
    /// Attaches to a canvas already in the page and reads back what the browser actually gave us.
    /// Returns null when the browser has no WebGL2, which is the one case a host must handle.
    /// </summary>
    public static async Task<WebGlDevice?> CreateAsync(string canvasId, string? moduleUrl = null)
    {
        await JSHost.ImportAsync(WebGlInterop.Module, moduleUrl ?? ModulePath.Of("mapgl-webgl.js"));
        if (WebGlInterop.Init(canvasId) == 0) return null;

        const int Version = 0x1F02, Renderer = 0x1F01, Vendor = 0x1F00;
        const int ShadingLanguageVersion = 0x8B8C, MaxTextureSize = 0x0D33;

        var version = WebGlInterop.GetParam(Version);
        return new WebGlDevice(new GlCapabilities(
            Version: version,
            Renderer: WebGlInterop.GetParam(Renderer),
            Vendor: WebGlInterop.GetParam(Vendor),
            ShadingLanguageVersion: WebGlInterop.GetParam(ShadingLanguageVersion),
            // Chrome reports "WebGL 2.0 (OpenGL ES 3.0 Chromium)", so the shared GLES test holds
            // and the shader gets the "#version 300 es" header the desktop uses under ANGLE.
            IsGles: version.Contains("OpenGL ES", StringComparison.OrdinalIgnoreCase),
            // WebGL2 has no MAJOR_VERSION query; the context is GLES 3.0 by definition.
            MajorVersion: 3,
            MinorVersion: 0,
            MaxTextureSize: WebGlInterop.GetParamInt(MaxTextureSize),
            MaxAnisotropy: (float)WebGlInterop.MaxAnisotropy()));
    }

    public int QueryDepthBits(int framebuffer) => WebGlInterop.DepthBits();

    public void CreateResources(TerrainGrid grid)
    {
        var header = Capabilities.ShaderHeader;
        WebGlInterop.CreateResources(
            header + TileShaders.Vertex,
            header + TileShaders.Fragment,
            MemoryMarshal.AsBytes(grid.Vertices.AsSpan()),
            MemoryMarshal.AsBytes(grid.Indices.AsSpan()),
            TerrainGrid.Stride);
    }

    /// <summary>The canvas is the drawing surface, so the host's framebuffer id is not used.</summary>
    public void BeginFrame(int framebuffer, int pixelWidth, int pixelHeight, float r, float g, float b, float a) =>
        WebGlInterop.BeginFrame(Math.Max(pixelWidth, 1), Math.Max(pixelHeight, 1), r, g, b, a);

    public uint CreateTexture(int width, int height, ReadOnlySpan<byte> rgba) =>
        (uint)WebGlInterop.CreateTexture(width, height, AsWritable(rgba));

    public void DeleteTexture(uint handle) => WebGlInterop.DeleteTexture((int)handle);

    public uint CreateVertexBuffer(ReadOnlySpan<float> data) =>
        (uint)WebGlInterop.CreateBuffer(AsWritable(MemoryMarshal.AsBytes(data)));

    public void UpdateVertexBuffer(uint handle, ReadOnlySpan<float> data) =>
        WebGlInterop.UpdateBuffer((int)handle, AsWritable(MemoryMarshal.AsBytes(data)));

    public void DeleteVertexBuffer(uint handle) => WebGlInterop.DeleteBuffer((int)handle);

    public int DrawTiles(in TileFrameUniforms frame, ReadOnlySpan<TileDrawRecord> tiles)
    {
        if (tiles.Length == 0) return 0;
        var f = frame;
        var frameBytes = MemoryMarshal.AsBytes(new Span<TileFrameUniforms>(ref f));
        return WebGlInterop.DrawTiles(frameBytes, AsWritable(MemoryMarshal.AsBytes(tiles)), tiles.Length);
    }

    public uint CreateMesh(ReadOnlySpan<float> positionsAndNormals, ReadOnlySpan<uint> indices)
    {
        EnsureSceneProgram();
        return (uint)WebGlInterop.CreateMesh(
            AsWritable(MemoryMarshal.AsBytes(positionsAndNormals)),
            AsWritable(MemoryMarshal.AsBytes(indices)),
            indices.Length);
    }

    public void DeleteMesh(uint handle) => WebGlInterop.DeleteMesh((int)handle);

    public uint CreateInstanceBuffer(ReadOnlySpan<SceneInstance> instances) =>
        (uint)WebGlInterop.CreateInstances(AsWritable(MemoryMarshal.AsBytes(instances)));

    public void UpdateInstanceBuffer(uint handle, ReadOnlySpan<SceneInstance> instances) =>
        WebGlInterop.UpdateInstances((int)handle, AsWritable(MemoryMarshal.AsBytes(instances)));

    public void DeleteInstanceBuffer(uint handle) => WebGlInterop.DeleteInstances((int)handle);

    public int DrawScene(in SceneFrameUniforms frame, ReadOnlySpan<SceneDrawRecord> draws)
    {
        if (draws.Length == 0) return 0;
        EnsureSceneProgram();
        var f = frame;
        var frameBytes = MemoryMarshal.AsBytes(new Span<SceneFrameUniforms>(ref f));
        return WebGlInterop.DrawScene(frameBytes, AsWritable(MemoryMarshal.AsBytes(draws)), draws.Length);
    }

    private bool _sceneReady;

    /// <summary>
    /// The solid-model program is built the first time something needs it, so a page with no
    /// city never pays for compiling it.
    /// </summary>
    private void EnsureSceneProgram()
    {
        if (_sceneReady) return;
        _sceneReady = true;
        var header = Capabilities.ShaderHeader;
        WebGlInterop.CreateSceneProgram(header + SceneShaders.Vertex, header + SceneShaders.Fragment);
    }

    public void Forget() { }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        WebGlInterop.Dispose();
    }

    /// <summary>
    /// MemoryView marshalling takes a writable span. Nothing on the JS side writes back — it
    /// copies with slice() — so handing over a mutable view of read-only data is safe here.
    /// </summary>
    private static unsafe Span<byte> AsWritable(ReadOnlySpan<byte> data) =>
        new(Unsafe.AsPointer(ref MemoryMarshal.GetReference(data)), data.Length);
}
