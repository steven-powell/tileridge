#version 460
#ifdef RAY_QUERY
// Compiled as a second module. SPIR-V that declares ray query cannot be loaded by a device
// without the feature, so the two variants exist side by side and the pipeline picks one.
#extension GL_EXT_ray_query : require
#endif

layout(location = 0) in vec2 vUv;
layout(location = 1) in vec2 vOverlayUv;
layout(location = 2) in vec3 vNormal;
layout(location = 3) in float vFade;
layout(location = 4) in vec3 vWorld;
layout(location = 5) in vec2 vVectorUv;

layout(set = 0, binding = 0) uniform TileFrame {
    mat4 viewProj;
    vec4 light;        // xyz = direction, w = hillshade strength
    vec4 fade;         // x = start, y = end, z = opacity, w = overlay opacity
    vec4 shadow;       // x = strength, y = ray start offset, z = ray length, w = daylight
    vec4 vectorParams; // x = opacity of the Mapsui vector layer
} frame;

// Pushed per tile rather than allocated per tile: the textures change on every draw and a
// descriptor set each would mean a pool to size, reset and run out of.
#ifdef RAY_QUERY
layout(set = 0, binding = 1) uniform accelerationStructureEXT uOccluders;
#endif

layout(set = 1, binding = 0) uniform sampler2D uTexture;
layout(set = 1, binding = 1) uniform sampler2D uOverlay;
layout(set = 1, binding = 2) uniform sampler2D uVector;

// Returns 1 where the sun reaches this point and 1 - strength where something stands in the way.
float sunlight()
{
#ifdef RAY_QUERY
    if (frame.shadow.x <= 0.0) return 1.0;
    rayQueryEXT q;
    // Started a little above the surface: a ray leaving exactly the ground it is shading hits
    // that same triangle and every point shadows itself.
    vec3 origin = vWorld + vec3(0.0, 0.0, frame.shadow.y);
    rayQueryInitializeEXT(q, uOccluders,
        gl_RayFlagsTerminateOnFirstHitEXT | gl_RayFlagsOpaqueEXT,
        0xFFu, origin, 0.0, normalize(frame.light.xyz), frame.shadow.z);
    rayQueryProceedEXT(q);
    bool blocked = rayQueryGetIntersectionTypeEXT(q, true) != gl_RayQueryCommittedIntersectionNoneEXT;
    return blocked ? 1.0 - frame.shadow.x : 1.0;
#else
    return 1.0;
#endif
}

layout(location = 0) out vec4 fragColor;

void main()
{
    vec4 c = texture(uTexture, vUv);
    vec3 rgb = c.rgb;

    // The daytime colour is worked out at full strength and mixed towards night once, at the
    // end. Fading each effect by the daylight instead is not monotonic: a shadowed pixel at
    // strength 0.8 reads 0.20 by day, 0.34 at mid-twilight and 0.13 at night, so the ground
    // would brighten as the sun went down.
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

    // Cast shadow goes on before the roads, as the hillshade does: a road in shadow should be
    // darkened with the ground it is painted on.
    rgb *= sunlight();

    // Night, as one mix from the finished daytime colour to a flat moonlit one.
    //
    // Not a multiply. A multiply keeps the hillshade and the cast shadows at full strength at
    // midnight, with the light circling a degree under the horizon, so the ground goes on being
    // lit from a direction that turns all night. After dark there is no sun, so there is no
    // relief shading and nothing casting a shadow: everything is the same dim moonlight, and
    // ground that was pitch black in shadow should come UP to that floor, not stay below it.
    //
    // The original fault was neither of these. Fading the strength of each effect by the
    // daylight and then tinting overshoots both ends: at shadow strength 0.8 a shadowed pixel
    // reads 0.20 by day, 0.34 at mid-twilight and 0.13 at night. Mixing between full-strength
    // day and flat night cannot leave that range.
    rgb = mix(c.rgb * vec3(0.10, 0.12, 0.18), rgb, frame.shadow.w);

    // Shade the basemap before the roads go on, so labels stay legible on dark slopes. The
    // overlay is premultiplied, so fading it scales colour and coverage together.
    vec4 o = texture(uOverlay, vOverlayUv) * frame.fade.w;
    rgb = rgb * (1.0 - o.a) + o.rgb;

    // Mapsui's vector layers last, so the caller's own graphics sit on top of the road overlay.
    // Lit by neither the hillshade nor the night tint: they are not ground.
    vec4 v = texture(uVector, vVectorUv) * frame.vectorParams.x;
    rgb = rgb * (1.0 - v.a) + v.rgb;

    fragColor = vec4(rgb, c.a * frame.fade.z * vFade);
}
