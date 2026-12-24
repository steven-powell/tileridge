#version 450
// Rain and snow. Same arithmetic as the GL version in
// TileRidge.Core/Rendering/WeatherShaders.cs; keep the two in step.
//
// Nothing is stored per particle. The only vertex input is four corners of a quad shared by
// every instance, and where each particle sits comes from hashing its own index.

layout(location = 0) in vec2 aCorner;   // x across the streak, -1 to 1; y along it, 0 tail to 1 head

// 128 bytes, exactly the limit every implementation guarantees. That budget is why there is no
// "rain or snow" flag: rain is a long thin quad and snow a short fat one, which the shader can
// see for itself from along against the half width.
layout(push_constant) uniform WeatherPush {
    mat4 viewProj;
    vec4 box0;       // xyz = low corner of the box, w = half width in NDC x
    vec4 boxSize;    // xyz = how far it spans, w = half width in NDC y
    vec4 phase;      // xyz = how far everything has drifted through it, w = brightness
    vec4 along;      // xyz = what a particle is stretched along, w = particle count
} push;

layout(location = 0) out float vAlongQuad;
layout(location = 1) out float vAcrossQuad;
layout(location = 2) out float vShade;

// The same mix-multiply-shift the rest of this renderer hashes with, so a particle keeps its
// place in the box on every backend rather than the box being a different shape of noise on
// each one.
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
    uint id = uint(gl_InstanceIndex);
    uint h1 = mix32(id * 0x9E3779B1u);
    uint h2 = mix32(h1 ^ 0x85EBCA77u);
    uint h3 = mix32(h2 ^ 0xC2B2AE35u);

    // The phase arrives already reduced to its fractional part: taking fract of an absolute
    // distance here loses its low bits once the camera is a long way from the origin, and the
    // rain visibly snaps as you zoom.
    vec3 cell = fract(vec3(unitOf(h1), unitOf(h2), unitOf(h3)) + push.phase.xyz);
    vec3 world = push.box0.xyz + push.boxSize.xyz * cell;

    vec4 head = push.viewProj * vec4(world, 1.0);
    vec4 tail = push.viewProj * vec4(world - push.along.xyz, 1.0);

    vec2 halfWidth = vec2(push.box0.w, push.boxSize.w);
    vec2 hs = head.w > 0.0 ? head.xy / head.w : vec2(0.0);
    vec2 ts = tail.w > 0.0 ? tail.xy / tail.w : vec2(0.0);
    vec2 run = hs - ts;
    float runLen = length(run);
    vec2 dir = runLen > 1e-5 ? run / runLen : vec2(0.0, 1.0);
    vec2 side = vec2(-dir.y, dir.x) * halfWidth;

    // At least as long as it is wide. A snowflake is stretched along almost nothing, so without
    // this the quad has width and no length at all and draws as a sliver one pixel high.
    float minLen = halfWidth.y * 2.0;
    float alongNdc = max(runLen, minLen);

    // Fat and short drifts; thin and long does not. That is what tells snow from rain here,
    // and it costs no push constant to say so.
    float fatness = clamp(minLen / max(runLen, 1e-5), 0.0, 1.0);
    float sway = sin((cell.z + unitOf(h2)) * 12.56637) * fatness;

    // Built around the head, in its own w, rather than interpolated between two clip positions:
    // the tail of a long streak can sit at a very different depth.
    vec4 clip = head;
    clip.xy += (side * aCorner.x
              - dir * alongNdc * (1.0 - aCorner.y)
              + dir * sway * halfWidth * 1.5) * clip.w;
    gl_Position = clip;

    vAlongQuad = aCorner.y;
    vAcrossQuad = aCorner.x;
    vShade = push.phase.w * (0.65 + 0.35 * unitOf(h3));
}
