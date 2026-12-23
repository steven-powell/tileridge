// 460, not 450: GL_EXT_ray_query needs it, and the version line cannot be chosen by a macro
// because it has to come before any preprocessing. The non-tracing variant is built from the
// same file and so is 460 as well; it declares nothing 460 provides.
#version 460
#ifdef RAY_QUERY
// Compiled as a second module. SPIR-V that declares ray query cannot be loaded by a device
// without the feature, so the two variants exist side by side and the pipeline picks one.
#extension GL_EXT_ray_query : require
#endif

layout(location = 0) in vec3 vNormal;
layout(location = 1) in vec3 vColor;
layout(location = 2) in float vFade;
layout(location = 3) in float vUp;
layout(location = 4) in vec3 vModel;
layout(location = 5) in vec3 vWorld;
layout(location = 6) in float vRoof;

layout(push_constant) uniform ScenePush {
    mat4 viewProj;
    vec4 anchor;
    vec4 light;       // xyz = direction, w = base shade metres
    vec4 fade;        // x = start, y = end, z = daylight, w = facade detail
    vec4 shadow;      // x = strength, y = normal offset in world units, z = ray length
} pc;

#ifdef RAY_QUERY
// The same structure the terrain pass traces against: every building and every terrain tile the
// frame drew. Buildings have cast into it since facades went in; this is them receiving.
layout(set = 0, binding = 1) uniform accelerationStructureEXT uOccluders;
#endif

/// 1 where the sun reaches this point, 1 - strength where a building or a hill stands in the way.
float sunlight(vec3 n)
{
#ifdef RAY_QUERY
    if (pc.shadow.x <= 0.0) return 1.0;
    // Along the surface normal, not straight up as the terrain pass does: a point on a wall
    // lifted vertically is still on that wall, and its ray leaves through the wall it stands on.
    // Every sunlit facade in the city came out shadowed until this was along the normal.
    vec3 origin = vWorld + n * pc.shadow.y;
    rayQueryEXT q;
    rayQueryInitializeEXT(q, uOccluders,
        gl_RayFlagsTerminateOnFirstHitEXT | gl_RayFlagsOpaqueEXT,
        0xFFu, origin, 0.0, normalize(pc.light.xyz), pc.shadow.z);
    rayQueryProceedEXT(q);
    bool blocked = rayQueryGetIntersectionTypeEXT(q, true) != gl_RayQueryCommittedIntersectionNoneEXT;
    return blocked ? 1.0 - pc.shadow.x : 1.0;
#else
    return 1.0;
#endif
}

layout(location = 0) out vec4 fragColor;

// A cheap, stable hash. Used per window pane, so it has to give the same answer for the same
// pane every frame — a hash of the pane's integer coordinates does, where anything derived from
// the screen would crawl as the camera moves.
float paneHash(vec2 cell)
{
    return fract(sin(dot(cell, vec2(127.1, 311.7))) * 43758.5453);
}

// One edge of a stripe, faded over roughly a pixel.
//
// Every edge in here is antialiased against the size of a pixel in metres rather than drawn
// hard. Without it a three-metre window grid turns into a shimmering moire the moment the
// building is more than a few hundred metres away, which is most of the time on a tilted map.
float band(float x, float lo, float hi, float px)
{
    float w = max(px, 1e-4);
    return smoothstep(lo - w, lo + w, x) * (1.0 - smoothstep(hi - w, hi + w, x));
}

