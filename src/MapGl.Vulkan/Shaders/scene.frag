#version 450

layout(location = 0) in vec3 vNormal;
layout(location = 1) in vec3 vColor;
layout(location = 2) in float vFade;
layout(location = 3) in float vUp;

layout(push_constant) uniform ScenePush {
    mat4 viewProj;
    vec4 anchor;
    vec4 light;       // xyz = direction, w = base shade metres
    vec4 fade;        // x = start, y = end, z = daylight
} pc;

layout(location = 0) out vec4 fragColor;

void main()
{
    vec3 n = normalize(vNormal);
    float lit = max(dot(n, pc.light.xyz), 0.0);
    // Lit by the same direction as the terrain hillshade, so a wall facing the light agrees with
    // the ground beside it. The floor keeps unlit faces from going black.
    float shade = mix(0.42, 1.0, lit);

    float upness = clamp(n.z, 0.0, 1.0);    // 1 on a flat roof, 0 on a wall

    float occlusion = 1.0;
    float roof = 0.0;
    if (pc.light.w > 0.0)
    {
        // Ambient occlusion at the foot of a wall, and roofs read lighter than walls with a
        // height cue on top. Switched off for markers and traffic, which are not buildings.
        float ramp = clamp(vUp / pc.light.w, 0.0, 1.0);
        occlusion = mix(mix(0.58, 1.0, ramp), 1.0, upness);
        roof = upness * (0.05 + 0.11 * clamp(vUp / 80.0, 0.0, 1.0));
    }

    vec3 surface = vColor * (shade * occlusion + roof);
    // Night. The directional term flattens as well as darkening, or a wall would go on being
    // lit from one side all night as the sun circled below the horizon.
    // Flat moonlight at night: the directional term goes away with the sun, or a wall would
    // be lit from one side all night while the light circled below the horizon.
    vec3 night = vColor * 0.42 * vec3(0.10, 0.12, 0.18);
    fragColor = vec4(mix(night, surface, pc.fade.z), vFade);
}
