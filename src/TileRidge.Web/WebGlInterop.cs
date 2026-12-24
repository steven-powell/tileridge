using System.Runtime.InteropServices.JavaScript;

namespace TileRidge.Web;

/// <summary>
/// The raw bridge to <c>tileridge-webgl.js</c>.
///
/// Spans marshalled as <see cref="JSType.MemoryView"/> arrive in JavaScript as a .NET proxy
/// object rather than a typed array. Passing one straight to a WebGL call is accepted silently
/// and uploads the right number of *zero* bytes, which then surfaces far away as an
/// INVALID_OPERATION on a draw, or as a frame that renders nothing at all. The JS side calls
/// <c>.slice()</c> on every one of these. See docs/web-spikes.md.
/// </summary>
internal static partial class WebGlInterop
{
    internal const string Module = "tileridge-webgl";

    [JSImport("init", Module)] internal static partial int Init(string canvasId);
    [JSImport("getParam", Module)] internal static partial string GetParam(int parameter);
    [JSImport("getParamInt", Module)] internal static partial int GetParamInt(int parameter);
    [JSImport("maxAnisotropy", Module)] internal static partial double MaxAnisotropy();
    [JSImport("depthBits", Module)] internal static partial int DepthBits();
    [JSImport("extensions", Module)] internal static partial string Extensions();
    [JSImport("applyGpu", Module)] internal static partial int ApplyGpu(int samples, double anisotropy, bool timing);
    [JSImport("gpuState", Module)] internal static partial string GpuState();
    /// <summary>Ends the frame and returns non-zero when another frame is needed.</summary>
    [JSImport("endFrame", Module)] internal static partial int EndFrame();

    [JSImport("createResources", Module)]
    internal static partial int CreateResources(string vertexSource, string fragmentSource,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> gridData,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> indexData,
        int terrainStride);

    [JSImport("createTexture", Module)]
    internal static partial int CreateTexture(int width, int height,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> pixels);
    [JSImport("deleteTexture", Module)] internal static partial void DeleteTexture(int handle);

    [JSImport("createBuffer", Module)]
    internal static partial int CreateBuffer([JSMarshalAs<JSType.MemoryView>] Span<byte> data);
    [JSImport("updateBuffer", Module)]
    internal static partial void UpdateBuffer(int handle, [JSMarshalAs<JSType.MemoryView>] Span<byte> data);
    [JSImport("deleteBuffer", Module)] internal static partial void DeleteBuffer(int handle);

    [JSImport("beginFrame", Module)]
    internal static partial void BeginFrame(int pixelWidth, int pixelHeight, float r, float g, float b, float a);

    [JSImport("drawTiles", Module)]
    internal static partial int DrawTiles(
        [JSMarshalAs<JSType.MemoryView>] Span<byte> frame,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> tiles,
        int count);

    [JSImport("createMesh", Module)]
    internal static partial int CreateMesh([JSMarshalAs<JSType.MemoryView>] Span<byte> vertices,
                                           [JSMarshalAs<JSType.MemoryView>] Span<byte> indices,
                                           int indexCount);
    [JSImport("deleteMesh", Module)] internal static partial void DeleteMesh(int handle);

    [JSImport("createInstances", Module)]
    internal static partial int CreateInstances([JSMarshalAs<JSType.MemoryView>] Span<byte> data);
    [JSImport("updateInstances", Module)]
    internal static partial void UpdateInstances(int handle, [JSMarshalAs<JSType.MemoryView>] Span<byte> data);
    [JSImport("deleteInstances", Module)] internal static partial void DeleteInstances(int handle);

    [JSImport("createWeatherProgram", Module)]
    internal static partial void CreateWeatherProgram(
        string vertexSource, string fragmentSource,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> quad);

    [JSImport("createSkyProgram", Module)]
    internal static partial void CreateSkyProgram(string vertexSource, string fragmentSource);

    [JSImport("drawSky", Module)]
    internal static partial int DrawSky([JSMarshalAs<JSType.MemoryView>] Span<byte> sky);

    [JSImport("drawWeather", Module)]
    internal static partial int DrawWeather(
        [JSMarshalAs<JSType.MemoryView>] Span<byte> weather, int count);

    [JSImport("drawScene", Module)]
    internal static partial int DrawScene(
        [JSMarshalAs<JSType.MemoryView>] Span<byte> frame,
        [JSMarshalAs<JSType.MemoryView>] Span<byte> draws,
        int count);

    // Bytes rather than floats: the interop generator marshals a MemoryView of bytes and
    // nothing else, so the reinterpreting happens on the JavaScript side.
    [JSImport("setFacadeDetail", Module)]
    internal static partial void SetFacadeDetail(double strength);

    [JSImport("setLights", Module)]
    internal static partial void SetLights([JSMarshalAs<JSType.MemoryView>] Span<byte> lights, int count);

    [JSImport("setStylePalette", Module)]
    internal static partial void SetStylePalette([JSMarshalAs<JSType.MemoryView>] Span<byte> rgb);

    [JSImport("createSceneProgram", Module)]
    internal static partial int CreateSceneProgram(string vertexSource, string fragmentSource);

    [JSImport("dispose", Module)] internal static partial void Dispose();
}
