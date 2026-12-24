using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using TileRidge.Gl;
using TileRidge.Rendering;
using TileRidge.Terrain;

namespace TileRidge.Web;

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
        await JSHost.ImportAsync(WebGlInterop.Module, moduleUrl ?? ModulePath.Of("tileridge-webgl.js"));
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
            MaxAnisotropy: (float)WebGlInterop.MaxAnisotropy())
        {
            // WebGL spells its extensions without the GL_ prefix, so the shared capability tests
            // look for both spellings rather than assuming the desktop's.
            Extensions = new HashSet<string>(
                WebGlInterop.Extensions().Split(' ', StringSplitOptions.RemoveEmptyEntries),
                StringComparer.Ordinal),
            MaxSamples = WebGlInterop.GetParamInt(0x8D57 /* MAX_SAMPLES */),
            // Read from the renderer string, which in a browser is usually masked to something
            // generic unless WEBGL_debug_renderer_info is available. Unknown is the honest and
            // the common answer here, and the settings chosen for it are the cautious ones.
            DeviceClass = GlCapabilities.ClassifyRenderer(WebGlInterop.GetParam(Renderer)),
            // The facade is in the shared fragment shader now, so every backend draws it.
            SupportsBuildingFacades = true,
        });
    }

    public int QueryDepthBits(int framebuffer) => WebGlInterop.DepthBits();

    private GpuFeatureReport _report = GpuFeatureReport.Empty;
    private double? _lastGpuMs;

    public GpuFeatureReport GpuFeatures => _report;
    public double? LastGpuMilliseconds => _lastGpuMs;

    /// <summary>No browser reports video memory, and none should — it fingerprints the machine.</summary>
    public int? FreeVideoMemoryMb => null;

    private int _appliedVersion = -1;
    private bool _needsRedraw;

    public void ApplyGpuOptions(GpuOptions options)
    {
        // Every frame calls this. In the browser each crossing into JavaScript costs about 4.6
        // microseconds and this one would make two, plus a JSON round trip and the string work
        // to parse it — per frame, for switches that are off. So: only when something changed,
        // or while GPU timing is on and the figure it reports is still moving.
        var changed = options.Version != _appliedVersion;
        if (!changed && !options.GpuTiming) return;
        _appliedVersion = options.Version;
        _lastOptions = options;

        if (changed) WebGlInterop.ApplyGpu(options.Multisampling, options.Anisotropy, options.GpuTiming);
        // Sent when it changes rather than every scene draw: each crossing into JavaScript
        // costs about 4.6 microseconds and the scene is drawn several times a frame.
        if (changed && Math.Abs(options.BuildingFacades - _facadeSent) > 0.001f)
        {
            _facadeSent = options.BuildingFacades;
            WebGlInterop.SetFacadeDetail(_facadeSent);
        }

        RefreshReport(options);
    }

    private GpuOptions _lastOptions = new();

    /// <summary>Reads back what the page actually did, rather than assuming the request took.</summary>
    private void RefreshReport(GpuOptions options)
    {
        var state = ParseGpuState(WebGlInterop.GpuState());
        // Only while timing is actually on: the page keeps its last reading, and taking it back
        // unconditionally would resurrect a figure next to "gpu timing: off".
        _lastGpuMs = state.Timing && state.GpuMs >= 0 ? state.GpuMs : null;

        _report = new GpuFeatureReport(new[]
        {
            // 1x is what "off" means, so it has to read "off" on both sides: "asked 1x, got
            // off" counts as a feature the browser refused.
            new GpuFeatureStatus("anisotropy",
                options.Anisotropy > 1f ? $"{options.Anisotropy:0.#}x" : "off",
                state.Anisotropy > 1 ? $"{state.Anisotropy:0.#}x" : "off",
                state.MaxAnisotropy <= 1 ? "browser has no EXT_texture_filter_anisotropic"
                    : options.Anisotropy > state.MaxAnisotropy ? $"browser allows at most {state.MaxAnisotropy:0.#}x" : ""),
            new GpuFeatureStatus("msaa",
                options.Multisampling > 1 ? $"{options.Multisampling}x" : "off",
                state.Samples > 1 ? $"{state.Samples}x" : "off",
                state.MsaaReason),
            new GpuFeatureStatus("gpu timing",
                options.GpuTiming ? "on" : "off",
                state.Timing ? "on" : "off",
                state.TimerReason),
            new GpuFeatureStatus("ray shadows",
                options.RayTracedShadows > 0f ? $"{options.RayTracedShadows:0.##}" : "off",
                "off",
                options.RayTracedShadows > 0f
                    ? "WebGL2 cannot trace rays; no browser graphics API can"
                    : ""),
            new GpuFeatureStatus("building facades",
                options.BuildingFacades > 0f ? $"{options.BuildingFacades:0.##}" : "off",
                options.BuildingFacades > 0f ? $"{options.BuildingFacades:0.##}" : "off",
                ""),
            new GpuFeatureStatus("vram sizing",
                options.SizeCachesFromVideoMemory ? "on" : "off",
                "off",
                options.SizeCachesFromVideoMemory ? "no browser reports video memory" : ""),
        });
    }

    /// <summary>
    /// Ends the frame and takes back the page's flags in the same crossing, rather than paying
    /// for a second one every frame to ask a question usually answered "no".
    ///
    /// Bit 2 means the page's own state changed during the frame — a multisampled framebuffer
    /// that would not build, or a resolve that failed. That has to be read back here: the report
    /// is otherwise only refreshed when a setting changes, so a mid-frame failure would leave it
    /// claiming multisampling is on over a canvas that was never resolved into.
    /// </summary>
    public void EndFrame()
    {
        var flags = WebGlInterop.EndFrame();
        _needsRedraw = (flags & 1) != 0;
        if ((flags & 2) != 0) RefreshReport(_lastOptions);
    }

    public bool TakeNeedsRedraw()
    {
        var v = _needsRedraw;
        _needsRedraw = false;
        return v;
    }

    private readonly record struct GpuState(
        double Anisotropy, double MaxAnisotropy, int Samples, int MaxSamples,
        string MsaaReason, bool Timing, string TimerReason, double GpuMs);

    /// <summary>
    /// Reads the small JSON the page reports back.
    ///
    /// Hand-parsed rather than pulled through a serializer: it is four numbers and two strings,
    /// and the browser bundle pays for every assembly it has to carry.
    /// </summary>
    private static GpuState ParseGpuState(string json)
    {
        double Num(string key, double fallback)
        {
            var i = json.IndexOf($"\"{key}\":", StringComparison.Ordinal);
            if (i < 0) return fallback;
            i += key.Length + 3;
            var end = i;
            while (end < json.Length && (char.IsDigit(json[end]) || json[end] is '.' or '-' or '+' or 'e' or 'E')) end++;
            return double.TryParse(json.AsSpan(i, end - i), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;
        }
        string Str(string key)
        {
            var i = json.IndexOf($"\"{key}\":\"", StringComparison.Ordinal);
            if (i < 0) return "";
            i += key.Length + 4;
            var end = json.IndexOf('"', i);
            return end < 0 ? "" : json[i..end];
        }
        bool Bool(string key) => json.Contains($"\"{key}\":true", StringComparison.Ordinal);

        return new GpuState(
            Num("anisotropy", 0), Num("maxAnisotropy", 0),
            (int)Num("samples", 0), (int)Num("maxSamples", 0),
            Str("msaaReason"), Bool("timing"), Str("timerReason"), Num("gpuMs", -1));
    }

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

    private bool _weatherReady;

    private bool _skyReady;

    public int DrawSky(in SkyUniforms sky)
    {
        if (sky.Enabled <= 0f) return 0;
        if (!_skyReady)
        {
            _skyReady = true;
            var header = Capabilities.ShaderHeader;
            WebGlInterop.CreateSkyProgram(header + SkyShaders.Vertex, header + SkyShaders.Fragment);
        }
        var u = sky;
        return WebGlInterop.DrawSky(MemoryMarshal.AsBytes(new Span<SkyUniforms>(ref u)));
    }

    public int DrawWeather(in WeatherUniforms weather)
    {
        var count = (int)weather.Count;
        if (count <= 0) return 0;
        if (!_weatherReady)
        {
            _weatherReady = true;
            var header = Capabilities.ShaderHeader;
            WebGlInterop.CreateWeatherProgram(
                header + WeatherShaders.Vertex, header + WeatherShaders.Fragment,
                AsWritable(MemoryMarshal.AsBytes<float>(WeatherShaders.QuadCorners)));
        }
        var w = weather;
        var bytes = MemoryMarshal.AsBytes(new Span<WeatherUniforms>(ref w));
        return WebGlInterop.DrawWeather(bytes, count);
    }

    public int DrawScene(in SceneFrameUniforms frame, ReadOnlySpan<SceneDrawRecord> draws)
    {
        if (draws.Length == 0) return 0;
        EnsureSceneProgram();
        // Sent when it changes rather than every scene draw, which happens several times a
        // frame: this is an interop crossing and the strength moves when a slider does.
        var f = frame;
        var frameBytes = MemoryMarshal.AsBytes(new Span<SceneFrameUniforms>(ref f));
        return WebGlInterop.DrawScene(frameBytes, AsWritable(MemoryMarshal.AsBytes(draws)), draws.Length);
    }

    /// <summary>Held until the scene program exists, then sent; it is set long before one does.</summary>
    private float[]? _stylePalette;

    private float _facadeSent = -1;

    /// <inheritdoc/>
    public void SetLights(ReadOnlySpan<GpuLight> lights)
    {
        // Twelve floats a light, flat, in the order the three vec4 are declared in. Packed here
        // rather than marshalled as a struct array: the interop takes a byte view and nothing
        // else, and a run of floats is the one shape both sides can agree on without a layout
        // attribute on one side and an offset table on the other.
        var count = Math.Min(lights.Length, Rendering.LightShaders.Capacity);
        var flat = new float[count * GpuLight.Floats];
        for (var i = 0; i < count; i++)
        {
            var l = lights[i];
            var at = i * GpuLight.Floats;
            flat[at + 0] = l.X;    flat[at + 1] = l.Y;    flat[at + 2] = l.Z;    flat[at + 3] = l.RangeUnits;
            flat[at + 4] = l.DirX; flat[at + 5] = l.DirY; flat[at + 6] = l.DirZ; flat[at + 7] = l.CosOuter;
            flat[at + 8] = l.R;    flat[at + 9] = l.G;    flat[at + 10] = l.B;   flat[at + 11] = l.CosInner;
        }
        WebGlInterop.SetLights(MemoryMarshal.AsBytes(flat.AsSpan()), count);
    }

    public void SetStylePalette(ReadOnlySpan<float> rgb)
    {
        _stylePalette = rgb.ToArray();
        if (_sceneReady) SendStylePalette();
    }

    private void SendStylePalette()
    {
        if (_stylePalette is null) return;
        WebGlInterop.SetStylePalette(MemoryMarshal.AsBytes(_stylePalette.AsSpan()));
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
        // Set before the program existed, so send it now that it does.
        SendStylePalette();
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