/// Windows, mullions, floor bands and a little grain, from where the pixel sits on the wall.
///
/// Returns a multiplier on the wall colour; `glow` comes back as the light coming out of a
/// window after dark.
float facade(out vec3 glow)
{
    glow = vec3(0.0);
    vec3 n = normalize(vNormal);
    float upness = max(clamp(n.z, 0.0, 1.0), vRoof);

    // Along the wall, in metres. The tangent is the horizontal perpendicular of the wall normal,
    // so this runs left to right across the face whichever way the face points.
    vec2 tangent = normalize(vec2(-n.y, n.x) + vec2(1e-6));
    float u = dot(vModel.xy, tangent);
    float v = vModel.z;

    // How many metres a pixel covers here. This is what keeps the pattern from aliasing.
    float pxU = fwidth(u);
    float pxV = fwidth(v);

    const float FloorHeight = 3.4;    // metres, about right for an office floor
    const float WindowPitch = 3.0;

    // Fade the whole pattern out as a pane approaches the size of a pixel. Below that there is
    // no detail to show, only noise, and a flat wall is the honest answer.
    float detail = 1.0 - smoothstep(0.35, 1.1, max(pxU / WindowPitch, pxV / FloorHeight));
    if (detail <= 0.001) return 1.0;

    // ---- roofs ----
    //
    // No windows on a roof. A little large-scale mottle instead, so a block of flat roofs does
    // not read as one poured slab.
    vec2 roofCell = floor(vModel.xy / 6.0);
    float roofGrain = mix(0.94, 1.06, paneHash(roofCell));
    float roofFactor = mix(1.0, roofGrain, detail);

    // ---- walls ----
    float uCell = u / WindowPitch;
    float vCell = v / FloorHeight;
    vec2 pane = vec2(floor(uCell), floor(vCell));
    float uf = fract(uCell);
    float vf = fract(vCell);

    // The glass itself, inset from the pane so the mullions read as frame.
    float window = band(uf, 0.17, 0.83, pxU / WindowPitch)
                 * band(vf, 0.30, 0.88, pxV / FloorHeight);

    // The floor slab between storeys: a slightly lighter band at the bottom of each pane.
    float slab = band(vf, 0.02, 0.14, pxV / FloorHeight);

    // Grain, so a large blank wall is not perfectly even.
    float grain = mix(0.97, 1.03, paneHash(pane * vec2(1.0, 3.7)));

    // Glass is darker than the wall by day and varies pane to pane, which is most of what makes
    // a facade read as a facade rather than as a grid drawn on a box.
    float glassTone = mix(0.34, 0.62, paneHash(pane + vec2(11.0, 7.0)));
    float wallFactor = mix(1.0, glassTone, window)
                     * mix(1.0, 1.08, slab)
                     * grain;
    wallFactor = mix(1.0, wallFactor, detail);

    // After dark, some of the windows are on. A warm light, only where there is glass, and only
    // on the share of panes the hash picks out.
    float night = 1.0 - clamp(pc.fade.z, 0.0, 1.0);
    if (night > 0.01)
    {
        float h = paneHash(pane + vec2(3.0, 19.0));
        float lit = step(0.72, h);
        // Rooms are not all lit to the same level, and a row of identically bright rectangles
        // reads as a texture rather than as windows.
        float brightness = mix(0.35, 1.0, paneHash(pane + vec2(29.0, 5.0)));
        // (1 - upness), because a flat roof has no windows in it. Without this the glow was
        // computed from the wall pattern and laid across every roof as bright horizontal bars.
        glow = vec3(1.0, 0.84, 0.58)
             * (window * lit * brightness * night * detail * 0.62 * (1.0 - upness));
    }

    return mix(wallFactor, roofFactor, upness);
}

void main()
{
    vec3 n = normalize(vNormal);
    float lit = max(dot(n, pc.light.xyz), 0.0);
    // Only a face the sun can see is worth asking about. A face turned away is already at the
    // floor, and a ray from it would hit its own building and darken it a second time.
    if (lit > 0.0) lit *= sunlight(n);
    // Lit by the same direction as the terrain hillshade, so a wall facing the light agrees with
    // the ground beside it. The floor keeps unlit faces from going black.
    float shade = mix(0.42, 1.0, lit);

    // 1 on a flat roof and on a pitched one, 0 on a wall.
    float upness = max(clamp(n.z, 0.0, 1.0), vRoof);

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

    // Procedural windows, mullions and grain. Buildings only: pc.light.w is the wall-shading
    // height, which is zero for traffic, people and markers, so none of them get windows.
    vec3 glow = vec3(0.0);
    float detail = 1.0;
    if (pc.fade.w > 0.0 && pc.light.w > 0.0)
    {
        vec3 g;
        detail = mix(1.0, facade(g), pc.fade.w);
        glow = g * pc.fade.w;
    }

    vec3 surface = vColor * (shade * occlusion + roof) * detail;
    // Night. The directional term flattens as well as darkening, or a wall would go on being
    // lit from one side all night as the sun circled below the horizon.
    // Flat moonlight at night: the directional term goes away with the sun, or a wall would
    // be lit from one side all night while the light circled below the horizon.
    // Buildings keep a little more light at night than the ground does: a city is never truly
    // black, and without this the towers lost their silhouettes entirely and the lit windows
    // floated in nothing.
    //
    // Scaled by the facade strength, deliberately. It exists to give the lit windows something
    // to sit against, so with facades off it should not apply — and it must not, because
    // OpenGL's scene shader has no facades and the two backends are compared pixel for pixel.
    float cityFloor = 1.0 + 1.1 * clamp(pc.fade.w, 0.0, 1.0) * step(0.001, pc.light.w);
    vec3 night = vColor * 0.42 * vec3(0.10, 0.12, 0.18) * cityFloor;
    // Lit windows are added after the night mix, because they are light coming out of the
    // building rather than sunlight falling on it: the darker it gets, the more they matter.
    fragColor = vec4(mix(night, surface, pc.fade.z) + glow, vFade);
}
