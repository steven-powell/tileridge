using System.Numerics;
using System.Runtime.InteropServices;
using MapGl.Terrain;

namespace MapGl.Gl;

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
}

/// <summary>State shared by every tile in a frame, so it is set once rather than per tile.</summary>
public readonly record struct TileFrameUniforms(
    Matrix4x4 ViewProjection,
    float Opacity,
    float OverlayOpacity,
    float Hillshade,
    float LightX, float LightY, float LightZ,
    float FadeStart, float FadeEnd);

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

    /// <summary>Binds the host's framebuffer, sets the viewport and clears.</summary>
    void BeginFrame(int framebuffer, int pixelWidth, int pixelHeight, float r, float g, float b, float a);

    /// <summary>Compiles the tile shader and uploads the shared grid mesh. Called once per context.</summary>
    void CreateResources(TerrainGrid grid);

    uint CreateTexture(int width, int height, ReadOnlySpan<byte> rgba);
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
    void DeleteMesh(uint handle);

    /// <summary>A buffer of <see cref="SceneInstance"/>, rewritten as things move.</summary>
    uint CreateInstanceBuffer(ReadOnlySpan<SceneInstance> instances);
    void UpdateInstanceBuffer(uint handle, ReadOnlySpan<SceneInstance> instances);
    void DeleteInstanceBuffer(uint handle);

    /// <summary>Draws every mesh in the list. Returns the number of instances drawn.</summary>
    int DrawScene(in SceneFrameUniforms frame, ReadOnlySpan<SceneDrawRecord> draws);

    /// <summary>Drops every handle without deleting, for when the context has already gone.</summary>
    void Forget();
}
