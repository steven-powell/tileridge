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
layout(location = 7) in float vVariant;
layout(location = 8) in vec2 vWall;
layout(location = 9) in vec3 vWorldPos;

layout(push_constant) uniform ScenePush {
    mat4 viewProj;
    vec4 anchor;
    vec4 light;       // xyz = direction, w = base shade metres
    vec4 fade;        // x = start, y = end, z = daylight, w = facade detail
    vec4 shadow;      // x = strength, y = normal offset in world units, z = ray length
} pc;

// Declared here as well as in the vertex stage, which reads the palette: this stage needs the
// two vec4 after it, where the eye and the colour behind the map live. Same binding, same
// layout, so one buffer serves both.
layout(set = 0, binding = 2) uniform ScenePalette {
    vec4 colours[8];
    vec4 eye;             // xyz where the eye is in world space, w the reflection strength
    vec4 sky;             // rgb behind the map, which a reflection off glass must agree with
} palette;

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

/// How much of what this pane reflects is something solid rather than open sky, 0 to 1.
///
/// A ray query returns whether a ray hit and how far away, not what colour the thing it hit
/// is — there is no shading at the hit. So this is not a mirror image: it says the glass is
/// pointed at a building rather than at the sky, and the caller darkens the reflection by
/// that. In a street of towers that is most of the difference between glass and a mirror,
/// and it is the one thing a card without ray query cannot do here.
///
/// Fades with distance, so a tower far across the water does not flatten the whole pane.
float reflectionBlocked(vec3 dir)
{
#ifdef RAY_QUERY
    if (pc.shadow.x <= 0.0) return 0.0;
    // Along the reflected ray, off the surface by the same offset the sun ray uses, or every
    // pane finds the wall it is part of.
    vec3 origin = vWorld + dir * pc.shadow.y;
    // Shorter than the sun ray: what matters is the building over the road, and a long ray
    // through a dense city hits something from nearly every pane, which flattens the lot.
    float reach = pc.shadow.z * 0.25;
    rayQueryEXT q;
    rayQueryInitializeEXT(q, uOccluders,
        gl_RayFlagsTerminateOnFirstHitEXT | gl_RayFlagsOpaqueEXT,
        0xFFu, origin, 0.0, dir, reach);
    rayQueryProceedEXT(q);
    if (rayQueryGetIntersectionTypeEXT(q, true) == gl_RayQueryCommittedIntersectionNoneEXT)
        return 0.0;
    float t = rayQueryGetIntersectionTEXT(q, true);
    return 1.0 - smoothstep(0.0, reach, t);
#else
    return 0.0;
#endif
}

layout(location = 0) out vec4 fragColor;

// A cheap, stable hash. Used per window pane, so it has to give the same answer for the
// same pane every frame — a hash of the pane's whole-number coordinates does, where
// anything derived from the screen would crawl as the camera moves.
//
// Integers, not the usual fract(sin(dot(...)) * large). That one is catastrophically
// sensitive to how sin() is implemented: the argument is large, so a last-bit
// difference in sin moves the result anywhere in 0..1, and two drivers that both
// compute sin correctly disagree on the hash. Measured on this card, the GLSL and the
// SPIR-V builds of exactly this shader put 4.09% of a daylit city on different pixels
// and 13.72% of the same city at night, because the lit-or-dark decision flipped pane
// by pane. This is exact integer arithmetic and gives the same answer everywhere.
float paneHash(vec2 cell)
{
    // Offset into the positive before narrowing: a roof's coordinates run negative,
    // and the conversion to uint of a negative value is not something to rely on.
    uvec2 c = uvec2(ivec2(floor(cell)) + 4096);
    uint h = c.x * 73856093u ^ c.y * 19349663u;
    h ^= h >> 13; h *= 1274126177u; h ^= h >> 16;
    return float(h & 0xFFFFFFu) * (1.0 / 16777216.0);
}

// One edge of a stripe, faded over roughly a pixel. Every edge in the facade is
// antialiased against the size of a pixel rather than drawn hard: without it a window
// grid turns into a shimmering moire the moment a building is more than a few hundred
// metres away, which is most of the time on a tilted map.
float band(float x, float lo, float hi, float px)
{
    float w = max(px, 1e-4);
    return smoothstep(lo - w, lo + w, x) * (1.0 - smoothstep(hi - w, hi + w, x));
}

