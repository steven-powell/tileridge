namespace TileRidge.Rendering;

/// <summary>
/// The weather pass: one instanced quad per raindrop or snowflake, with every position worked
/// out from the particle's own index.
///
/// <para>Nothing is stored per particle. The only buffer is four corners of a unit quad, shared
/// by every instance, so changing the intensity changes the instance count and nothing else —
/// no allocation, no upload, and in a browser no interop crossing.</para>
///
/// <para>Written once for desktop GL, GLES and WebGL, with the version line supplied by the
/// backend, exactly as the tile and scene shaders are.</para>
/// </summary>
public static class WeatherShaders
{
    /// <summary>
    /// Vertex. Hashes the instance index into a position in the box, stretches the quad along
    /// the fall direction in clip space, and widens it perpendicular to that on screen.
    /// </summary>
    public const string Vertex = """
        precision highp float;
        precision highp int;

        // x is across the streak, -1 to 1; y is along it, 0 at the tail and 1 at the head.
        in vec2 aCorner;

        uniform mat4 uViewProj;
        uniform vec3 uBoxOrigin;
        uniform vec3 uBoxSize;
        uniform vec3 uPhase;
        uniform vec3 uAlong;
        uniform vec2 uHalfWidthNdc;
        uniform float uBrightness;

        out float vAlongQuad;
        out float vAcrossQuad;
        out float vShade;

        // The same mix-multiply-shift the rest of this renderer hashes with, so a particle
        // keeps its place in the box on every backend rather than the box being a different
        // shape of noise on each.
        uint mix32(uint h)
        {
            h ^= h >> 16; h *= 0x7FEB352Du;
            h ^= h >> 15; h *= 0x846CA68Bu;
            h ^= h >> 16;
            return h;
        }

        float unitOf(uint h) { return float(h >> 8) * (1.0 / 16777216.0); }

        void main()
        {
            uint id = uint(gl_InstanceID);
            uint h1 = mix32(id * 0x9E3779B1u);
            uint h2 = mix32(h1 ^ 0x85EBCA77u);
            uint h3 = mix32(h2 ^ 0xC2B2AE35u);

            // Where it sits in the box, wrapped. The phase arrives already reduced to its
            // fractional part on the CPU: taking fract of an absolute distance here loses its
            // low bits the moment the camera is a long way from the origin, and the rain
            // visibly snaps as you zoom.
            vec3 cell = fract(vec3(unitOf(h1), unitOf(h2), unitOf(h3)) + uPhase);
            vec3 world = uBoxOrigin + uBoxSize * cell;

            vec4 head = uViewProj * vec4(world, 1.0);
            vec4 tail = uViewProj * vec4(world - uAlong, 1.0);

            // Across the streak, measured on screen so a drop keeps its width however far away
            // it is. A streak seen end-on projects to nothing, so the direction falls back to
            // straight up rather than dividing by zero.
            vec2 hs = head.w > 0.0 ? head.xy / head.w : vec2(0.0);
            vec2 ts = tail.w > 0.0 ? tail.xy / tail.w : vec2(0.0);
            vec2 run = hs - ts;
            float runLen = length(run);
            vec2 dir = runLen > 1e-5 ? run / runLen : vec2(0.0, 1.0);
            vec2 side = vec2(-dir.y, dir.x) * uHalfWidthNdc;

            // At least as long as it is wide. A snowflake is stretched along almost nothing, so
            // without this the quad has width and no length at all and draws as a sliver one
            // pixel high — which is what snow looked like until a check counted it.
            float minLen = uHalfWidthNdc.y * 2.0;
            float alongNdc = max(runLen, minLen);

            // Fat and short drifts; thin and long does not. That is what tells snow from rain
            // here, and it costs no uniform to say so.
            float fatness = clamp(minLen / max(runLen, 1e-5), 0.0, 1.0);
            float sway = sin((cell.z + unitOf(h2)) * 12.56637) * fatness;

            // Built around the head, in its own w, rather than interpolated between two clip
            // positions: the tail of a long streak can sit at a very different depth.
            vec4 clip = head;
            clip.xy += (side * aCorner.x
                      - dir * alongNdc * (1.0 - aCorner.y)
                      + dir * sway * uHalfWidthNdc * 1.5) * clip.w;
            gl_Position = clip;

            vAlongQuad = aCorner.y;
            vAcrossQuad = aCorner.x;
            // A little variety, so a downpour is not one flat shade of grey.
            vShade = uBrightness * (0.65 + 0.35 * unitOf(h3));
        }
        """;

    /// <summary>
    /// Fragment. Soft at the edges and faded towards the tail, which is what keeps a two
    /// triangle quad from reading as a two triangle quad.
    /// </summary>
    public const string Fragment = """
        precision highp float;

        in float vAlongQuad;
        in float vAcrossQuad;
        in float vShade;

        out vec4 fragColor;

        void main()
        {
            // Across: 1 in the middle, 0 at the edges. Along: brightest at the head.
            float across = 1.0 - abs(vAcrossQuad);
            float along = 0.35 + 0.65 * vAlongQuad;
            // No discard, so this matches the Vulkan version exactly: there, glslc turns one
            // into a capability the device does not have. A corner fragment blends as nothing.
            float a = across * across * along * vShade;
            fragColor = vec4(vec3(0.86, 0.90, 0.96) * (0.5 + 0.5 * vShade), a);
        }
        """;

    /// <summary>The one buffer the pass uses: two triangles, shared by every particle.</summary>
    public static readonly float[] QuadCorners =
    [
        -1f, 0f,   1f, 0f,   1f, 1f,
        -1f, 0f,   1f, 1f,  -1f, 1f,
    ];
}
