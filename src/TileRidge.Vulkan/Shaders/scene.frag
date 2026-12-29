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
layout(location = 10) in float vAlpha;

layout(push_constant) uniform ScenePush {
    mat4 viewProj;
    vec4 anchor;
    vec4 light;       // xyz = direction, w = base shade metres
    vec4 fade;        // x = start, y = end, z = daylight, w = facade detail
    vec4 shadow;      // x = strength, y = normal offset in world units, z = ray length,
                      // w = whether the lamps on the map may brighten this pass
} pc;

// Declared here as well as in the vertex stage, which reads the palette: this stage needs the
// two vec4 after it, where the eye and the colour behind the map live. Same binding, same
// layout, so one buffer serves both.
layout(set = 0, binding = 2) uniform ScenePalette {
    vec4 colours[8];
    vec4 eye;             // xyz where the eye is in world space, w the reflection strength
    vec4 sky;             // rgb behind the map, which a reflection off glass must agree with
    vec4 lightCount;      // x = how many map lights are set
    vec4 lights[12];      // three a light: xyz+range, dir+cosOuter, rgb+cosInner
    vec4 skySun;          // xyz towards the real sun, w how much haze its sky has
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
// Smooth value noise and its slope, from one set of four corner hashes.
//
// The slope is what water needs, not the height: the surface stays geometrically flat and only
// the normal moves, which is the whole difference between a sheet of glass and a sheet of water.
// Returning both from the same four hashes rather than sampling the noise three times and
// differencing it costs a third as many hashes, which matters here because this runs over the
// whole bay rather than over a few panes.
vec3 noiseAndSlope(vec2 p)
{
    vec2 i = floor(p);
    vec2 f = p - i;
    vec2 u = f * f * (3.0 - 2.0 * f);
    vec2 du = 6.0 * f * (1.0 - f);
    float a = paneHash(i);
    float b = paneHash(i + vec2(1.0, 0.0));
    float c = paneHash(i + vec2(0.0, 1.0));
    float d = paneHash(i + vec2(1.0, 1.0));
    float k1 = b - a, k2 = c - a, k3 = a - b - c + d;
    return vec3(
        a + k1 * u.x + k2 * u.y + k3 * u.x * u.y,
        du.x * (k1 + k3 * u.y),
        du.y * (k2 + k3 * u.x));
}

/// How far the water's surface tilts away from flat, at a point measured in ripples across it.
/// Two octaves; the second is turned and scaled so the two do not line up into a visible grid.
///
/// The integer hash, not a sine, for exactly the reason the pane hash gives: two drivers that
/// both compute sin() correctly disagree in the last bit of a large argument, and a reflection
/// taken about a normal derived from one would differ pixel by pixel between the OpenGL and
/// Vulkan builds of this same shader.
vec3 waterNormal(vec2 p)
{
    // Fade the ripple out as it approaches the size of a pixel, the same way the facade fades
    // its panes. Below that there is no ripple left to show, only aliasing: at two metres a
    // pixel a sea rippled every metre comes back as moire bands across the whole bay, which is
    // the one thing a surface that is meant to be still must not do.
    float px = max(fwidth(p.x), fwidth(p.y));
    float detail = 1.0 - smoothstep(0.35, 1.1, px);
    if (detail <= 0.002) return vec3(0.0);

    vec3 a = noiseAndSlope(p);
    vec3 b = noiseAndSlope(p * 2.17 + vec2(11.3, 7.1));
    vec2 slope = a.yz + 0.5 * 2.17 * b.yz;
    // Gentle. A tilt of more than a few degrees turns a bay into crumpled foil, and the sun's
    // reflection stops being a path across the water and becomes glitter.
    return vec3(-slope * 0.06 * detail, 0.0);
}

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
    float blankFar = step(2.5, vVariant) * (1.0 - step(3.5, vVariant));
    float sheetFar = step(3.5, vVariant) * (1.0 - step(4.5, vVariant));
    // Bounded above as well: water is variant 6, and an open-ended step here made the sea a
    // concrete shaft with no glass in it.
    float mastFar = step(4.5, vVariant) * (1.0 - step(5.5, vVariant));
    float farGlass = mix(0.42, 0.74, wideFar);
    farGlass = mix(farGlass, 0.10, blankFar);
    farGlass = mix(farGlass, 0.95, sheetFar);   // an all-glass tower is glass all over
    farGlass = mix(farGlass, 0.00, mastFar);    // a shaft has no glass at all
    farGlass *= (1.0 - upness);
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
    // 0 domestic, 1 curtain wall, 2 tall, 3 blank, 4 all-glass, 5 mast. Every mask is
    // bounded above as well as below: an open-ended step for the last one meant the two
    // variants added after it inherited whatever the last one did.
    float wide = step(0.5, vVariant) * (1.0 - step(1.5, vVariant));   // 1 on curtain wall
    float tall = step(1.5, vVariant) * (1.0 - step(2.5, vVariant));   // 1 on tall
    float blank = step(2.5, vVariant) * (1.0 - step(3.5, vVariant));  // 1 on blank
    float sheet = step(3.5, vVariant) * (1.0 - step(4.5, vVariant));  // 1 on all-glass
    float mast = step(4.5, vVariant) * (1.0 - step(5.5, vVariant));    // 1 on a shaft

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
    // A curtain wall of the kind built since about 1970 is not a wall with windows in it.
    // It is a glazed skin: glass across almost the whole bay and almost the whole storey,
    // with only a slim mullion at each bay edge and a thin spandrel line at each floor.
    window = mix(window, band(uf, 0.06, 0.94, pxU) * band(vf, 0.05, 0.98, pxV), sheet);
    // A shaft, a leg or an antenna has no storeys, so it has no windows either.
    window = mix(window, 0.0, mast);

    // The floor slab between storeys: a slightly lighter band at the bottom of each.
    float slab = band(vf, 0.02, 0.14, pxV);

    // Grain, so a large blank wall is not perfectly even.
    float grain = mix(0.97, 1.03, paneHash(pane * vec2(1.0, 3.7)));

    // Glass is darker than the wall by day and varies pane to pane, which is most of
    // what makes a facade read as a facade rather than a grid drawn on a box.
    float glassTone = mix(0.48, 0.72, paneHash(pane + vec2(11.0, 7.0)));
    glassTone = mix(glassTone, mix(0.36, 0.58, paneHash(pane + vec2(3.0, 2.0))), wide);
    float wallFactor = mix(1.0, glassTone, window)
                     * mix(1.0, 1.08, slab)
                     * grain;

    // An all-glass skin instead: barely any variation pane to pane, because a curtain
    // wall is one specification of glass and what changes across it is what it reflects,
    // not what it is. The mullions and spandrels are the dark part, not the glass.
    float sheetTone = mix(0.76, 0.90, paneHash(pane + vec2(17.0, 23.0)));
    float sheetFactor = mix(0.52, sheetTone, window);
    wallFactor = mix(wallFactor, sheetFactor, sheet);

    // And a shaft: nothing but its own material, streaked the way board-marked concrete
    // is, with no floor band anywhere — a mast has no floors to band.
    float mastFactor = mix(0.93, 1.06,
        paneHash(vec2(floor(cell.x * 2.0), floor(cell.y * 0.25)) + vec2(31.0, 13.0)));
    wallFactor = mix(wallFactor, mastFactor, mast);

    wallFactor = mix(1.0, wallFactor, detail);

    // After dark, some windows are on: a warm light, only where there is glass, and
    // only on the share of panes the hash picks out.
    float night = 1.0 - clamp(pc.fade.z, 0.0, 1.0);
    if (night > 0.01)
    {
        // One cell of a glazed skin is a bay by a storey, which is a window-sized
        // piece of it; more of them are lit than on a punched facade, because a lit
        // office floor shows through the whole bay rather than through one opening.
        float lit = step(mix(mix(0.72, 0.55, wide), 0.48, sheet),
                         paneHash(pane + vec2(3.0, 19.0)));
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

/// A cool cast on an all-glass skin and nothing at all on anything else.
///
/// Glass is not stone. The green-blue of float glass is most of why a tower built in
/// 2010 reads as one beside a tower faced in limestone, and a tint is the only way to
/// say that here: the colour itself belongs to the palette, which is about what a
/// building is for rather than what it is made of.
/// Walls only: the top of a glass tower is a mechanical deck, not a window, and a
/// blue roof on every tower in a city is the one place this reads as a mistake.
vec3 facadeTint(float upness)
{
    float sheet = step(3.5, vVariant) * (1.0 - step(4.5, vVariant));
    return mix(vec3(1.0), vec3(0.80, 0.93, 1.06), sheet * (1.0 - upness));
}

/// What a ray leaving the surface sees, when nothing is in its way.
///
/// Built from the colour behind the map rather than from an invented blue, because that
/// colour is what the backdrop actually draws: glass pointed at the sky has to match the
/// sky beside it. Paler towards the horizon, the way haze is, and brighter towards the
/// sun. Daylight scales it, so at night glass reflects almost nothing and the lit windows
/// carry the building instead.
#include "sky.glsl"

vec3 environment(vec3 dir)
{
    float up = clamp(dir.z, 0.0, 1.0);
    float day = clamp(pc.fade.z, 0.0, 1.0);
    // What glass reflects by day is daylight, not the colour behind the map. That colour
    // is a night sky, and reflecting it made a mirrored tower darker than a painted one:
    // the more reflective the glass, the duller the city, which is the opposite of the
    // point. So the reflected sky is the backdrop lifted towards a daylit one by however
    // much daylight there is, and at dusk it returns to the backdrop and agrees with it.
    vec3 zenith = mix(palette.sky.rgb, vec3(0.30, 0.47, 0.76), 0.88 * day);
    vec3 haze = mix(mix(palette.sky.rgb, vec3(1.0), 0.32), vec3(0.78, 0.85, 0.94), 0.88 * day);
    vec3 env = mix(haze, zenith, pow(up, 0.65));
    // The sun's own disc, broad and soft: a sheet of glass turned towards it goes bright
    // across the whole pane rather than at one point.
    float toSun = max(dot(dir, pc.light.xyz), 0.0);
    env += vec3(1.0, 0.93, 0.80) * pow(toSun, 48.0) * 1.6;
    env += vec3(1.0, 0.95, 0.86) * pow(toSun, 6.0) * 0.30;
    env *= day;

    // With a sky drawn, reflect that sky rather than this approximation of one: the same
    // function, the same tonemapping and the same sun, so a mirrored tower and the sky beside
    // it agree at every hour instead of only at noon. The glint stays, because a sheet of glass
    // turned towards the sun is brighter than the sun's own scattering.
    if (palette.sky.w > 0.0)
    {
        vec3 real = skyScatter(dir, palette.skySun.xyz, pc.fade.z, palette.skySun.w);
        real += vec3(1.0, 0.93, 0.80) * pow(toSun, 48.0) * 1.6 * day;
        env = mix(env, real, clamp(palette.sky.w, 0.0, 1.0));
    }
    return env;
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
    float ambient = mix(0.42, 0.50, step(0.001, pc.light.w));
    float shade = mix(ambient, 1.0, lit);

    // 1 on a flat roof and on a pitched one, 0 on a wall.
    float upness = max(clamp(n.z, 0.0, 1.0), vRoof);

    float occlusion = 1.0;
    float roof = 0.0;
    if (pc.light.w > 0.0)
    {
        // Ambient occlusion at the foot of a wall, and roofs read lighter than walls with a
        // height cue on top. Switched off for markers and traffic, which are not buildings.
        float ramp = clamp(vUp / pc.light.w, 0.0, 1.0);
        occlusion = mix(mix(0.64, 1.0, ramp), 1.0, upness);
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

    // Water is a surface, not a wall. Everything that draws on the ground passes no base shading
    // - that term darkens a surface towards the foot of its own object and a flat one is all
    // foot - so the block above never runs for it and glass stays zero, which is why the sea had
    // no reflection to give. Variant 6 says water and sets it here, outside the facade pass and
    // independent of whether facades are switched on at all.
    float isWater = step(5.5, vVariant) * (1.0 - step(6.5, vVariant));
    glass = mix(glass, 1.0, isWater);

    // The tint applies only where the facade does, so that with facades off this is
    // exactly the colour it always was — which the two backends are compared on.
    vec3 tint = mix(vec3(1.0), facadeTint(upness),
                    clamp(pc.fade.w, 0.0, 1.0) * step(0.001, pc.light.w));
    vec3 surface = vColor * tint * (shade * occlusion + roof) * detail;

    // How much of the water is reflection rather than the water itself, carried out of the block
    // below because it is also how opaque the surface is: see the end.
    float waterFresnel = 0.0;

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
            // Water flat and still is not a mirror. The normal is tilted by a slope read off the
            // wall channel, which carries ripples across the surface for water the way it
            // carries bays and storeys for a wall.
            if (isWater > 0.5) fn = normalize(fn + waterNormal(vWall));
            float cosA = clamp(dot(fn, v), 0.0, 1.0);
            // Schlick. Plain window glass reflects about 4% of what is in front of it;
            // the coated glass a curtain wall is made of reflects far more, which is
            // why a glass tower is a mirror from across the street and a house window
            // is not. Without the distinction the towers this is for barely change.
            float coated = step(0.5, vVariant) * (1.0 - step(1.5, vVariant));
            float sheet = step(3.5, vVariant) * (1.0 - step(4.5, vVariant));
            float f0 = mix(0.04, 0.10, coated);
            // An all-glass tower is a mirror, not a window: this is the one variant
            // where raising it cannot wash out a window grid, because it has none.
            f0 = mix(f0, 0.34, sheet);
            // Water reflects about 2% of what is in front of it seen face on and all of it at
            // grazing, which is a wider range than any glass and is why a lake looked straight
            // down into is not a mirror while the same lake seen across is.
            f0 = mix(f0, 0.02, isWater);
            float fresnel = f0 + (1.0 - f0) * pow(1.0 - cosA, 5.0);
            waterFresnel = fresnel;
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
    // Lamps go on after the night mix, like the lit windows, and tint by the surface's own
    // colour so a floodlit red wall stays red.
    vec3 lamps = vColor * mapLights(vWorld, normalize(vNormal)) * pc.shadow.w;
    // Water is as opaque as it is reflective, and no more.
    //
    // Looked straight down into, Fresnel is about 2% and the surface all but disappears, which
    // leaves the basemap's own painting of the water showing through - boat wakes, harbour silt,
    // the shading of a reef - with only the body colour's own share over it. Seen across,
    // Fresnel approaches one and the surface becomes the sky. So a single number does both jobs,
    // and plan view is not a flat blue slab laid over a better picture. The instance colour's
    // alpha is how much of the water's own colour shows at the shallowest angle.
    float alpha = mix(vAlpha, mix(vAlpha, 1.0, waterFresnel), isWater);
    // Water fades per pixel rather than per vertex. A sheet of water is divided into triangles
    // hundreds of metres across, and seen from near its own plane the distance across one of
    // them varies far too much for the vertex stage's linear interpolation: the far sea came out
    // in facets. pc.fade.xy is the same pair the vertex stage used.
    float fade = mix(vFade, 1.0 - clamp(
        (length(vWorld.xy) - pc.fade.x) / max(pc.fade.y - pc.fade.x, 1.0), 0.0, 1.0), isWater);
    fragColor = vec4(mix(night, surface, pc.fade.z) + glow + lamps, fade * alpha);
}