/// Windows, mullions, floor bands and a little grain, from where the pixel sits on the
/// wall. Returns a multiplier on the wall colour; `glow` comes back as the light coming
/// out of a window after dark.
///
/// The coordinates come from the mesh, not from projecting the position onto an axis:
/// one unit is one bay across and one storey up, whole at every corner and at the eaves.
float facade(float upness, out vec3 glow, out float glass)
{
    glow = vec3(0.0);
    glass = 0.0;

    vec2 cell = vWall;
    float pxU = fwidth(cell.x);
    float pxV = fwidth(cell.y);

    // Fade the pattern out as a pane approaches the size of a pixel. Below that there is
    // no detail to show, only noise, and a flat wall is the honest answer.
    float detail = 1.0 - smoothstep(0.35, 1.1, max(pxU, pxV));
    // Past this the panes are smaller than a pixel and the pattern is gone, but the wall
    // is still glass: a distant tower has to keep its sheen, or a skyline loses exactly
    // the thing that makes it read as glass. Fall back to the variant's glass fraction.
    float wideFar = step(0.5, vVariant) * (1.0 - step(1.5, vVariant));
    float blankFar = step(2.5, vVariant);
    float farGlass = mix(mix(0.42, 0.74, wideFar), 0.10, blankFar) * (1.0 - upness);
    if (detail <= 0.001) { glass = farGlass; return 1.0; }

    // ---- roofs ----
    // No windows on a roof. A little large-scale mottle instead, so a block of flat
    // roofs does not read as one poured slab.
    float roofGrain = mix(0.94, 1.06, paneHash(floor(vWall * 0.7) + vec2(5.0, 11.0)));
    float roofFactor = mix(1.0, roofGrain, detail);

    // ---- walls ----
    vec2 pane = floor(cell);
    float uf = fract(cell.x);
    float vf = fract(cell.y);

    // How much of the bay is glass, and how tall the glass is, by variant:
    // 0 domestic, 1 curtain wall, 2 tall, 3 blank.
    float wide = step(0.5, vVariant) * (1.0 - step(1.5, vVariant));   // 1 on curtain wall
    float tall = step(1.5, vVariant) * (1.0 - step(2.5, vVariant));   // 1 on tall
    float blank = step(2.5, vVariant);                                 // 1 on blank

    float uLo = mix(0.17, 0.06, wide);
    float uHi = mix(0.83, 0.94, wide);
    uLo = mix(uLo, 0.36, tall);
    uHi = mix(uHi, 0.64, tall);
    float vLo = mix(0.30, 0.22, wide);
    float vHi = mix(0.88, 0.80, wide);
    vLo = mix(vLo, 0.18, tall);
    vHi = mix(vHi, 0.92, tall);

    float window = band(uf, uLo, uHi, pxU) * band(vf, vLo, vHi, pxV);
    // A works has almost no glass: one high strip rather than a grid.
    window = mix(window, band(vf, 0.62, 0.80, pxV) * band(uf, 0.1, 0.9, pxU) * 0.6, blank);

    // The floor slab between storeys: a slightly lighter band at the bottom of each.
    float slab = band(vf, 0.02, 0.14, pxV);

    // Grain, so a large blank wall is not perfectly even.
    float grain = mix(0.97, 1.03, paneHash(pane * vec2(1.0, 3.7)));

    // Glass is darker than the wall by day and varies pane to pane, which is most of
    // what makes a facade read as a facade rather than a grid drawn on a box.
    float glassTone = mix(0.34, 0.62, paneHash(pane + vec2(11.0, 7.0)));
    glassTone = mix(glassTone, mix(0.22, 0.44, paneHash(pane + vec2(3.0, 2.0))), wide);
    float wallFactor = mix(1.0, glassTone, window)
                     * mix(1.0, 1.08, slab)
                     * grain;
    wallFactor = mix(1.0, wallFactor, detail);

    // After dark, some windows are on: a warm light, only where there is glass, and
    // only on the share of panes the hash picks out.
    float night = 1.0 - clamp(pc.fade.z, 0.0, 1.0);
    if (night > 0.01)
    {
        float lit = step(mix(0.72, 0.55, wide), paneHash(pane + vec2(3.0, 19.0)));
        float brightness = mix(0.35, 1.0, paneHash(pane + vec2(29.0, 5.0)));
        // (1 - upness), because a flat roof has no windows in it.
        glow = vec3(1.0, 0.84, 0.58)
             * (window * lit * brightness * night * detail * 0.62 * (1.0 - upness));
    }

    // How much of this pixel is glass: the window mask near to, the variant's share far
    // off, and never on a roof.
    glass = mix(farGlass, window * (1.0 - upness), detail);

    return mix(wallFactor, roofFactor, upness);
}

