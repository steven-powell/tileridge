using System.Numerics;
using System.Runtime.InteropServices;
using TileRidge.Terrain;

namespace TileRidge.Gl;

/// <summary>
/// Everything one tile contributes to a frame, in a blittable layout.
///
/// Laid out this way so the whole draw list can cross a language boundary as one block of bytes.
/// In the browser a call into JavaScript costs about 4.6 microseconds — measured, see
/// docs/web-spikes.md — and the renderer issues roughly thirteen GL calls per tile. Mirroring GL
/// call for call would spend the entire frame budget on crossings at 220 tiles, so the draw list
/// goes over in a single call and the backend walks it.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct TileDrawRecord
{
    public uint Texture;              // basemap texture handle
    public uint Overlay;              // overlay texture handle, 0 for none
    public uint HeightBuffer;         // per-tile terrain buffer, 0 for flat
    public float RectX, RectY, RectW, RectH;      // tile extent, relative to the render origin
    public float ColorScale, ColorU0, ColorV0;    // sub-rectangle into the basemap texture
    public float OverlayScale, OverlayU0, OverlayV0;
    public float UnitsPerMetre;       // vertical scale: Mercator stretch times exaggeration
    public float SkirtDepthMetres;
    public float BaseHeightMetres;    // reference plane for a tile with no elevation yet
    public uint Vector;               // Mapsui vector-layer texture handle, 0 for none
    public float VectorScale, VectorU0, VectorV0;
    public uint Night;                // city-lights texture handle, 0 for none
    public float NightScale, NightU0, NightV0;
    public uint Data;                 // data-field texture handle, 0 for none
    public float DataScale, DataU0, DataV0;
}

/// <summary>State shared by every tile in a frame, so it is set once rather than per tile.</summary>
public readonly record struct TileFrameUniforms(
    Matrix4x4 ViewProjection,
    float Opacity,
    float OverlayOpacity,
    float Hillshade,
    float LightX, float LightY, float LightZ,
    float FadeStart, float FadeEnd,
    /// <summary>
    /// 1 by day, 0 at night. Appended on purpose: every backend reads these as a flat run
    /// of floats, so a field inserted anywhere else would silently shift the ones after it.
    /// </summary>
    float Daylight = 1f,
    /// <summary>Opacity of the Mapsui vector layer, on the same terms. Appended for the same reason.</summary>
    float VectorOpacity = 1f,
    /// <summary>
    /// How far the ground is wrapped onto the globe: 0 is the flat plane and draws exactly as it
    /// always has, 1 is the sphere, and between the two is the morph. Zero means flat on purpose,
    /// so a backend that has not been taught the warp draws today's map rather than nothing.
    /// Appended, with the three that follow, for the reason the two above give.
    /// </summary>
    float Globe = 0f,
    /// <summary>The sphere's radius in map units: the earth's radius times the stretch at the view centre.</summary>
    float GlobeRadius = 0f,
    /// <summary>The view centre's Mercator y over the earth's radius, which is what fixes the latitude.</summary>
    float GlobeYr = 0f,
    /// <summary>One over the earth's radius in metres.</summary>
    float GlobeInvR = 0f,
    /// <summary>
    /// Where the sun is, as a unit vector in the view centre's tangent frame: east, north, up.
    ///
    /// Not the same thing as <c>LightX..LightZ</c>, which is clamped to stay a degree above the
    /// horizon so that the hillshade never lights the ground from underneath. The night side of
    /// a globe is exactly where this one points below the horizon, so it must not be clamped.
    ///
    /// The sun is far enough away to count as infinitely far, so this one vector is its
    /// direction at every point on the earth at once — which is the whole of the terminator:
    /// the dot product with a point's own geocentric normal is the sine of the sun's elevation
    /// there. Appended, with the one below, for the reason the fields above give.
    /// </summary>
    float SunGeoX = 0f, float SunGeoY = 0f, float SunGeoZ = 1f,
    /// <summary>Opacity of the city-lights layer, drawn only where the sun has set.</summary>
    float NightOpacity = 0f,
    /// <summary>
    /// What the hole at each pole is filled with. Mercator stops at 85.051 degrees, so a sphere
    /// built from it is open at both ends; the warp closes the geometry and this is the colour
    /// that goes over the join. Appended, like everything above it.
    /// </summary>
    float PolarR = 0.66f, float PolarG = 0.73f, float PolarB = 0.81f,
    /// <summary>
    /// Opacity of the data field - weather, or whatever a caller has put there.
    ///
    /// Last, like everything added before it, and for the reason <c>Daylight</c> gives: the
    /// browser reads this record as a flat run of floats indexed by hand, so a field inserted
    /// anywhere but the end silently shifts every one after it. Putting these two in front of
    /// the polar colour moved it from index 34 to 36 and turned the caps black, which is how
    /// this comment comes to be here.
    /// </summary>
    float DataOpacity = 0f,
    /// <summary>
    /// Whether the data field takes the light: 1 for something that is really there and should
    /// go dark at night, like cloud; 0 for a reading drawn over the map, like a heat map or a
    /// choropleth, whose colours mean what the legend says whatever the hour.
    /// </summary>
    float DataLit = 0f);

