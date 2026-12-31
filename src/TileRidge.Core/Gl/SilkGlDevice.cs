using System.Numerics;
using Silk.NET.OpenGL;
using TileRidge.Rendering;
using TileRidge.Scene;
using TileRidge.Terrain;

namespace TileRidge.Gl;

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
    private int _locRect, _locColorUv, _locOverlayUv, _locVectorUv, _locNightUv, _locDataUv, _locHeight, _locSkirt, _locBase;

    // Solid models share one program and one VAO; the mesh and instance buffers are rebound per
    // draw, which is a handful of calls for a handful of meshes.
    private ShaderProgram? _sceneProgram;
    private uint _sceneVao;
    // Attribute and uniform locations are fixed once the program links, but glGetAttribLocation
    // is a round trip to the driver every time it is asked. The scene pass used to ask for all
    // seven on every call, and the building layer calls it once per resident tile: around three
    // hundred needless round trips a frame.
    private uint _aPos, _aNormal, _aGround, _aStyle, _aWall, _iPos, _iYaw, _iScale, _iColor;
    private int _uFacadeDetail = -1;
    private int _uEye = -1, _uReflections = -1, _uSky = -1;
    private int _uSkyStrength = -1, _uSkyHaze = -1, _uSunDir = -1;
    private int _uStylePalette = -1, _uStyleColouring = -1;
    private float[]? _stylePalette;

    public void SetStylePalette(ReadOnlySpan<float> rgb) => _stylePalette = rgb.ToArray();
    private int _uViewProj, _uAnchor, _uUnitsPerMetre, _uGroundUnits, _uLightDir,
                _uFadeStart, _uFadeEnd, _uBaseShade, _uSceneDaylight;
    private readonly Dictionary<uint, (uint Vbo, uint Ebo, int IndexCount)> _meshes = new();
    private uint _nextMesh = 1;

    // ---- optional graphics-card features ------------------------------------
    //
    // All of this is off until asked for. The state lives here rather than in the engine because
    // only the backend can see whether this particular context will honour a request.
    private GpuOptions _gpu = new();
    private GpuFeatureReport _report = GpuFeatureReport.Empty;
    private readonly HashSet<uint> _liveTextures = new();   // so a new anisotropy reaches old tiles
    private float _appliedAnisotropy = 8f;

    private uint _msaaFbo, _msaaColor, _msaaDepth;
    private int _msaaWidth, _msaaHeight, _msaaSamples;
    private int _msaaFailedAt;      // a sample count already proven not to work here
    private int _hostFramebuffer;
    private bool _msaaActive;
    private bool _frameOpen;
    private string _msaaReason = "";

    // One query at a time, not a ring. A ring of query objects jams the moment a slot is
    // re-begun while its result is still outstanding: the old result is discarded, the slot stays
    // marked pending, and readings stop for good — measured, it produced two readings and then
    // none. Sampling one frame in two or three is plenty for a figure a human reads.
    private uint _timerQuery;
    private bool _timerRunning;     // begun this frame, not yet ended
    private bool _timerOutstanding; // ended, result not yet collected
    private bool _timerActive;
    private double? _lastGpuMs;
    private string _timerReason = "";
    private bool _needsRedraw;

    public GlCapabilities Capabilities { get; }

    public SilkGlDevice(GL gl)
    {
        _gl = gl;
        Capabilities = GlCapabilities.Query(gl) with { SupportsBuildingFacades = true };
    }

    public GpuFeatureReport GpuFeatures => _report;
    public double? LastGpuMilliseconds => _lastGpuMs;

    /// <summary>
    /// True when the frame just finished needs drawing again: a multisample resolve failed and
    /// the host was handed nothing, or a GPU timing result is still outstanding.
    ///
    /// Reading it clears it. Without this a failed resolve leaves the window blank on a still
    /// view, and a GPU time measured on a view that then stops changing is never collected.
    /// </summary>
    public bool TakeNeedsRedraw()
    {
        var v = _needsRedraw;
        _needsRedraw = false;
        return v;
    }

    /// <summary>
    /// Depth bits of what is actually drawn into: our own framebuffer when multisampling is on,
    /// the host's otherwise. The engine uses this to pick a near plane, so answering for the
    /// wrong framebuffer would set it from a depth buffer nothing draws into.
    /// </summary>
    public int QueryDepthBits(int framebuffer) =>
        _msaaActive && _msaaFbo != 0
            ? GlCapabilities.QueryDepthBits(_gl, (int)_msaaFbo)
            : GlCapabilities.QueryDepthBits(_gl, framebuffer);

    private int _appliedVersion = -1;

    public void ApplyGpuOptions(GpuOptions options)
    {
        // Called every frame, so do nothing on the frames where nothing changed. Building the
        // report alone queries the driver for free video memory, which is not a per-frame cost
        // worth paying to report a figure nobody asked to see again.
        if (ReferenceEquals(_gpu, options) && options.Version == _appliedVersion) return;
        _appliedVersion = options.Version;
        _gpu = options;

        // Anisotropy: cheap to change, but a texture keeps the level it was created with, so a
        // change has to be pushed to every tile already resident or the switch looks dead until
        // the cache turns over.
        var wantAniso = Capabilities.SupportsAnisotropy
            ? Math.Clamp(options.Anisotropy, 1f, Capabilities.MaxAnisotropy)
            : 1f;
        if (Math.Abs(wantAniso - _appliedAnisotropy) > 0.01f)
        {
            _appliedAnisotropy = wantAniso;
            foreach (var tex in _liveTextures)
            {
                _gl.BindTexture(TextureTarget.Texture2D, tex);
                _gl.TexParameter(TextureTarget.Texture2D, (TextureParameterName)0x84FE, wantAniso);
            }
            _gl.BindTexture(TextureTarget.Texture2D, 0);
            _gl.GetError();
        }

        // Multisampling: the framebuffer itself is built in BeginFrame, where the size is known.
        var wantSamples = options.Multisampling;
        if (wantSamples > 1 && !Capabilities.SupportsMultisampling)
        {
            wantSamples = 0;
            _msaaReason = "context reports no multisampled renderbuffers";
        }
        else if (wantSamples > Capabilities.MaxSamples && Capabilities.MaxSamples > 0)
        {
            wantSamples = Capabilities.MaxSamples;
            _msaaReason = $"capped to the context maximum of {Capabilities.MaxSamples}";
        }
        else if (wantSamples > 1 && wantSamples != _msaaFailedAt)
        {
            _msaaReason = "";
        }

        // A count that has already failed on this context is not tried again. Without this the
        // request would re-arm it every frame: allocate, draw into it, fail the resolve, release,
        // repeat — with the host framebuffer never drawn into at all.
        if (wantSamples > 1 && wantSamples == _msaaFailedAt)
            wantSamples = 0;
        else if (wantSamples != _msaaFailedAt)
            _msaaFailedAt = 0;      // the request changed, so give the new one a chance

        if (wantSamples != _msaaSamples)
        {
            ReleaseMsaa();
            _msaaSamples = wantSamples;
        }

        // Timer query: one query per frame, read back two frames later so asking never waits.
        var wantTiming = options.GpuTiming;
        if (wantTiming && !Capabilities.SupportsTimerQuery)
        {
            wantTiming = false;
            _timerReason = "this context reports no timer query";
        }
        else if (wantTiming)
        {
            _timerReason = "";
        }
        if (wantTiming && !_timerActive)
        {
            _timerQuery = _gl.GenQuery();
            if (_gl.GetError() != GLEnum.NoError || _timerQuery == 0)
            {
                wantTiming = false;
                _timerReason = "glGenQueries failed";
            }
            else
            {
                _timerRunning = false;
                _timerOutstanding = false;
                _timerActive = true;
            }
        }
        else if (!wantTiming && _timerActive)
        {
            ReleaseTimers();
        }

        BuildReport();
    }

    private void BuildReport()
    {
        var features = new List<GpuFeatureStatus>(4);

        // 1x is what "off" means, so it has to read "off" on both sides: "asked 1x, got off"
        // counts as a feature the device refused.
        var anisoAsked = _gpu.Anisotropy > 1f ? $"{_gpu.Anisotropy:0.#}x" : "off";
        features.Add(new GpuFeatureStatus(
            "anisotropy",
            anisoAsked,
            _appliedAnisotropy > 1f ? $"{_appliedAnisotropy:0.#}x" : "off",
            Capabilities.SupportsAnisotropy
                ? (_gpu.Anisotropy > Capabilities.MaxAnisotropy ? $"context allows at most {Capabilities.MaxAnisotropy:0.#}x" : "")
                : "context has no anisotropic filtering"));

        // What the backend has committed to, not whether a frame is open: _msaaActive is only
        // true between BeginFrame and EndFrame, so reading it here always said "off". A failure
        // to build the framebuffer zeroes _msaaSamples and leaves a reason, so this stays honest.
        features.Add(new GpuFeatureStatus(
            "msaa",
            _gpu.Multisampling > 1 ? $"{_gpu.Multisampling}x" : "off",
            _msaaSamples > 1 ? $"{_msaaSamples}x" : "off",
            _msaaReason));

        features.Add(new GpuFeatureStatus(
            "gpu timing",
            _gpu.GpuTiming ? "on" : "off",
            _timerActive ? "on" : "off",
            _timerReason));

        features.Add(new GpuFeatureStatus(
            "ray shadows",
            _gpu.RayTracedShadows > 0f ? $"{_gpu.RayTracedShadows:0.##}" : "off",
            "off",
            _gpu.RayTracedShadows > 0f
                ? "OpenGL cannot trace rays at all; this needs the Vulkan backend"
                : ""));

        features.Add(new GpuFeatureStatus(
            "building facades",
            _gpu.BuildingFacades > 0f ? $"{_gpu.BuildingFacades:0.##}" : "off",
            _gpu.BuildingFacades > 0f ? $"{_gpu.BuildingFacades:0.##}" : "off",
            ""));

        var vram = Capabilities.SupportsGpuMemoryInfo ? GlCapabilities.QueryVideoMemoryMb(_gl) : null;
        features.Add(new GpuFeatureStatus(
            "vram sizing",
            _gpu.SizeCachesFromVideoMemory ? "on" : "off",
            _gpu.SizeCachesFromVideoMemory && vram is not null ? "on" : "off",
            _gpu.SizeCachesFromVideoMemory && vram is null
                ? "only NVIDIA's driver reports free video memory"
                : "",
            vram is not null ? $"{vram.Value.FreeMb} MB free" : ""));

        _report = new GpuFeatureReport(features);
    }

    /// <summary>Free video memory in MB as the driver sees it, or null where nothing reports it.</summary>
    public int? FreeVideoMemoryMb =>
        Capabilities.SupportsGpuMemoryInfo ? GlCapabilities.QueryVideoMemoryMb(_gl)?.FreeMb : null;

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

        _skyProgram = new ShaderProgram(_gl, Capabilities, SkyShaders.Vertex, SkyShaders.Fragment);
        _skyVao = _gl.GenVertexArray();
        _usForward = _skyProgram.Uniform("uForward");
        _usRight = _skyProgram.Uniform("uRight");
        _usUp = _skyProgram.Uniform("uUp");
        _usSunDir = _skyProgram.Uniform("uSunDir");
        _usDaylight = _skyProgram.Uniform("uDaylight");
        _usHaze = _skyProgram.Uniform("uHaze");
        _usSunDisc = _skyProgram.Uniform("uSunDisc");

        _weatherProgram = new ShaderProgram(_gl, Capabilities, WeatherShaders.Vertex, WeatherShaders.Fragment);
        _weatherVao = _gl.GenVertexArray();
        _weatherQuad = CreateVertexBuffer(WeatherShaders.QuadCorners);
        _aWeatherCorner = (uint)_gl.GetAttribLocation(_weatherProgram.Handle, "aCorner");
        _uwViewProj = _weatherProgram.Uniform("uViewProj");
        _uwBoxOrigin = _weatherProgram.Uniform("uBoxOrigin");
        _uwBoxSize = _weatherProgram.Uniform("uBoxSize");
        _uwPhase = _weatherProgram.Uniform("uPhase");
        _uwAlong = _weatherProgram.Uniform("uAlong");
        _uwHalfWidth = _weatherProgram.Uniform("uHalfWidthNdc");
        _uwBrightness = _weatherProgram.Uniform("uBrightness");

        _sceneProgram = new ShaderProgram(_gl, Capabilities, SceneShaders.Vertex, SceneShaders.Fragment);
        _sceneVao = _gl.GenVertexArray();

        _aPos = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "aPos");
        _aNormal = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "aNormal");
        _aGround = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "aGround");
        _aStyle = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "aStyle");
        _aWall = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "aWall");
        _uFacadeDetail = _gl.GetUniformLocation(_sceneProgram.Handle, "uFacadeDetail");
        _uEye = _gl.GetUniformLocation(_sceneProgram.Handle, "uEye");
        _uReflections = _gl.GetUniformLocation(_sceneProgram.Handle, "uReflections");
        _uSky = _gl.GetUniformLocation(_sceneProgram.Handle, "uSky");
        _uSkyStrength = _gl.GetUniformLocation(_sceneProgram.Handle, "uSkyStrength");
        _uSkyHaze = _gl.GetUniformLocation(_sceneProgram.Handle, "uSkyHaze");
        _uSunDir = _gl.GetUniformLocation(_sceneProgram.Handle, "uSunDir");
        _uStylePalette = _gl.GetUniformLocation(_sceneProgram.Handle, "uStylePalette");
        _uStyleColouring = _gl.GetUniformLocation(_sceneProgram.Handle, "uStyleColouring");
        _iPos = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "iPos");
        _iYaw = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "iYaw");
        _iScale = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "iScale");
        _iColor = (uint)_gl.GetAttribLocation(_sceneProgram.Handle, "iColor");
        _uViewProj = _sceneProgram.Uniform("uViewProj");
        _uAnchor = _sceneProgram.Uniform("uAnchor");
        _uUnitsPerMetre = _sceneProgram.Uniform("uUnitsPerMetre");
        _uGroundUnits = _sceneProgram.Uniform("uGroundUnitsPerMetre");
        _uLightDir = _sceneProgram.Uniform("uLightDir");
        _uFadeStart = _sceneProgram.Uniform("uFadeStart");
        _uFadeEnd = _sceneProgram.Uniform("uFadeEnd");
        _uBaseShade = _sceneProgram.Uniform("uBaseShadeMetres");
        _uSceneDaylight = _sceneProgram.Uniform("uDaylight");

        _locRect = _program.Uniform("uTileRect");
        _locColorUv = _program.Uniform("uColorUv");
        _locOverlayUv = _program.Uniform("uOverlayUv");
        _locVectorUv = _program.Uniform("uVectorUv");
        _locNightUv = _program.Uniform("uNightUv");
        _locDataUv = _program.Uniform("uDataUv");
        _locHeight = _program.Uniform("uUnitsPerMetre");
        _locSkirt = _program.Uniform("uSkirtDepth");
        _locBase = _program.Uniform("uBaseHeight");
    }

    public void BeginFrame(int framebuffer, int pixelWidth, int pixelHeight, float r, float g, float b, float a)
    {
        var w = Math.Max(pixelWidth, 1);
        var h = Math.Max(pixelHeight, 1);
        _hostFramebuffer = framebuffer;
        _frameOpen = true;

        StartTimer();

        // Draw into our own multisampled framebuffer when asked, and resolve in EndFrame. The
        // host picks its own surface — none of WPF, Avalonia or the browser offers a multisampled
        // one — so this is the only place antialiasing can come from.
        var target = (uint)framebuffer;
        if (_msaaSamples > 1 && EnsureMsaa(w, h))
        {
            target = _msaaFbo;
            _msaaActive = true;
        }
        else if (_msaaActive)
        {
            _msaaActive = false;
        }

        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, target);
        _gl.Viewport(0, 0, (uint)w, (uint)h);
        _gl.ClearColor(r, g, b, a);
        _gl.Clear((uint)(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit));
    }

    public void EndFrame()
    {
        // The engine calls this from a finally, so it also runs on frames that returned before
        // BeginFrame. Ending a timer query that was never begun is a GL error, so: guard.
        if (!_frameOpen) return;
        _frameOpen = false;

        if (_msaaActive && _msaaFbo != 0)
        {
            // An identical-rectangle NEAREST blit is the one form of multisample resolve that
            // GLES 3.0 and WebGL2 also allow, so the same code serves every backend that gets here.
            _gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _msaaFbo);
            _gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, (uint)_hostFramebuffer);
            _gl.BlitFramebuffer(0, 0, _msaaWidth, _msaaHeight, 0, 0, _msaaWidth, _msaaHeight,
                (uint)ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
            var err = _gl.GetError();
            if (err != GLEnum.NoError)
            {
                // Rather than show the host a framebuffer we failed to fill, give multisampling up
                // and say why. Silent fallback is how a dead switch survives.
                _msaaReason = $"resolve blit failed (0x{(int)err:X4}); multisampling turned off";
                _msaaFailedAt = _msaaSamples;
                _msaaSamples = 0;
                ReleaseMsaa();
                // The drawing went into a framebuffer we could not copy out of, so the host has
                // been handed nothing. Ask for the frame again, which will now go straight to it.
                _needsRedraw = true;
                _appliedVersion = -1;   // re-apply next frame, so the failure is acted on
                BuildReport();
            }
            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)_hostFramebuffer);
            _msaaActive = false;
        }

        StopTimer();
        // Only rebuild the report when something in it can have moved: the GPU time it carries
        // changes, but only while timing is on.
        if (_timerActive) BuildReport();
    }

    private bool EnsureMsaa(int width, int height)
    {
        if (_msaaFbo != 0 && _msaaWidth == width && _msaaHeight == height) return true;
        ReleaseMsaa();

        _msaaFbo = _gl.GenFramebuffer();
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _msaaFbo);

        _msaaColor = _gl.GenRenderbuffer();
        _gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _msaaColor);
        _gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, (uint)_msaaSamples,
            InternalFormat.Rgba8, (uint)width, (uint)height);
        _gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            RenderbufferTarget.Renderbuffer, _msaaColor);

        // 24-bit depth whatever the host offered. Terrain needs the range, and on a host that
        // hands over a 16-bit buffer this is also how the renderer stops having to work around it.
        _msaaDepth = _gl.GenRenderbuffer();
        _gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _msaaDepth);
        _gl.RenderbufferStorageMultisample(RenderbufferTarget.Renderbuffer, (uint)_msaaSamples,
            InternalFormat.DepthComponent24, (uint)width, (uint)height);
        _gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment,
            RenderbufferTarget.Renderbuffer, _msaaDepth);

        var status = _gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        var err = _gl.GetError();
        if (status != GLEnum.FramebufferComplete || err != GLEnum.NoError)
        {
            _msaaReason = $"framebuffer incomplete (0x{(int)status:X4}) at {width}x{height} {_msaaSamples}x";
            ReleaseMsaa();
            _msaaFailedAt = _msaaSamples;
            _msaaSamples = 0;
            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)_hostFramebuffer);
            BuildReport();
            return false;
        }

        _msaaWidth = width;
        _msaaHeight = height;
        return true;
    }

    private void ReleaseMsaa()
    {
        if (_msaaColor != 0) { _gl.DeleteRenderbuffer(_msaaColor); _msaaColor = 0; }
        if (_msaaDepth != 0) { _gl.DeleteRenderbuffer(_msaaDepth); _msaaDepth = 0; }
        if (_msaaFbo != 0) { _gl.DeleteFramebuffer(_msaaFbo); _msaaFbo = 0; }
        _msaaWidth = _msaaHeight = 0;
        _msaaActive = false;
        _gl.GetError();
    }

    private void StartTimer()
    {
        if (!_timerActive) return;

        // Collect the previous measurement if the GPU has finished with it. Never wait: asking
        // for a result the GPU has not reached yet would make the measurement into the cost.
        if (_timerOutstanding)
        {
            // The 32-bit unsigned form, because it is the one GLES has in core: the 64-bit
            // reads bind entry points a GLES driver need not export at all. Four seconds of
            // nanoseconds is ample for one frame.
            try
            {
                _gl.GetQueryObject(_timerQuery, QueryObjectParameterName.ResultAvailable, out uint ready);
                if (_gl.GetError() == GLEnum.NoError && ready != 0)
                {
                    _gl.GetQueryObject(_timerQuery, QueryObjectParameterName.Result, out uint ns);
                    if (_gl.GetError() == GLEnum.NoError) _lastGpuMs = ns / 1_000_000.0;
                    _timerOutstanding = false;
                }
            }
            catch (Exception ex)
            {
                // A context that advertises the extension but has no entry point throws here.
                // Letting that escape would break every frame, not just the measurement.
                _timerReason = $"reading the timer query failed ({ex.GetType().Name})";
                ReleaseTimers();
                BuildReport();
                return;
            }
            // Keep the frames coming until the result is in, or a measurement taken on a view
            // that then stops changing would never be collected.
            if (_timerOutstanding) _needsRedraw = true;
            return;   // one query at a time: the next begins once this one has been read
        }

        const GLEnum timeElapsed = (GLEnum)0x88BF;  // GL_TIME_ELAPSED
        try
        {
            _gl.BeginQuery(timeElapsed, _timerQuery);
        }
        catch (Exception ex)
        {
            _timerReason = $"glBeginQuery(GL_TIME_ELAPSED) failed ({ex.GetType().Name})";
            ReleaseTimers();
            BuildReport();
            return;
        }
        if (_gl.GetError() != GLEnum.NoError)
        {
            _timerReason = "glBeginQuery(GL_TIME_ELAPSED) was rejected";
            ReleaseTimers();
            BuildReport();
            return;
        }
        _timerRunning = true;
    }

    private void StopTimer()
    {
        if (!_timerActive || !_timerRunning) return;
        const GLEnum timeElapsed = (GLEnum)0x88BF;
        try { _gl.EndQuery(timeElapsed); }
        catch (Exception ex)
        {
            _timerReason = $"glEndQuery failed ({ex.GetType().Name})";
            _timerRunning = false;
            ReleaseTimers();
            BuildReport();
            return;
        }
        _timerRunning = false;
        if (_gl.GetError() == GLEnum.NoError)
        {
            _timerOutstanding = true;
            _needsRedraw = true;    // one more frame, to collect what was just measured
        }
    }

    private void ReleaseTimers()
    {
        if (_timerActive && _timerQuery != 0)
        {
            if (_timerRunning) { _gl.EndQuery((GLEnum)0x88BF); _gl.GetError(); }
            _gl.DeleteQuery(_timerQuery);
            _gl.GetError();
        }
        _timerQuery = 0;
        _timerRunning = false;
        _timerOutstanding = false;
        _timerActive = false;
        _lastGpuMs = null;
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
            var level = Math.Clamp(_appliedAnisotropy, 1f, Capabilities.MaxAnisotropy);
            _gl.TexParameter(TextureTarget.Texture2D, (TextureParameterName)0x84FE /* TEXTURE_MAX_ANISOTROPY */, level);
        }

        _gl.BindTexture(TextureTarget.Texture2D, 0);
        _liveTextures.Add(tex);
        return tex;
    }

    public void DeleteTexture(uint handle)
    {
        _liveTextures.Remove(handle);
        _gl.DeleteTexture(handle);
    }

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
        _gl.Uniform1(_program.Uniform("uVector"), 2);
        _gl.Uniform1(_program.Uniform("uNight"), 3);
        _gl.Uniform1(_program.Uniform("uData"), 4);
        UploadLights(_program);
        _gl.Uniform1(_program.Uniform("uOpacity"), frame.Opacity);
        _gl.Uniform1(_program.Uniform("uOverlayOpacity"), frame.OverlayOpacity);
        _gl.Uniform1(_program.Uniform("uVectorOpacity"), frame.VectorOpacity);
        _gl.Uniform1(_program.Uniform("uHillshade"), frame.Hillshade);
        _gl.Uniform1(_program.Uniform("uDaylight"), frame.Daylight);
        _gl.Uniform3(_program.Uniform("uLightDir"), frame.LightX, frame.LightY, frame.LightZ);
        _gl.Uniform1(_program.Uniform("uFadeStart"), frame.FadeStart);
        _gl.Uniform1(_program.Uniform("uFadeEnd"), frame.FadeEnd);
        _gl.Uniform1(_program.Uniform("uGlobe"), frame.Globe);
        _gl.Uniform1(_program.Uniform("uGlobeRadius"), frame.GlobeRadius);
        _gl.Uniform1(_program.Uniform("uGlobeYr"), frame.GlobeYr);
        _gl.Uniform1(_program.Uniform("uGlobeInvR"), frame.GlobeInvR);
        _gl.Uniform3(_program.Uniform("uSunGeo"), frame.SunGeoX, frame.SunGeoY, frame.SunGeoZ);
        _gl.Uniform1(_program.Uniform("uNightOpacity"), frame.NightOpacity);
        _gl.Uniform1(_program.Uniform("uDataOpacity"), frame.DataOpacity);
        _gl.Uniform1(_program.Uniform("uDataLit"), frame.DataLit);
        _gl.Uniform3(_program.Uniform("uPolarCap"), frame.PolarR, frame.PolarG, frame.PolarB);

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
            _gl.ActiveTexture(TextureUnit.Texture2);
            _gl.BindTexture(TextureTarget.Texture2D, d.Vector == 0 ? _blankOverlay : d.Vector);
            // A tile with no city lights binds the same transparent 1x1 the other two fall back
            // to. Sampling an unbound unit is undefined, and on a globe most of the frame is in
            // tiles the night layer has nothing for.
            _gl.ActiveTexture(TextureUnit.Texture3);
            _gl.BindTexture(TextureTarget.Texture2D, d.Night == 0 ? _blankOverlay : d.Night);
            _gl.ActiveTexture(TextureUnit.Texture4);
            _gl.BindTexture(TextureTarget.Texture2D, d.Data == 0 ? _blankOverlay : d.Data);

            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, d.HeightBuffer == 0 ? _flatHeights : d.HeightBuffer);
            _gl.VertexAttribPointer(_terrainAttrib, TerrainGrid.Stride, VertexAttribPointerType.Float, false,
                TerrainGrid.Stride * sizeof(float), (void*)0);

            _gl.Uniform4(_locRect, d.RectX, d.RectY, d.RectW, d.RectH);
            _gl.Uniform3(_locColorUv, d.ColorScale, d.ColorU0, d.ColorV0);
            _gl.Uniform3(_locOverlayUv, d.OverlayScale, d.OverlayU0, d.OverlayV0);
            _gl.Uniform3(_locVectorUv, d.VectorScale, d.VectorU0, d.VectorV0);
            _gl.Uniform3(_locNightUv, d.NightScale, d.NightU0, d.NightV0);
            _gl.Uniform3(_locDataUv, d.DataScale, d.DataU0, d.DataV0);
            _gl.Uniform1(_locHeight, d.UnitsPerMetre);
            _gl.Uniform1(_locSkirt, d.SkirtDepthMetres);
            _gl.Uniform1(_locBase, d.BaseHeightMetres);

            _gl.DrawElements(PrimitiveType.Triangles, (uint)_indexCount, DrawElementsType.UnsignedShort, (void*)0);
            drawn++;
        }

        _gl.BindVertexArray(0);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
        _gl.ActiveTexture(TextureUnit.Texture4);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
        _gl.ActiveTexture(TextureUnit.Texture3);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
        _gl.ActiveTexture(TextureUnit.Texture1);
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

    private ShaderProgram? _skyProgram;
    private uint _skyVao;
    private int _usForward, _usRight, _usUp, _usSunDir, _usDaylight, _usHaze, _usSunDisc;

    /// <inheritdoc/>
    public int DrawSky(in SkyUniforms sky)
    {
        if (sky.Enabled <= 0f || _skyProgram is null) return 0;

        // Neither read nor written: this pass stands in for the clear, so there is nothing yet to
        // be in front of it and nothing after it should be occluded by a triangle at the far plane.
        _gl.Disable(EnableCap.DepthTest);
        _gl.DepthMask(false);
        _gl.Disable(EnableCap.Blend);
        // The triangle is built from the vertex index and reaches past two corners of the frame,
        // so two of its own corners wind the other way round from a quad's.
        _gl.Disable(EnableCap.CullFace);

        _skyProgram.Use();
        _gl.BindVertexArray(_skyVao);

        _gl.Uniform3(_usForward, sky.ForwardX, sky.ForwardY, sky.ForwardZ);
        _gl.Uniform3(_usRight, sky.RightX, sky.RightY, sky.RightZ);
        _gl.Uniform3(_usUp, sky.UpX, sky.UpY, sky.UpZ);
        _gl.Uniform3(_usSunDir, sky.SunX, sky.SunY, sky.SunZ);
        _gl.Uniform1(_usDaylight, sky.Daylight);
        _gl.Uniform1(_usHaze, sky.Haze);
        _gl.Uniform1(_usSunDisc, sky.SunDisc);

        _gl.DrawArrays(PrimitiveType.Triangles, 0, 3);

        _gl.BindVertexArray(0);
        _gl.DepthMask(true);
        _gl.Enable(EnableCap.DepthTest);
        return 1;
    }

    private ShaderProgram? _weatherProgram;
    private uint _weatherVao;
    private uint _weatherQuad;
    private uint _aWeatherCorner;
    private int _uwViewProj, _uwBoxOrigin, _uwBoxSize, _uwPhase, _uwAlong, _uwHalfWidth, _uwBrightness;

    public unsafe int DrawWeather(in WeatherUniforms w)
    {
        var count = (int)w.Count;
        if (count <= 0 || _weatherProgram is null) return 0;

        // Read the depth buffer so a drop behind a tower is hidden by it, but do not write it:
        // one drop must not mask the next, and nothing is drawn after this anyway.
        _gl.Enable(EnableCap.DepthTest);
        _gl.DepthFunc(DepthFunction.Lequal);
        _gl.DepthMask(false);
        _gl.Enable(EnableCap.Blend);
        _gl.BlendFuncSeparate(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha,
                              BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        // A quad turned edge-on by the wind would be culled away half the time.
        _gl.Disable(EnableCap.CullFace);

        _weatherProgram.Use();
        _gl.BindVertexArray(_weatherVao);

        var m = w.ViewProjection;
        _gl.UniformMatrix4(_uwViewProj, 1, false, (float*)&m);
        _gl.Uniform3(_uwBoxOrigin, w.BoxOriginX, w.BoxOriginY, w.BoxOriginZ);
        _gl.Uniform3(_uwBoxSize, w.BoxSizeX, w.BoxSizeY, w.BoxSizeZ);
        _gl.Uniform3(_uwPhase, w.PhaseX, w.PhaseY, w.PhaseZ);
        _gl.Uniform3(_uwAlong, w.AlongX, w.AlongY, w.AlongZ);
        _gl.Uniform2(_uwHalfWidth, w.HalfWidthNdcX, w.HalfWidthNdcY);
        _gl.Uniform1(_uwBrightness, w.Brightness);

        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _weatherQuad);
        _gl.EnableVertexAttribArray(_aWeatherCorner);
        _gl.VertexAttribPointer(_aWeatherCorner, 2, VertexAttribPointerType.Float, false, 2 * sizeof(float), (void*)0);
        _gl.VertexAttribDivisor(_aWeatherCorner, 0);

        _gl.DrawArraysInstanced(PrimitiveType.Triangles, 0, 6, (uint)count);

        _gl.DisableVertexAttribArray(_aWeatherCorner);
        _gl.BindVertexArray(0);
        _gl.DepthMask(true);
        return count;
    }

    // Three vec4 a light, flat, so the whole array goes up in three calls rather than twelve.
    private readonly float[] _lightPos = new float[LightShaders.Capacity * 4];
    private readonly float[] _lightDir = new float[LightShaders.Capacity * 4];
    private readonly float[] _lightCol = new float[LightShaders.Capacity * 4];
    private int _lightCount;

    /// <inheritdoc/>
    public void SetLights(ReadOnlySpan<GpuLight> lights)
    {
        _lightCount = Math.Min(lights.Length, LightShaders.Capacity);
        for (var i = 0; i < _lightCount; i++)
        {
            var l = lights[i];
            _lightPos[i * 4 + 0] = l.X; _lightPos[i * 4 + 1] = l.Y;
            _lightPos[i * 4 + 2] = l.Z; _lightPos[i * 4 + 3] = l.RangeUnits;
            _lightDir[i * 4 + 0] = l.DirX; _lightDir[i * 4 + 1] = l.DirY;
            _lightDir[i * 4 + 2] = l.DirZ; _lightDir[i * 4 + 3] = l.CosOuter;
            _lightCol[i * 4 + 0] = l.R; _lightCol[i * 4 + 1] = l.G;
            _lightCol[i * 4 + 2] = l.B; _lightCol[i * 4 + 3] = l.CosInner;
        }
    }

    private unsafe void UploadLights(ShaderProgram? program)
    {
        if (program is null) return;
        var count = program.Uniform("uLightCount");
        // A program built before this existed, or one the optimiser stripped them out of
        // because the count is a compile-time nothing, reports -1 and wants nothing uploaded.
        if (count < 0) return;
        _gl.Uniform1(count, _lightCount);
        if (_lightCount == 0) return;
        fixed (float* p = _lightPos) _gl.Uniform4(program.Uniform("uLightPos"), (uint)_lightCount, p);
        fixed (float* p = _lightDir) _gl.Uniform4(program.Uniform("uLightDirCone"), (uint)_lightCount, p);
        fixed (float* p = _lightCol) _gl.Uniform4(program.Uniform("uLightColour"), (uint)_lightCount, p);
    }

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
        _gl.UniformMatrix4(_uViewProj, 1, false, (float*)&m);
        _gl.Uniform2(_uAnchor, frame.AnchorX, frame.AnchorY);
        _gl.Uniform1(_uUnitsPerMetre, frame.UnitsPerMetre);
        _gl.Uniform1(_uGroundUnits, frame.GroundUnitsPerMetre);
        _gl.Uniform3(_uLightDir, frame.LightX, frame.LightY, frame.LightZ);
        UploadLights(_sceneProgram);
        _gl.Uniform1(_uFadeStart, frame.FadeStart);
        _gl.Uniform1(_uFadeEnd, frame.FadeEnd);
        _gl.Uniform1(_uBaseShade, frame.BaseShadeMetres);
        _gl.Uniform1(_uSceneDaylight, frame.Daylight);
        _gl.Uniform1(_sceneProgram.Uniform("uLitByLamps"), frame.LitByLamps);

        if (_uStylePalette >= 0 && _stylePalette is not null)
        {
            fixed (float* p = _stylePalette) _gl.Uniform3(_uStylePalette, BuildingPalette.Count, p);
        }
        if (_uStyleColouring >= 0) _gl.Uniform1(_uStyleColouring, frame.StyleColouring);
        if (_uFacadeDetail >= 0) _gl.Uniform1(_uFacadeDetail, _gpu.BuildingFacades);
        if (_uEye >= 0) _gl.Uniform3(_uEye, frame.EyeX, frame.EyeY, frame.EyeZ);
        if (_uReflections >= 0) _gl.Uniform1(_uReflections, frame.Reflections);
        if (_uSky >= 0) _gl.Uniform3(_uSky, frame.SkyR, frame.SkyG, frame.SkyB);
        if (_uSkyStrength >= 0) _gl.Uniform1(_uSkyStrength, frame.SkyStrength);
        if (_uSkyHaze >= 0) _gl.Uniform1(_uSkyHaze, frame.SkyHaze);
        if (_uSunDir >= 0) _gl.Uniform3(_uSunDir, frame.SunX, frame.SunY, frame.SunZ);

        uint aPos = _aPos, aNormal = _aNormal, aGround = _aGround, aStyle = _aStyle, aWall = _aWall;
        uint iPos = _iPos, iYaw = _iYaw, iScale = _iScale, iColor = _iColor;

        // Divisors belong to the attribute, not the buffer, so they are set once here rather
        // than seven times per mesh in the loop below.
        _gl.VertexAttribDivisor(aPos, 0);
        _gl.VertexAttribDivisor(aNormal, 0);
        _gl.VertexAttribDivisor(aGround, 0);
        _gl.VertexAttribDivisor(aStyle, 0);
        _gl.VertexAttribDivisor(aWall, 0);
        _gl.VertexAttribDivisor(iPos, 1);
        _gl.VertexAttribDivisor(iYaw, 1);
        _gl.VertexAttribDivisor(iScale, 1);
        _gl.VertexAttribDivisor(iColor, 1);
        _gl.EnableVertexAttribArray(aPos);
        _gl.EnableVertexAttribArray(aNormal);
        _gl.EnableVertexAttribArray(aGround);
        _gl.EnableVertexAttribArray(aStyle);
        _gl.EnableVertexAttribArray(aWall);
        _gl.EnableVertexAttribArray(iPos);
        _gl.EnableVertexAttribArray(iYaw);
        _gl.EnableVertexAttribArray(iScale);
        _gl.EnableVertexAttribArray(iColor);

        int drawn = 0;
        foreach (ref readonly var d in draws)
        {
            if (d.InstanceCount <= 0 || !_meshes.TryGetValue(d.Mesh, out var mesh)) continue;

            const uint meshStride = MeshBuilder.Stride * sizeof(float);
            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, mesh.Vbo);
            _gl.VertexAttribPointer(aPos, 3, VertexAttribPointerType.Float, false, meshStride, (void*)0);
            _gl.VertexAttribPointer(aNormal, 3, VertexAttribPointerType.Float, false, meshStride, (void*)(3 * sizeof(float)));
            _gl.VertexAttribPointer(aGround, 1, VertexAttribPointerType.Float, false, meshStride, (void*)(6 * sizeof(float)));
            _gl.VertexAttribPointer(aStyle, 1, VertexAttribPointerType.Float, false, meshStride, (void*)(7 * sizeof(float)));
            _gl.VertexAttribPointer(aWall, 2, VertexAttribPointerType.Float, false, meshStride, (void*)(8 * sizeof(float)));

            _gl.BindBuffer(BufferTargetARB.ArrayBuffer, d.InstanceBuffer);
            int stride = sizeof(SceneInstance);
            _gl.VertexAttribPointer(iPos, 3, VertexAttribPointerType.Float, false, (uint)stride, (void*)0);
            _gl.VertexAttribPointer(iYaw, 1, VertexAttribPointerType.Float, false, (uint)stride, (void*)(3 * sizeof(float)));
            _gl.VertexAttribPointer(iScale, 1, VertexAttribPointerType.Float, false, (uint)stride, (void*)(4 * sizeof(float)));
            _gl.VertexAttribPointer(iColor, 4, VertexAttribPointerType.Float, false, (uint)stride, (void*)(5 * sizeof(float)));

            // A see-through thing reads the depth buffer but does not write it: writing would
            // let it hide whatever is drawn after it, and two of them would blot each other out
            // in whichever order they happened to arrive.
            //
            // Back faces are still culled, and that matters more here than it does for a solid.
            // A draped shape is built with every triangle in both windings, so that a ring wound
            // either way is visible from above; drawn with the culling off, each pixel of it
            // blends twice and a third opaque comes out two thirds. Measured: 68% against the
            // 35% it should be.
            _gl.DepthMask(!d.Translucent);

            _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, mesh.Ebo);
            _gl.DrawElementsInstanced(PrimitiveType.Triangles, (uint)mesh.IndexCount,
                DrawElementsType.UnsignedInt, (void*)0, (uint)d.InstanceCount);
            drawn += d.InstanceCount;
        }

        _gl.DepthMask(true);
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
        _weatherProgram = null;
        _meshes.Clear();
        _sceneVao = 0;
        _weatherVao = _weatherQuad = 0;
        _vao = _gridVbo = _ebo = _flatHeights = _blankOverlay = 0;

        // The context has gone, so these handles must be dropped rather than deleted. Clearing
        // _liveTextures matters too: a detach and re-attach would otherwise try to re-apply
        // anisotropy to texture names belonging to a context that no longer exists.
        _liveTextures.Clear();
        _msaaFbo = _msaaColor = _msaaDepth = 0;
        _msaaWidth = _msaaHeight = 0;
        _msaaActive = false;
        _msaaFailedAt = 0;
        _timerQuery = 0;
        _timerRunning = false;
        _timerOutstanding = false;
        _timerActive = false;
        _lastGpuMs = null;
    }

    public void Dispose()
    {
        ReleaseMsaa();
        ReleaseTimers();
        if (_vao != 0) _gl.DeleteVertexArray(_vao);
        if (_gridVbo != 0) _gl.DeleteBuffer(_gridVbo);
        if (_ebo != 0) _gl.DeleteBuffer(_ebo);
        if (_flatHeights != 0) _gl.DeleteBuffer(_flatHeights);
        if (_blankOverlay != 0) _gl.DeleteTexture(_blankOverlay);
        foreach (var m in _meshes.Values) { _gl.DeleteBuffer(m.Vbo); _gl.DeleteBuffer(m.Ebo); }
        if (_sceneVao != 0) _gl.DeleteVertexArray(_sceneVao);
        _sceneProgram?.Dispose();
        if (_weatherVao != 0) _gl.DeleteVertexArray(_weatherVao);
        if (_weatherQuad != 0) _gl.DeleteBuffer(_weatherQuad);
        _weatherProgram?.Dispose();
        _weatherVao = _weatherQuad = 0;
        _program?.Dispose();
        Forget();
    }
}
