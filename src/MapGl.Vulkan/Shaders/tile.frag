#version 450

layout(location = 0) in vec2 vUv;
layout(location = 1) in vec2 vOverlayUv;
layout(location = 2) in vec3 vNormal;
layout(location = 3) in float vFade;

layout(set = 0, binding = 0) uniform TileFrame {
    mat4 viewProj;
    vec4 light;        // xyz = direction, w = hillshade strength
    vec4 fade;         // x = start, y = end, z = opacity, w = overlay opacity
} frame;

// Pushed per tile rather than allocated per tile: the textures change on every draw and a
// descriptor set each would mean a pool to size, reset and run out of.
layout(set = 1, binding = 0) uniform sampler2D uTexture;
layout(set = 1, binding = 1) uniform sampler2D uOverlay;

layout(location = 0) out vec4 fragColor;

void main()
{
    vec4 c = texture(uTexture, vUv);
    vec3 rgb = c.rgb;

    if (frame.light.w > 0.0)
    {
        vec3 n = normalize(vNormal);
        float lit = max(dot(n, frame.light.xyz), 0.0);
        // Flat ground has n = (0,0,1), so dot() is exactly the light's z. Dividing by it keeps
        // level ground at its original colour and makes the effect purely relief.
        float ratio = lit / max(frame.light.z, 1e-3);
        // Only ever darkens, as a cartographic hillshade does; the floor is ambient light.
        ratio = clamp(ratio, 0.30, 1.0);
        rgb *= mix(1.0, ratio, frame.light.w);
    }

    // Shade the basemap before the roads go on, so labels stay legible on dark slopes. The
    // overlay is premultiplied, so fading it scales colour and coverage together.
    vec4 o = texture(uOverlay, vOverlayUv) * frame.fade.w;
    rgb = rgb * (1.0 - o.a) + o.rgb;
    fragColor = vec4(rgb, c.a * frame.fade.z * vFade);
}
