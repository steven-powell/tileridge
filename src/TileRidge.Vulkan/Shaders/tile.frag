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
layout(location = 6) in vec2 vNightUv;
layout(location = 7) in vec2 vDataUv;

layout(set = 0, binding = 0) uniform TileFrame {
    mat4 viewProj;
    vec4 light;        // xyz = direction, w = hillshade strength
    vec4 fade;         // x = start, y = end, z = opacity, w = overlay opacity
    vec4 shadow;       // x = strength, y = ray start offset, z = ray length, w = daylight
    vec4 vectorParams; // x = opacity of the Mapsui vector layer
    vec4 globe;        // x = blend, y = radius in map units, z = centre y over R, w = 1/R
    vec4 sun;          // xyz = the sun, unclamped, in the tangent frame; w = city-lights opacity
    vec4 polar;        // rgb = what the hole at each pole is filled with
    vec4 data;         // x = data-field opacity, y = whether it takes the light
} frame;

// Pushed per tile rather than allocated per tile: the textures change on every draw and a
// descriptor set each would mean a pool to size, reset and run out of.
#ifdef RAY_QUERY
layout(set = 0, binding = 1) uniform accelerationStructureEXT uOccluders;

// The same block tile.vert pushes, declared again here because the shadow ray's clearance is
// set from params.w. Only this variant declares it: the one that does not trace never reads it.
layout(push_constant) uniform TilePush {
    vec4 rect;
    vec4 colorUv;
    vec4 overlayUv;
    vec4 params;       // w = render units between this tile's terrain posts
    vec4 vectorUv;
} tile;
#endif

// The layout has always carried this binding -- the tile and scene pipelines share one -- and
// until the map lights there was nothing in it the ground needed. Declared now because a
// floodlight shines on the ground before it shines on anything else.
layout(set = 0, binding = 2) uniform ScenePalette {
    vec4 colours[8];
    vec4 eye;             // xyz where the eye is in world space, w the reflection strength
    vec4 sky;             // rgb behind the map, which a reflection off glass must agree with
    vec4 lightCount;      // x = how many map lights are set
    vec4 lights[12];      // three a light: xyz+range, dir+cosOuter, rgb+cosInner
} palette;

// The lamps standing on the map. Same arithmetic as LightShaders.Common, which the GL and WebGL
// backends compile; this is the Vulkan spelling of it, reading one buffer rather than three
// uniform arrays. The two have to agree, so a render check compares the backends with lights on.
vec3 mapLights(vec3 world, vec3 n)
{
    int count = int(palette.lightCount.x);
    vec3 sum = vec3(0.0);
    for (int i = 0; i < 4; i++)
    {
        if (i >= count) break;
        vec4 lpos = palette.lights[i * 3 + 0];
        vec4 ldir = palette.lights[i * 3 + 1];
        vec4 lcol = palette.lights[i * 3 + 2];

        vec3 toFrag = world - lpos.xyz;
        float range = lpos.w;
        float dist = length(toFrag);
        if (dist > range || dist < 1e-5) continue;

        vec3 L = toFrag / dist;
        float cone = smoothstep(ldir.w, lcol.w, dot(L, ldir.xyz));
        if (cone <= 0.0) continue;

        // Eased, not squared. See LightShaders.Common, which this is the Vulkan spelling of.
        float t = 1.0 - dist / range;
        float fall = t * t * (3.0 - 2.0 * t);
        float lambert = max(dot(n, -L), 0.0);
        sum += lcol.rgb * cone * fall * (0.35 + 0.65 * lambert);
    }
    return sum;
}

layout(set = 1, binding = 0) uniform sampler2D uTexture;
layout(set = 1, binding = 1) uniform sampler2D uOverlay;
layout(set = 1, binding = 2) uniform sampler2D uVector;
layout(set = 1, binding = 3) uniform sampler2D uNight;
layout(set = 1, binding = 4) uniform sampler2D uData;

