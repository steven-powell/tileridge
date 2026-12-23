namespace TileRidge.Gl;

/// <summary>
/// How hard to push the device when the settings are chosen for you.
///
/// Used with <see cref="GpuOptions.ApplyRecommended"/>, and by the controls' AutoConfigureGpu
/// property, which does the same thing once the context exists.
/// </summary>
public enum GpuPreset
{
    /// <summary>Choose nothing. The settings are whatever they were.</summary>
    Off,

    /// <summary>
    /// Everything the device can do without changing how fast the map feels: full anisotropy,
    /// multisampling scaled to the kind of device, facades where the backend draws them, and
    /// caches sized from video memory where the driver reports it.
    ///
    /// Not ray-traced shadows. They are the one setting here that costs real frame time — a pan
    /// over a city measured 32.9 ms a frame against 21.3 — so they are a choice, not a default.
    /// Not GPU timing either: that is a diagnostic, and it holds a frame back to read a query.
    /// </summary>
    Balanced,

    /// <summary>Balanced, and ray-traced shadows where the device can trace at all.</summary>
    Quality,
}

/// <summary>
/// Graphics-card features the renderer can be asked to use, all off or conservative by default.
///
/// Every one of these is optional because the four hosts do not get the same context: WPF reaches
/// the desktop driver through WGL, Avalonia goes through ANGLE onto Direct3D 11 by default, and
/// both web heads are WebGL2. A feature the context cannot provide is reported as unavailable
/// with a reason, never quietly ignored — a switch that looks on while doing nothing is the
/// failure this renderer keeps being bitten by.
///
/// Setting any of these takes effect on the next frame, applied on the thread that owns the
/// context. Nothing here is read from a background thread.
/// </summary>
public sealed class GpuOptions
{
    /// <summary>
    /// Raised when any of these changes, so the engine can ask for a frame.
    ///
    /// Without this the switches would look dead on a still view: Avalonia, WPF and the browser
    /// all draw on demand, so nothing would redraw until the camera happened to move.
    /// </summary>
    internal Action? Changed { get; set; }

    /// <summary>
    /// Bumped on every change, so a backend can skip the work of applying settings it has
    /// already applied. Every frame goes through <c>ApplyGpuOptions</c>, and on the web that
    /// would otherwise be four calls into JavaScript and a JSON round trip per frame, for
    /// switches that are off.
    /// </summary>
    public int Version { get; private set; }

    private int _quiet;

    private void Raise()
    {
        Version++;
        if (_quiet == 0) Changed?.Invoke();
    }

    /// <summary>
    /// Chooses settings to suit a device, and says which preset it used.
    ///
    /// Each setting is still set through its own property, so the clamping and the "did this
    /// actually change" test are the ordinary ones, and the result is reported through
    /// <see cref="GpuFeatureReport"/> like any other request — a preset asking for something the
    /// context cannot give is a disappointment reported with a reason, not a silent miss.
    ///
    /// This writes over whatever is set, so where both are wanted, call it first and set the
    /// exceptions afterwards. The hosts do exactly that: the preset runs once when a context
    /// arrives, and anything set after it stands.
    /// </summary>
    /// <param name="capabilities">What the device reports. Pass the live device's, not a guess.</param>
    /// <param name="preset">How hard to push it. <see cref="GpuPreset.Off"/> changes nothing.</param>
    /// <returns>The preset applied, so a caller can report it.</returns>
    public GpuPreset ApplyRecommended(GlCapabilities capabilities, GpuPreset preset = GpuPreset.Balanced)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        if (preset == GpuPreset.Off) return GpuPreset.Off;