/// <summary>
/// The GL work the map needs, as the engine actually uses it.
///
/// Deliberately not a mirror of OpenGL. Calls that happen a bounded number of times per frame —
/// at most eight texture uploads, a handful of buffer writes — stay one-for-one, because their
/// cost is irrelevant. The per-tile draw loop, the only hot path, is a single call.
/// </summary>
public interface IGlDevice : IDisposable
{
    GlCapabilities Capabilities { get; }

    /// <summary>Depth bits of the framebuffer being drawn into, or 0 when it has no depth buffer.</summary>
    int QueryDepthBits(int framebuffer);

    /// <summary>
    /// The lamps standing on the map for this frame, read by both the tile pass and the scene
    /// pass so the ground and the buildings agree about where the light falls.
    ///
    /// Set once a frame rather than carried in either pass's uniforms: both need the same
    /// values, and both of those structs are read as a flat run of floats by at least one
    /// backend, where twelve more floats a light is exactly the kind of thing that drifts.
    ///
    /// An empty span means none, and then every pass draws what it always drew.
    /// </summary>
    void SetLights(ReadOnlySpan<GpuLight> lights);

    /// <summary>
    /// Takes the optional graphics-card features for this frame, on the thread owning the context.
    ///
    /// Called before <see cref="BeginFrame"/> every frame rather than on change, because the
    /// backend is the only place that knows whether the context can honour a request, and a
    /// window resize can invalidate what it built last frame.
    /// </summary>
    void ApplyGpuOptions(GpuOptions options);

    /// <summary>What the backend actually did with the last <see cref="ApplyGpuOptions"/>.</summary>
    GpuFeatureReport GpuFeatures { get; }

    /// <summary>
    /// Milliseconds the GPU spent on a recent frame, or null when not measured.
    ///
    /// A frame or two behind the one just drawn: reading a timer query for the current frame
    /// would mean waiting for the GPU to catch up, which would make the measurement the cost.
    /// </summary>
    double? LastGpuMilliseconds { get; }

    /// <summary>
    /// Free video memory in MB as the driver reports it, or null where nothing reports it.
    ///
    /// Only NVIDIA's desktop driver answers; ANGLE and WebGL2 do not, and no portable query
    /// exists. The figure is the whole card's free memory, not this process's share.
    /// </summary>
    int? FreeVideoMemoryMb { get; }

    /// <summary>
    /// Whether the frame just finished needs drawing again, clearing the flag as it is read.
    ///
    /// Two causes, both of which would otherwise leave a still view wrong: a multisample resolve
    /// that failed handed the host nothing, and a GPU timing result not yet collected would never
    /// arrive if no further frame were drawn.
    /// </summary>
    bool TakeNeedsRedraw();

    /// <summary>Binds the framebuffer to draw into, sets the viewport and clears.</summary>
    void BeginFrame(int framebuffer, int pixelWidth, int pixelHeight, float r, float g, float b, float a);

    /// <summary>
    /// Finishes the frame: resolves multisampling into the host's framebuffer if it is on.
    ///
    /// Must be called on every path that called <see cref="BeginFrame"/>, including the ones that
    /// draw nothing — otherwise the host is handed back a framebuffer it did not bind, and with
    /// multisampling on the window shows whatever it held before.
    /// </summary>
    void EndFrame();

    /// <summary>Compiles the tile shader and uploads the shared grid mesh. Called once per context.</summary>
    void CreateResources(TerrainGrid grid);

    uint CreateTexture(int width, int height, ReadOnlySpan<byte> rgba);