/// What a ray leaving the surface sees, when nothing is in its way.
///
/// Built from the colour behind the map rather than from an invented blue, because that
/// colour is what the backdrop actually draws: glass pointed at the sky has to match the
/// sky beside it. Paler towards the horizon, the way haze is, and brighter towards the
/// sun. Daylight scales it, so at night glass reflects almost nothing and the lit windows
/// carry the building instead.
vec3 environment(vec3 dir)
{
    float up = clamp(dir.z, 0.0, 1.0);
    // Haze: the same hue, lifted towards white, strongest along the horizon.
    vec3 haze = mix(palette.sky.rgb, vec3(1.0), 0.32);
    vec3 env = mix(haze, palette.sky.rgb * 1.6, pow(up, 0.65));
    // The sun's own disc, broad and soft: a sheet of glass turned towards it goes bright
    // across the whole pane rather than at one point.
    float toSun = max(dot(dir, pc.light.xyz), 0.0);
    env += vec3(1.0, 0.93, 0.80) * pow(toSun, 48.0) * 1.6;
    env += vec3(1.0, 0.95, 0.86) * pow(toSun, 6.0) * 0.30;
    return env * clamp(pc.fade.z, 0.0, 1.0);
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
    float glass = 0.0;
    if (pc.fade.w > 0.0 && pc.light.w > 0.0)
    {
        vec3 g; float gl;
        detail = mix(1.0, facade(upness, g, gl), pc.fade.w);
        glow = g * pc.fade.w;
        glass = gl * pc.fade.w;
    }

    vec3 surface = vColor * (shade * occlusion + roof) * detail;

    // Reflection. Only on glass, and only as much of it as the angle gives: a pane seen face on
    // is mostly transparent and shows the room behind, while the same pane seen along the wall
    // is a mirror. The same arithmetic as the shared shader, so the two agree pixel for pixel.
    float reflectStrength = palette.eye.w;
    if (reflectStrength > 0.0 && glass > 0.0)
    {
        vec3 toEye = palette.eye.xyz - vWorldPos;
        float lenToEye = length(toEye);
        if (lenToEye > 1e-6)
        {
            vec3 v = toEye / lenToEye;
            // Written out rather than with faceforward, whose argument order is easy to get
            // backwards — and when it is, every pane comes out fully reflective.
            vec3 fn = dot(n, v) < 0.0 ? -n : n;
            float cosA = clamp(dot(fn, v), 0.0, 1.0);
            // Schlick. Plain window glass reflects about 4% of what is in front of it;
            // the coated glass a curtain wall is made of reflects far more, which is
            // why a glass tower is a mirror from across the street and a house window
            // is not. Without the distinction the towers this is for barely change.
            float coated = step(0.5, vVariant) * (1.0 - step(1.5, vVariant));
            float f0 = mix(0.04, 0.10, coated);
            float fresnel = f0 + (1.0 - f0) * pow(1.0 - cosA, 5.0);
            vec3 env = environment(reflect(-v, fn));
            // What the glass is pointed at, where this card can ask. A pane facing another
            // tower reflects the tower, not the sky, and that is most of what tells a street
            // of glass apart from a street of mirrors.
            env = mix(env, env * 0.18, reflectionBlocked(reflect(-v, fn)));
            surface = mix(surface, env, clamp(fresnel * glass * reflectStrength, 0.0, 1.0));
        }
    }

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