        var before = Version;
        _quiet++;
        try
        {
            // Anisotropy is the one setting that is a plain win on a tilted map: it costs a
            // little bandwidth and it is what keeps the ground legible where it recedes. Full
            // strength wherever there is a card to pay for it — a software rasteriser will
            // accept 16x and then fetch sixteen samples per pixel on the processor.
            Anisotropy = capabilities.SupportsAnisotropy && capabilities.DeviceClass != GpuClass.Software
                ? capabilities.MaxAnisotropy
                : 1f;

            // Multisampling costs memory and fill rate in proportion to the window area, so it
            // is scaled to what the device is rather than to what it says it will accept. A
            // software rasteriser will accept 8x and then take a second over it.
            Multisampling = capabilities.SupportsMultisampling
                ? capabilities.DeviceClass switch
                {
                    GpuClass.Software => 0,
                    GpuClass.Discrete => Math.Min(4, capabilities.MaxSamples),
                    _ => Math.Min(2, capabilities.MaxSamples),   // integrated, and anything unrecognised
                }
                : 0;

            // Fragment-shader arithmetic and no textures, so it costs almost nothing on a card
            // and is most of what makes a block of extrusions read as buildings. Not on a
            // software rasteriser, where every one of those windows is drawn by the processor.
            BuildingFacades = capabilities.SupportsBuildingFacades
                && capabilities.DeviceClass != GpuClass.Software ? 1f : 0f;
            // Rides on the facade and costs a handful of instructions on the pixels that
            // already have a window in them, so it goes on wherever facades do.
            Reflections = BuildingFacades > 0f ? 0.7f : 0f;

            // Only NVIDIA's GL driver answers the free-memory query. Where it does, the caches
            // can be sized from the room that actually exists instead of from a fixed guess.
            SizeCachesFromVideoMemory = capabilities.SupportsGpuMemoryInfo;

            // A diagnostic, not a quality setting.
            GpuTiming = false;

            RayTracedShadows = preset == GpuPreset.Quality && capabilities.SupportsRayQuery ? 0.75f : 0f;
        }
        finally
        {
            _quiet--;
        }
        // One notification for the lot, rather than one per setting: every host turns this into
        // a request to draw, and six requests draw exactly the same frame as one.
        if (Version != before) Changed?.Invoke();
        return preset;
    }

    /// <summary>
    /// Samples per pixel for multisampled antialiasing: 0 or 1 off, otherwise 2, 4, 8 or 16.
    ///
    /// The renderer draws into its own multisampled framebuffer and resolves into the host's,
    /// rather than asking the host for a multisampled surface — WPF, Avalonia and the browser
    /// each choose their own surface, and none of them offers one.
    ///
    /// Off by default: it costs memory proportional to the window area times the sample count,
    /// and on a hidpi display the existing supersampling already hides much of the aliasing.
    /// </summary>
    public int Multisampling
    {
        get => _multisampling;
        set
        {
            var v = value <= 1 ? 0 : Math.Min(16, 1 << (int)Math.Round(Math.Log2(value)));
            if (v == _multisampling) return;
            _multisampling = v;
            Raise();
        }
    }
    private int _multisampling;

    /// <summary>
    /// Anisotropic filtering level for ground textures, 1 to whatever the context allows.
    ///
    /// This is the one setting that earns its keep on a tilted map specifically: it is what keeps
    /// the ground legible where it recedes towards the horizon, which plain mipmapping blurs to
    /// mush. 8 is the default; most desktop cards allow 16.
    /// </summary>
    public float Anisotropy
    {
        get => _anisotropy;
        set
        {
            var v = Math.Clamp(value, 1f, 16f);
            if (Math.Abs(v - _anisotropy) < 0.001f) return;
            _anisotropy = v;
            Raise();
        }
    }
    private float _anisotropy = 8f;

    /// <summary>
    /// Time each frame on the GPU with a timer query, and report it in the frame stats.
    ///
    /// Worth its own switch because without it every number this renderer reports is CPU time —
    /// the time spent issuing draws, not the time the card spends doing them. The query is read
    /// back a frame late so that asking never stalls the pipeline.
    /// </summary>
    public bool GpuTiming
    {
        get => _gpuTiming;
        set { if (value == _gpuTiming) return; _gpuTiming = value; Raise(); }
    }
    private bool _gpuTiming;

    /// <summary>
    /// Size the tile caches from free video memory rather than from a fixed ceiling.
    ///
    /// Only NVIDIA's driver reports free VRAM, so this does nothing elsewhere. It exists because
    /// the cache ceiling is otherwise a guess: a full turn of the view wants more tiles than the
    /// default holds, and on an 8 GB card there is room for all of them.
    /// </summary>
    public bool SizeCachesFromVideoMemory
    {
        get => _sizeFromVram;
        set { if (value == _sizeFromVram) return; _sizeFromVram = value; Raise(); }
    }
    private bool _sizeFromVram;

    /// <summary>
    /// Strength of ray-traced cast shadows, 0 to 1. Off by default.
    ///
    /// The one thing on this hardware that OpenGL cannot reach at all: tracing a ray from each
    /// shaded point towards the sun and darkening it if something is in the way. Needs a Vulkan
    /// device with ray query; every other backend reports it unavailable.
    ///
    /// Distinct from hillshading, which only asks which way the ground faces. This asks what is
    /// between the ground and the sun, so a mountain can shade the valley beyond it.
    /// </summary>
    public float RayTracedShadows
    {
        get => _shadows;
        set
        {
            var v = Math.Clamp(value, 0f, 1f);
            if (Math.Abs(v - _shadows) < 0.001f) return;
            _shadows = v;
            Raise();
        }
    }

    /// <summary>
    /// Procedural detail on building walls and roofs: windows, mullions, floor bands and a
    /// little surface grain, worked out in the fragment shader from where each pixel sits on the
    /// wall. 0 leaves buildings flat-shaded; 1 is full strength.
    ///
    /// No texture files, so nothing to download, nothing to license, and it stays sharp at any
    /// zoom instead of turning into a blurred photograph of a wall. At night a share of the
    /// windows light up.
    ///
    /// Vulkan only for now; OpenGL and WebGL report it unavailable rather than quietly doing
    /// nothing.
    /// </summary>
    /// <summary>
    /// How strongly glass reflects what is around it, 0 to 1.
    ///
    /// Reflections ride on the facade: a wall with no windows in it has no glass to reflect
    /// with, so this does nothing while <see cref="BuildingFacades"/> is zero.
    /// </summary>
    public float Reflections
    {
        get => _reflections;
        set
        {
            var v = Math.Clamp(value, 0f, 1f);
            if (Math.Abs(v - _reflections) < 0.001f) return;
            _reflections = v;
            Raise();
        }
    }
    private float _reflections;

    public float BuildingFacades
    {
        get => _facades;
        set
        {
            var v = Math.Clamp(value, 0f, 1f);
            if (Math.Abs(v - _facades) < 0.001f) return;
            _facades = v;
            Raise();
        }
    }

    private float _shadows;
    private float _facades;

    /// <summary>Fraction of free video memory the caches may grow into when sizing from VRAM.</summary>
    public double VideoMemoryBudgetFraction { get; set; } = 0.5;
}