// Returns 1 where the sun reaches this point and 1 - strength where something stands in the way.
float sunlight(vec3 n)
{
#ifdef RAY_QUERY
    if (frame.shadow.x <= 0.0) return 1.0;
    rayQueryEXT q;
    // Started a little off the surface: a ray leaving exactly the ground it is shading hits
    // that same triangle and every point shadows itself.
    //
    // Along the normal, not straight up. Straight up clears the surface by the whole offset
    // only where the ground is level; on a cliff face it clears it by the offset times the
    // cosine of the slope, which leaves the ray inside the hill.
    //
    // And how far out is the old offset plus a term for the shape of the ground: how far one
    // quad of the mesh climbs across its own width, which is the post spacing times the tangent
    // of the slope. That is the gap the ray has to clear, because it leaves on the smooth
    // interpolated normal while the only thing it can hit is the flat triangle underneath, and
    // the two part company by about the rise of a quad.
    //
    // Both halves of that matter. Terrain arrives at a few posts to the kilometre out in the
    // mountains and a few to the block in a city, so the gap is a number of posts and not a
    // number of metres - and it goes to nothing as the ground levels out, which is what keeps a
    // tower's shadow reaching the street. On the sunless faces of the Rockies, hundreds of
    // metres to a post and close to vertical, it comes to hundreds of metres. That is what it
    // takes: without it those faces fill with solid black blobs. Not shadow - the hillside
    // shadowing itself.
    float c = clamp(n.z, 0.05, 1.0);
    float tanSlope = min(sqrt(max(1.0 - c * c, 0.0)) / c, 8.0);
    float lift = frame.shadow.y + tile.params.w * 8.0 * tanSlope;
    vec3 origin = vWorld + n * lift;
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

    // Where the sun is for THIS pixel. Same arithmetic as TileShaders.Fragment, which carries
    // the reasoning: one daylight value is right across a few hundred kilometres of flat map
    // and wrong across a third of a planet, the sphere's normal comes back out of the position,
    // and a zero-length sun means nothing is following it.
    vec3 geo = normalize(vWorld + vec3(0.0, 0.0, max(frame.globe.y, 1.0)));
    float globeDay = dot(frame.sun.xyz, frame.sun.xyz) < 0.25
                   ? frame.shadow.w
                   : smoothstep(-0.105, 0.105, dot(geo, frame.sun.xyz));
    float day = clamp(mix(frame.shadow.w, globeDay, frame.globe.x), 0.0, 1.0);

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
        rgb *= mix(1.0, ratio, frame.light.w * (1.0 - frame.globe.x));
    }

    // Cast shadow goes on before the roads, as the hillshade does: a road in shadow should be
    // darkened with the ground it is painted on.
    rgb *= sunlight(normalize(vNormal));

    // The polar caps, painting over the fan the warp stretches across each hole. See the
    // comment in TileShaders.Fragment; 0.9962 is sin(85.051), where Mercator stops.
    if (frame.globe.x > 0.0)
    {
        float sinLat = dot(geo, vec3(0.0, 1.0 / cosh(frame.globe.z), tanh(frame.globe.z)));
        float cap = smoothstep(0.9781, 0.9981, abs(sinLat)) * frame.globe.x;
        if (cap > 0.0)
        {
            rgb = mix(rgb, frame.polar.rgb, cap);
            c.rgb = mix(c.rgb, frame.polar.rgb, cap);
        }
    }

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
    rgb = mix(c.rgb * vec3(0.10, 0.12, 0.18), rgb, day);

    // The cities, on the dark side only. Added, because that is what a light does to the ground.
    if (frame.sun.w > 0.0)
    {
        float dark = 1.0 - day;
        rgb += texture(uNight, vNightUv).rgb * (frame.sun.w * dark * dark);
    }

    // Lamps standing on the map, after the night tint because that is what they are for, and
    // before the overlays because a road label is a drawing on the map rather than ground.
    rgb += c.rgb * mapLights(vWorld, normalize(vNormal));

    // Shade the basemap before the roads go on, so labels stay legible on dark slopes. The
    // overlay is premultiplied, so fading it scales colour and coverage together.
    vec4 o = texture(uOverlay, vOverlayUv) * frame.fade.w;
    rgb = rgb * (1.0 - o.a) + o.rgb;

    // The data field over the ground and its roads, under the caller's own graphics, so a
    // weather icon drawn through the vector layer lands on top of the field it labels.
    // frame.data.y decides whether the field is part of the world - cloud, which goes dark with
    // the ground - or a reading drawn over it, which means what its legend says at any hour.
    vec4 d = texture(uData, vDataUv) * frame.data.x;
    rgb = rgb * (1.0 - d.a) + d.rgb * mix(1.0, max(day, 0.12), frame.data.y);

    // Mapsui's vector layers last, so the caller's own graphics sit on top of the road overlay.
    // Lit by neither the hillshade nor the night tint: they are not ground.
    vec4 v = texture(uVector, vVectorUv) * frame.vectorParams.x;
    rgb = rgb * (1.0 - v.a) + v.rgb;

    fragColor = vec4(rgb, c.a * frame.fade.z * vFade);
}
