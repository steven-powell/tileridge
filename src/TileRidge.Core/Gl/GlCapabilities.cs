using Silk.NET.OpenGL;

namespace TileRidge.Gl;

/// <summary>
/// Broadly what kind of device is drawing, which the limits alone do not say.
///
/// A software rasteriser reports 8x multisampling and 16x anisotropy as happily as a card does,
/// and will then take a second a frame delivering them. Anything choosing settings on the
/// device's behalf has to know the difference.
/// </summary>
public enum GpuClass
{
    /// <summary>Not established. Treated as a real but unremarkable GPU.</summary>
    Unknown,
    /// <summary>A CPU rasteriser: llvmpipe, SwiftShader, WARP, Microsoft Basic Render Driver.</summary>
    Software,
    /// <summary>On the same die as the processor, sharing its memory bandwidth.</summary>
    Integrated,
    /// <summary>A card of its own, with its own memory.</summary>
    Discrete,
}

/// <summary>What the host's context actually gave us. Decided at runtime, never assumed.</summary>
public sealed record GlCapabilities(
    string Version,
    string Renderer,
    string Vendor,
    string ShadingLanguageVersion,
    bool IsGles,
    int MajorVersion,
    int MinorVersion,
    int MaxTextureSize,
    float MaxAnisotropy)
{
    public bool SupportsAnisotropy => MaxAnisotropy > 1f;

    /// <summary>
    /// Extension strings this context reports, lowercase-exact as the driver spells them.
    ///
    /// Init-only with a default so a backend that cannot enumerate them — the browser asks
    /// JavaScript, which reports a different set — simply leaves it empty rather than lying.
    /// </summary>
    public IReadOnlySet<string> Extensions { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Highest sample count a multisampled renderbuffer may ask for; 0 when unknown.</summary>
    public int MaxSamples { get; init; }

    /// <summary>
    /// What kind of device this is, as well as the backend can tell.
    ///
    /// Vulkan asks the device and gets a real answer. GL and WebGL have only the renderer string,
    /// so outside Vulkan this is a reading of a name — reliable for spotting a software
    /// rasteriser, which announces itself, and a guess beyond that.
    /// </summary>
    public GpuClass DeviceClass { get; init; } = GpuClass.Unknown;

    /// <summary>
    /// Whether this device can trace a ray against an acceleration structure, for cast shadows.
    ///
    /// Vulkan with <c>VK_KHR_ray_query</c> only. No OpenGL or WebGL context can, whatever card
    /// is underneath, so the other two backends always report false.
    /// </summary>
    public bool SupportsRayQuery { get; init; }

    /// <summary>
    /// Whether this backend draws procedural building facades. A property of the backend rather
    /// than of the card: the shader exists in the Vulkan scene pass and nowhere else yet.
    /// </summary>
    public bool SupportsBuildingFacades { get; init; }

    /// <summary>
    /// Reads a GL or WebGL renderer string for the kind of device behind it.
    ///
    /// Only the software names are dependable — a rasteriser says so in its name, because it has
    /// no brand to protect. The rest is a short list of the marks a desktop card puts in its
    /// name, and anything unrecognised comes back Unknown rather than guessed at.
    /// </summary>
    public static GpuClass ClassifyRenderer(string renderer)
    {
        if (string.IsNullOrWhiteSpace(renderer)) return GpuClass.Unknown;
        var r = renderer.ToLowerInvariant();

        string[] software = ["llvmpipe", "softpipe", "swiftshader", "basic render", "warp", "mesa offscreen", "software adapter"];
        foreach (var name in software) if (r.Contains(name, StringComparison.Ordinal)) return GpuClass.Software;

        string[] integrated = ["intel(r) uhd", "intel(r) hd", "intel(r) iris", "uhd graphics", "iris xe", "vega 8", "radeon graphics", "apple m"];
        foreach (var name in integrated) if (r.Contains(name, StringComparison.Ordinal)) return GpuClass.Integrated;

        string[] discrete = ["geforce", "quadro", "radeon rx", "radeon pro", "firepro", "nvidia rtx", "arc a", "tesla"];
        foreach (var name in discrete) if (r.Contains(name, StringComparison.Ordinal)) return GpuClass.Discrete;

        return GpuClass.Unknown;
    }

    /// <summary>True when this context reports the extension, spelled exactly as GL spells it.</summary>
    public bool Has(string extension) => Extensions.Contains(extension);

    /// <summary>
    /// Multisampling needs a sample count the driver will accept and the blit to resolve.
    /// GLES 3.0 and WebGL2 both have it in core, so this is about the count, not the feature.
    /// </summary>
    public bool SupportsMultisampling => MaxSamples >= 2;

    /// <summary>
    /// GPU-side timing. Core since GL 3.3, an extension under GLES, and absent on ANGLE's
    /// D3D11 path — which is exactly why this is asked rather than assumed.
    ///
    /// Settable, like the memory query, because Vulkan times a frame with timestamp queries and
    /// has no GL version or extension to say so. A capability that under-claims is as misleading
    /// as one that over-claims: this record is what a caller reads before asking for anything.
    /// </summary>
    public bool SupportsTimerQuery
    {
        get => _timerQuery
            ?? ((!IsGles && (MajorVersion > 3 || (MajorVersion == 3 && MinorVersion >= 3)))
                || Has("GL_ARB_timer_query")
                || Has("GL_EXT_disjoint_timer_query")
                || Has("EXT_disjoint_timer_query_webgl2"));
        init => _timerQuery = value;
    }
    private readonly bool? _timerQuery;

    /// <summary>
    /// Whether the device will say how much video memory is free.
    ///
    /// Under GL that is NVIDIA's extension and nothing else: no portable query exists and no
    /// other vendor offers one. Vulkan has <c>VK_EXT_memory_budget</c> and sets this directly,
    /// which is why it can be set as well as derived — a backend that knows should not have to
    /// pretend to a GL extension to say so.
    /// </summary>
    public bool SupportsGpuMemoryInfo
    {
        get => _gpuMemoryInfo ?? Has("GL_NVX_gpu_memory_info");
        init => _gpuMemoryInfo = value;
    }
    private readonly bool? _gpuMemoryInfo;

    /// <summary>
    /// GLSL header matching this context, so one shader body serves desktop GL and GLES.
    ///
    /// The integer precision matters as much as the float one: in a GLES fragment shader int
    /// and uint default to mediump, which is allowed to be sixteen bits, and the facade's pane
    /// hash multiplies 32-bit constants. Left at the default it would give different windows
    /// in a browser from the ones on the desktop, with nothing reporting an error.
    /// </summary>
    public string ShaderHeader => IsGles
        ? "#version 300 es\nprecision highp float;\nprecision highp int;\nprecision highp sampler2D;\n"
        : "#version 330 core\n";

    /// <summary>
    /// Depth bits of the framebuffer actually being drawn into, or 0 when there is no depth buffer.
    ///
    /// <c>GL_DEPTH_BITS</c> is gone from core profiles, and the host chooses the framebuffer, so
    /// this asks the attachment directly. It matters: terrain needs depth testing, and a host that
    /// hands over a depth-less framebuffer would silently draw mountains inside out.
    /// </summary>
    public static int QueryDepthBits(GL gl, int framebuffer)
    {
        const GLEnum depthAttachmentDefault = (GLEnum)0x1801;      // GL_DEPTH
        const GLEnum depthAttachmentFbo = (GLEnum)0x8D00;          // GL_DEPTH_ATTACHMENT
        const GLEnum depthSize = (GLEnum)0x8216;                   // GL_FRAMEBUFFER_ATTACHMENT_DEPTH_SIZE (0x8213 is GREEN_SIZE)
        var attachment = framebuffer == 0 ? depthAttachmentDefault : depthAttachmentFbo;
        try
        {
            gl.GetFramebufferAttachmentParameter(GLEnum.Framebuffer, attachment, depthSize, out int bits);
            if (gl.GetError() != GLEnum.NoError) return 0;
            return bits;
        }
        catch { return 0; }
    }

    public static unsafe GlCapabilities Query(GL gl)
    {
        string Get(StringName n)
        {
            var p = gl.GetString(n);
            return p == null ? "" : new string((sbyte*)p);
        }

        var version = Get(StringName.Version);
        var sl = Get(StringName.ShadingLanguageVersion);
        // "OpenGL ES 3.0 (ANGLE ...)" vs "4.6.0 NVIDIA ...". ANGLE on Windows reports GLES.
        var isGles = version.Contains("OpenGL ES", StringComparison.OrdinalIgnoreCase);

        gl.GetInteger(GLEnum.MajorVersion, out int major);
        gl.GetInteger(GLEnum.MinorVersion, out int minor);
        if (major == 0) // GLES2-era contexts don't answer MAJOR_VERSION; parse the string.
        {
            var digits = new string(version.SkipWhile(c => !char.IsDigit(c)).TakeWhile(c => char.IsDigit(c) || c == '.').ToArray());
            var parts = digits.Split('.');
            if (parts.Length > 0) int.TryParse(parts[0], out major);
            if (parts.Length > 1) int.TryParse(parts[1], out minor);
        }
        gl.GetError(); // clear any error the probe raised

        gl.GetInteger(GLEnum.MaxTextureSize, out int maxTex);

        gl.GetInteger(GLEnum.MaxSamples, out int maxSamples);
        if (gl.GetError() != GLEnum.NoError) maxSamples = 0;

        // Core profiles dropped the single GL_EXTENSIONS string; GLES2-era contexts only have it.
        var exts = new HashSet<string>(StringComparer.Ordinal);
        gl.GetInteger(GLEnum.NumExtensions, out int extCount);
        if (gl.GetError() == GLEnum.NoError && extCount > 0)
        {
            for (uint i = 0; i < (uint)extCount; i++)
            {
                var p = gl.GetString(StringName.Extensions, i);
                if (p != null) exts.Add(new string((sbyte*)p));
            }
            gl.GetError();
        }
        else
        {
            var all = Get(StringName.Extensions);
            foreach (var e in all.Split(' ', StringSplitOptions.RemoveEmptyEntries)) exts.Add(e);
            gl.GetError();
        }

        float aniso = 1f;
        try { gl.GetFloat((GLEnum)0x84FF /* MAX_TEXTURE_MAX_ANISOTROPY */, out aniso); } catch { }
        if (gl.GetError() != GLEnum.NoError) aniso = 1f;

        var renderer = Get(StringName.Renderer);
        return new GlCapabilities(version, renderer, Get(StringName.Vendor), sl,
            isGles, major, minor, maxTex, aniso)
        {
            Extensions = exts,
            MaxSamples = maxSamples,
            DeviceClass = ClassifyRenderer(renderer),
        };
    }

    /// <summary>
    /// Free and total video memory in MB, or null when the context cannot say.
    ///
    /// Only NVIDIA's driver answers this. The numbers are the driver's view of the whole card,
    /// not this process's share, so they say what headroom exists — not what we are using.
    /// </summary>
    public static (int FreeMb, int TotalMb)? QueryVideoMemoryMb(GL gl)
    {
        const GLEnum totalDedicated = (GLEnum)0x9047;   // GPU_MEMORY_INFO_DEDICATED_VIDMEM_NVX
        const GLEnum currentAvailable = (GLEnum)0x9049; // GPU_MEMORY_INFO_CURRENT_AVAILABLE_VIDMEM_NVX
        try
        {
            gl.GetInteger(totalDedicated, out int totalKb);
            if (gl.GetError() != GLEnum.NoError) return null;
            gl.GetInteger(currentAvailable, out int freeKb);
            if (gl.GetError() != GLEnum.NoError) return null;
            if (totalKb <= 0) return null;
            return (freeKb / 1024, totalKb / 1024);
        }
        catch { return null; }
    }

    /// <summary>
    /// Which optional features this context can actually offer, for the startup log.
    ///
    /// Worth logging on every host: the four of them get four different contexts, and a feature
    /// present on one is routinely absent on the next.
    /// </summary>
    public string FeatureSummary =>
        $"ext {Extensions.Count} | aniso max {MaxAnisotropy:0.#}x | " +
        (MaxSamples > 0 ? $"msaa max {MaxSamples}x" : "msaa none") + " | " +
        (SupportsTimerQuery ? "gpu timer yes" : "gpu timer no") + " | " +
        (SupportsGpuMemoryInfo ? "vram query yes" : "vram query no") + " | " +
        $"{DeviceClass.ToString().ToLowerInvariant()}" +
        (SupportsRayQuery ? " | ray query yes" : "");

    public override string ToString() =>
        $"{(IsGles ? "GLES" : "GL")} {MajorVersion}.{MinorVersion} | {Version} | {Renderer} | {Vendor} | GLSL {ShadingLanguageVersion} | maxTex={MaxTextureSize} aniso={MaxAnisotropy}";
}
