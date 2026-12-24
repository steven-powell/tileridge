#version 460

layout(location = 0) in vec2 vNdc;
layout(location = 0) out vec4 fragColor;

layout(push_constant) uniform SkyPush {
    vec4 forward;   // xyz the ray through the centre of the frame, w daylight
    vec4 right;     // xyz camera right already scaled by tan(fov/2) * aspect, w haze
    vec4 up;        // xyz camera up already scaled by tan(fov/2), w the sun disc's brightness
    vec4 sun;       // xyz towards the sun, w unused
} pc;

#include "sky.glsl"

void main()
{
    vec3 dir = normalize(pc.forward.xyz + pc.right.xyz * vNdc.x + pc.up.xyz * vNdc.y);
    vec3 c = skyScatter(dir, pc.sun.xyz, pc.forward.w, pc.right.w);

    // The disc itself, only in the sky: a mirrored disc on a tower is a hard white dot, whereas
    // the glare around it reflects perfectly well through the scattering above.
    float cosTheta = dot(dir, pc.sun.xyz);
    float disc = smoothstep(0.99993, 0.99998, cosTheta)
               * smoothstep(-0.02, 0.05, pc.sun.z) * step(0.0, dir.z);
    c += disc * pc.up.w * vec3(1.0, 0.94, 0.84);

    fragColor = vec4(c, 1.0);
}