    /// <summary>
    /// Whether a handle from <see cref="CreateTexture"/> can be drawn with yet.
    /// 
    /// True immediately on a backend that uploads inline, which is why the default says so. A
    /// backend that uploads on another thread hands back a handle before the pixels have
    /// reached the card, and a tile holding one of those has to go on borrowing its coarser
    /// ancestor — without this it would stop borrowing, find nothing to draw, and blink to
    /// background for a frame or two every time a tile arrived.
    /// </summary>
    bool IsTextureReady(uint handle) => true;

    /// <summary>
    /// Textures handed out but not yet on the card. Zero on a backend that uploads inline.
    ///
    /// Reported so the engine keeps asking for frames while uploads are in flight: on a host
    /// that draws only when asked, nothing would redraw when the last one landed.
    /// </summary>
    int TextureUploadsPending => 0;
    void DeleteTexture(uint handle);

    /// <summary>A per-tile terrain buffer of interleaved (height, dh/du, dh/dv).</summary>
    uint CreateVertexBuffer(ReadOnlySpan<float> data);
    void UpdateVertexBuffer(uint handle, ReadOnlySpan<float> data);
    void DeleteVertexBuffer(uint handle);

    /// <summary>Draws the whole list. Returns how many tiles were drawn.</summary>
    int DrawTiles(in TileFrameUniforms frame, ReadOnlySpan<TileDrawRecord> tiles);

    // ---- solid models: vehicles, people, extruded buildings ----------------------
    //
    // One path serves both, because they are the same thing to the GPU: a triangle mesh with
    // normals, drawn some number of times. A building is a mesh drawn once; a car is a mesh
    // drawn three hundred times from an instance buffer. Keeping it to two calls a frame
    // matters for the same reason DrawTiles does — in the browser each call costs microseconds.

    /// <summary>Uploads a mesh of interleaved position and normal, with 32-bit indices.</summary>
    uint CreateMesh(ReadOnlySpan<float> positionsAndNormals, ReadOnlySpan<uint> indices);

    /// <summary>
    /// The colour of each building style, as rgb triples, for the scene pass to look up.
    ///
    /// Set when it changes rather than every frame, because it changes when someone moves a
    /// colour picker and not otherwise. Deliberately not a field of
    /// <see cref="SceneFrameUniforms"/>: that struct goes to the card as raw bytes and is walked
    /// by index in JavaScript, so an array reference inside it would change its size and shift
    /// every uniform after it — which is exactly what happened on the first attempt.
    /// </summary>
    void SetStylePalette(ReadOnlySpan<float> rgb) { }
    void DeleteMesh(uint handle);

    /// <summary>A buffer of <see cref="SceneInstance"/>, rewritten as things move.</summary>
    uint CreateInstanceBuffer(ReadOnlySpan<SceneInstance> instances);
    void UpdateInstanceBuffer(uint handle, ReadOnlySpan<SceneInstance> instances);
    void DeleteInstanceBuffer(uint handle);

    /// <summary>Draws every mesh in the list. Returns the number of instances drawn.</summary>
    int DrawScene(in SceneFrameUniforms frame, ReadOnlySpan<SceneDrawRecord> draws);

    /// <summary>
    /// Draws rain or snow: one instanced quad per particle, positions worked out in the shader
    /// from each particle's own index.
    ///
    /// <para>Last in the frame, over everything else. The depth buffer is read so a drop behind
    /// a building is hidden by it, but not written, so one drop never masks the one behind it.
    /// Blended, and with no culling: a quad turned edge-on by the wind still has to draw.</para>
    ///
    /// <para>Returns how many particles were drawn, which is zero when
    /// <see cref="WeatherUniforms.Count"/> is.</para>
    /// </summary>
    int DrawWeather(in WeatherUniforms weather);

    /// <summary>
    /// Draws the sky: one triangle over the whole frame, with the atmosphere evaluated per pixel.
    ///
    /// <para>First in the frame, before any tile. The ground's distance fade is a fade to alpha,
    /// so what a faded tile blends onto has to be already drawn; putting the sky last and masking
    /// it by depth would leave the faded band sitting on the clear colour instead. Depth is
    /// neither read nor written, and nothing is blended: this pass replaces the clear.</para>
    ///
    /// <para>Returns 1 when it drew and 0 when it did not, so a caller can tell the difference
    /// between a sky that is switched off and a backend that has no sky at all.</para>
    /// </summary>
    int DrawSky(in SkyUniforms sky) => 0;

    /// <summary>Drops every handle without deleting, for when the context has already gone.</summary>
    void Forget();
}