/// <summary>One feature's state: what was asked for, what is running, and why if those differ.</summary>
/// <param name="Name">Short name, stable enough to look up by.</param>
/// <param name="Requested">What was asked for, or "off".</param>
/// <param name="Active">
/// What is running, in the same spelling as <paramref name="Requested"/> when the request was
/// honoured. That the two are comparable is the whole mechanism: anything else reads as a
/// disappointment. A figure worth reporting alongside goes in <paramref name="Detail"/>.
/// </param>
/// <param name="Reason">Why they differ. Empty when they do not.</param>
/// <param name="Detail">Something worth saying either way, such as how much memory was found.</param>
public readonly record struct GpuFeatureStatus(
    string Name, string Requested, string Active, string Reason, string Detail = "")
{
    public bool IsOn => Active != "off";
    public bool Disappointed => Requested != Active;

    public override string ToString() =>
        Disappointed ? $"{Name}: asked {Requested}, got {Active} ({Reason})"
        : Detail.Length > 0 ? $"{Name}: {Active}, {Detail}"
        : $"{Name}: {Active}";
}

/// <summary>
/// What the backend did with <see cref="GpuOptions"/> on the frame just drawn.
///
/// Read this rather than the options to find out what is actually happening: the options are the
/// request, this is the outcome.
/// </summary>
public sealed record GpuFeatureReport(IReadOnlyList<GpuFeatureStatus> Features)
{
    public static readonly GpuFeatureReport Empty = new(Array.Empty<GpuFeatureStatus>());

    /// <summary>Features that were asked for but are not running, with the reason each failed.</summary>
    public IEnumerable<GpuFeatureStatus> Unavailable => Features.Where(f => f.Disappointed);

    /// <summary>A one-line summary for a stats overlay: only what is on, or "none".</summary>
    public string Summary
    {
        get
        {
            var on = Features.Where(f => f.IsOn).Select(f => f.ToString()).ToArray();
            return on.Length == 0 ? "none" : string.Join("  ", on);
        }
    }

    public override string ToString() => string.Join("\n", Features.Select(f => f.ToString()));
}
