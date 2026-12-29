namespace TileRidge.Rendering;

/// <summary>
/// The shader for solid models — vehicles, people, extruded buildings.
///
/// As with the tile shader there is no <c>#version</c> line here: the capabilities object
/// prepends the right one, so the same text runs on desktop GL, ANGLE and WebGL2.
/// </summary>
public static class SceneShaders
{
    public const string Vertex = """
        in vec3 aPos;                 // model space, metres: x east, y north, z up
        in vec3 aNormal;
        in float aGround;             // metres of ground elevation under this vertex
        in float aStyle;              // bits 1-3 style, 4-6 facade variant, 8 set on a roof
        in vec2 aWall;                // bays across this wall and storeys up it
        in vec3 iPos;                 // metres from the scene anchor; z is ground height
        in float iYaw;                // radians, clockwise from north
        in float iScale;
        in vec4 iColor;              // rgb, then 0 invisible to 1 solid

        uniform mat4 uViewProj;
        uniform vec2 uAnchor;                 // scene anchor relative to the render origin
        uniform float uUnitsPerMetre;         // horizontal, and the object's own height
        uniform float uGroundUnitsPerMetre;   // ground height, which carries the exaggeration
        uniform float uFadeStart;
        uniform float uFadeEnd;
        // One colour per building style. Sent per frame rather than written into the mesh, so
        // that changing a colour does not mean rebuilding every resident tile.
        uniform vec3 uStylePalette[8];
        uniform float uStyleColouring;        // 1 to colour by style, 0 to leave the instance alone

        out vec3 vNormal;
        out vec3 vColor;
        out float vAlpha;
        out float vFade;
        out float vUp;                        // height of this vertex above its own object's base
        out float vRoof;                      // 1 on a roof face, 0 on a wall
        out float vVariant;                   // which facade this building wears
        out vec2 vWall;                       // bays across and storeys up, whole at the corners
        out vec3 vWorld;                      // map units from the render origin, for reflections

        void main()
        {
            // Clockwise, because iYaw is a compass bearing: a model faces north at zero, and
            // turning to a bearing of 90 degrees should point it east. Rotating the other way
            // leaves anything heading due north looking correct and everything else crosswise.
            float c = cos(iYaw), s = sin(iYaw);
            vec3 p = aPos * iScale;
            vec3 r = vec3(p.x * c + p.y * s, -p.x * s + p.y * c, p.z);
            vec3 n = vec3(aNormal.x * c + aNormal.y * s, -aNormal.x * s + aNormal.y * c, aNormal.z);

            // Everything horizontal is metres times the Mercator stretch. Height is split in two:
            // where the ground is carries the terrain exaggeration, how tall the object is does
            // not — otherwise the exaggeration slider would grow the buildings as well.
            vec2 world = uAnchor + (iPos.xy + r.xy) * uUnitsPerMetre;
            // Ground comes from the instance for a mover and from the vertex for a building, so
            // one mesh can hold a district where every building stands on its own elevation.
            float z = (iPos.z + aGround) * uGroundUnitsPerMetre + r.z * uUnitsPerMetre;

            vNormal = n;
            // The style's colour where the mesh carries one and colouring is on, otherwise the
            // instance's. A building tile is one instance for thousands of buildings, so this is
            // the only way one of them can differ from its neighbours.
            // Three bits, not seven: the palette has eight entries and the facade variant sits
            // in the bits just above the style. Masking wider reads off the end of the palette.
            int style = int(mod(aStyle, 8.0));
            vColor = mix(iColor.rgb, uStylePalette[style], uStyleColouring * step(0.5, float(style)));
            vAlpha = iColor.a;
            vVariant = floor(mod(aStyle / 8.0, 8.0));
            vWall = aWall;
            vWorld = vec3(world, z);
            // Bit eight of the style says roof. A pitched roof's normal still points most of the
            // way up, so deciding roof from the normal alone gives a 32-degree slope most but
            // not all of the roof treatment; this makes it exact.
            vRoof = step(128.0, aStyle);
            // Metres up the object for anything sized in metres, which is what the shading below
            // wants. Markers are sized in map units instead, and switch that shading off.
            vUp = p.z;
            float d = length(world);
            vFade = 1.0 - clamp((d - uFadeStart) / max(uFadeEnd - uFadeStart, 1.0), 0.0, 1.0);
            gl_Position = uViewProj * vec4(world, z, 1.0);
        }
        """;

    public const string Fragment = """
        in vec3 vNormal;
        in vec3 vColor;
        in float vAlpha;
        in float vFade;
        in float vUp;
        in float vRoof;
        in float vVariant;
        in vec2 vWall;
        in vec3 vWorld;
        uniform vec3 uEye;            // where the eye is, in the same space as vWorld
        // The same two the vertex stage fades with. Declared here as well because water works
        // its fade out per pixel: a sheet of water is divided into triangles hundreds of metres
        // across, and seen from near its own plane the distance across one of them varies far
        // too much for the vertex stage's linear interpolation - the far sea came out in facets.
        uniform float uFadeStart;
        uniform float uFadeEnd;
        uniform float uReflections;   // how strongly glass reflects, 0 to 1
        uniform vec3 uSky;            // the colour behind the map, which a reflection must agree with
        uniform float uSkyStrength;   // how far a reflection is the sky itself, not uSky
        uniform float uSkyHaze;
        uniform vec3 uSunDir;         // the true sun, which uLightDir is not below the horizon
        uniform vec3 uLightDir;

        /// Strength of the procedural facade, 0 to 1. Zero leaves buildings flat-shaded.
        uniform float uFacadeDetail;

        /// Height over which a wall darkens towards its foot. Zero switches it off, which is what
        /// the marker pass does: a pin is not a building and should stay the colour it was given.
        uniform float uBaseShadeMetres;

        /// 1 by day, 0 at night. Markers pass 1 so a pin keeps its colour after dark.
        uniform float uDaylight;

        /// 1 where the lamps on the map may brighten this, 0 where they may not. Pins and drawn
        /// shapes pass 0: they are annotation, not ground.
        uniform float uLitByLamps;
        """ + "\n" + TileRidge.Rendering.LightShaders.Common + "\n" + """

        out vec4 fragColor;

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

        // Smooth value noise and its slope, from one set of four corner hashes.
        //
        // The slope is what water needs, not the height: the surface stays geometrically flat and
        // only the normal moves, which is the whole difference between a sheet of glass and a
        // sheet of water. Returning both from the same four hashes rather than sampling the
        // noise three times and differencing it costs a third as many hashes, which matters here
        // because this runs over the whole bay rather than over a few panes.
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

        /// How far the water's surface tilts away from flat, at a point measured in ripples
        /// across it. Two octaves; the second is turned and scaled so the two do not line up
        /// into a visible grid.
        ///
        /// The integer hash, not a sine, for exactly the reason the pane hash gives: two drivers
        /// that both compute sin() correctly disagree in the last bit of a large argument, and
        /// a reflection taken about a normal derived from one would differ pixel by pixel
        /// between the OpenGL and Vulkan builds of this same shader.
        vec3 waterNormal(vec2 p)
        {
            // Fade the ripple out as it approaches the size of a pixel, the same way the facade
            // fades its panes. Below that there is no ripple left to show, only aliasing: at two
            // metres a pixel a sea rippled every metre comes back as moire bands across the whole
            // bay, which is the one thing a surface meant to be still must not do.
            float px = max(fwidth(p.x), fwidth(p.y));
            float detail = 1.0 - smoothstep(0.35, 1.1, px);
            if (detail <= 0.002) return vec3(0.0);

            vec3 a = noiseAndSlope(p);
            vec3 b = noiseAndSlope(p * 2.17 + vec2(11.3, 7.1));
            vec2 slope = a.yz + 0.5 * 2.17 * b.yz;
            // Gentle. A tilt of more than a few degrees turns a bay into crumpled foil, and the
            // sun's reflection stops being a path across the water and becomes glitter.
            return vec3(-slope * 0.06 * detail, 0.0);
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
            float blankFar = step(2.5, vVariant) * (1.0 - step(3.5, vVariant));
            float sheetFar = step(3.5, vVariant) * (1.0 - step(4.5, vVariant));
            // Bounded above as well, for the reason the comment below gives: water is variant 6
            // and an open-ended step here made the sea a concrete shaft with no glass in it.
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
            float night = 1.0 - clamp(uDaylight, 0.0, 1.0);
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

""" + "\n" + SkyShaders.Common + "\n" + """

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
            float day = clamp(uDaylight, 0.0, 1.0);
            // What glass reflects by day is daylight, not the colour behind the map. That colour
            // is a night sky, and reflecting it made a mirrored tower darker than a painted one:
            // the more reflective the glass, the duller the city, which is the opposite of the
            // point. So the reflected sky is the backdrop lifted towards a daylit one by however
            // much daylight there is, and at dusk it returns to the backdrop and agrees with it.
            vec3 zenith = mix(uSky, vec3(0.30, 0.47, 0.76), 0.88 * day);
            vec3 haze = mix(mix(uSky, vec3(1.0), 0.32), vec3(0.78, 0.85, 0.94), 0.88 * day);
            vec3 env = mix(haze, zenith, pow(up, 0.65));
            // The sun's own disc, broad and soft: a sheet of glass turned towards it goes bright
            // across the whole pane rather than at one point.
            float toSun = max(dot(dir, uLightDir), 0.0);
            env += vec3(1.0, 0.93, 0.80) * pow(toSun, 48.0) * 1.6;
            env += vec3(1.0, 0.95, 0.86) * pow(toSun, 6.0) * 0.30;
            env *= day;

            // With a sky drawn, reflect that sky rather than this approximation of one: the
            // same function, the same tonemapping and the same sun, so a mirrored tower and
            // the sky beside it agree at every hour instead of only at noon. The glint stays,
            // because a sheet of glass turned towards the sun is brighter than the sun's own
            // scattering and the scattering alone would lose it.
            if (uSkyStrength > 0.0)
            {
                vec3 real = skyScatter(dir, uSunDir, uDaylight, uSkyHaze);
                real += vec3(1.0, 0.93, 0.80) * pow(toSun, 48.0) * 1.6 * day;
                env = mix(env, real, clamp(uSkyStrength, 0.0, 1.0));
            }
            return env;
        }

        void main()
        {
            vec3 n = normalize(vNormal);
            float lit = max(dot(n, uLightDir), 0.0);
            // Lit by the same direction as the terrain hillshade, so a wall facing the light
            // agrees with the ground beside it. The floor keeps unlit faces from going black.
            // Buildings only. uBaseShadeMetres is the wall-shading height, which is zero for
            // traffic, people, markers, models and drawn shapes — raising the floor for all of
            // them as well would flatten a car and wash the colour out of a pin, and the request
            // was for lighter buildings.
            float ambient = mix(0.42, 0.50, step(0.001, uBaseShadeMetres));
            float shade = mix(ambient, 1.0, lit);

            // How far this face points up: 1 on a flat roof, 0 on a wall — and 1 on a pitched
            // roof too, which the normal alone would call part wall.
            float upness = max(clamp(n.z, 0.0, 1.0), vRoof);

            // Everything below is keyed off vUp, which is only in metres for something sized in
            // metres. The marker and traffic passes set uBaseShadeMetres to zero and get none of
            // it: a pin measured in map units would brighten as you zoomed out, and a car is
            // shorter than one storey so the whole of it would sit in the shadow at the base.
            float occlusion = 1.0;
            float roof = 0.0;
            if (uBaseShadeMetres > 0.0)
            {
                // Ambient occlusion at the foot of a wall. Light reaches the base of a building
                // far less than its upper storeys, and without this a district of flat-shaded
                // extrusions reads as cut cardboard standing on a photograph. Roofs are exempt:
                // they are never in that pocket.
                float ramp = clamp(vUp / uBaseShadeMetres, 0.0, 1.0);
                occlusion = mix(mix(0.64, 1.0, ramp), 1.0, upness);

                // Roofs read lighter than walls, and a high roof lighter still. That height cue
                // is most of what separates a skyline into buildings rather than one grey mass,
                // and it costs nothing: the vertex already knows how far up it is.
                roof = upness * (0.05 + 0.11 * clamp(vUp / 80.0, 0.0, 1.0));
            }

            // Procedural windows, mullions and grain. Buildings only: uBaseShadeMetres is the
            // wall-shading height, which is zero for traffic, people and markers, so none of
            // them get windows.
            vec3 glow = vec3(0.0);
            float detail = 1.0;
            float glass = 0.0;
            if (uFacadeDetail > 0.0 && uBaseShadeMetres > 0.0)
            {
                vec3 g; float gl;
                detail = mix(1.0, facade(upness, g, gl), uFacadeDetail);
                glow = g * uFacadeDetail;
                glass = gl * uFacadeDetail;
            }

            // Water is a surface, not a wall. Everything that draws on the ground passes no base
            // shading - that term darkens a surface towards the foot of its own object and a flat
            // one is all foot - so the block above never runs for it and glass stays zero, which
            // is why the sea had no reflection to give. Variant 6 says water and sets it here,
            // outside the facade pass and independent of whether facades are switched on at all.
            float isWater = step(5.5, vVariant) * (1.0 - step(6.5, vVariant));
            glass = mix(glass, 1.0, isWater);

            // The tint applies only where the facade does, so that with facades off this is
            // exactly the colour it always was — which the two backends are compared on.
            vec3 tint = mix(vec3(1.0), facadeTint(upness),
                            clamp(uFacadeDetail, 0.0, 1.0) * step(0.001, uBaseShadeMetres));
            vec3 surface = vColor * tint * (shade * occlusion + roof) * detail;

            // How much of the water is reflection rather than the water itself, carried out of
            // the block below because it is also how opaque the surface is: see the end.
            float waterFresnel = 0.0;

            // Reflection. Only on glass, and only as much of it as the angle gives: a pane seen
            // face on is mostly transparent and shows the room behind, while the same pane seen
            // along the wall is a mirror. That rise towards grazing is Fresnel, and it is most of
            // what separates glass from paint.
            if (uReflections > 0.0 && glass > 0.0)
            {
                vec3 toEye = uEye - vWorld;
                float lenToEye = length(toEye);
                if (lenToEye > 1e-6)
                {
                    vec3 v = toEye / lenToEye;
                    // Face the normal towards the eye: a wall meshed the other way round would
                    // otherwise reflect the ground. Written out rather than with faceforward,
                    // whose argument order is easy to get backwards — and when it is, every
                    // pane comes out fully reflective instead of only the grazing ones, which
                    // looks like a bright city rather than like a bug.
                    vec3 fn = dot(n, v) < 0.0 ? -n : n;
                    // Water is flat and still is not a mirror. The normal is tilted by a slope
                    // read off the wall channel, which carries ripples across the surface for
                    // water the way it carries bays and storeys for a wall.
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
                    // Water reflects about 2% of what is in front of it seen face on and all of
                    // it at grazing, which is a wider range than any glass and is why a lake
                    // looked straight down into is not a mirror while the same lake seen across
                    // is. Schlick gives that range from the one number.
                    f0 = mix(f0, 0.02, isWater);
                    float fresnel = f0 + (1.0 - f0) * pow(1.0 - cosA, 5.0);
                    waterFresnel = fresnel;
                    vec3 env = environment(reflect(-v, fn));
                    surface = mix(surface, env, clamp(fresnel * glass * uReflections, 0.0, 1.0));
                }
            }
            // Night. The directional term flattens as well as darkening, or a wall would go on
            // being lit from one side all night as the sun circled below the horizon.
            // Flat moonlight at night: the directional term goes away with the sun, or a
            // wall would be lit from one side all night while the light circled below.
            // Buildings keep a little more light at night than the ground does: a city is never
            // truly black, and without this the towers lose their silhouettes and the lit
            // windows float in nothing. Scaled by the facade strength, deliberately, so that
            // with facades off this is exactly what it always was.
            float cityFloor = 1.0 + 1.1 * clamp(uFacadeDetail, 0.0, 1.0) * step(0.001, uBaseShadeMetres);
            vec3 night = vColor * 0.42 * vec3(0.10, 0.12, 0.18) * cityFloor;
            // Lit windows are added after the night mix: they are light coming out of the
            // building rather than sunlight falling on it.
            //
            // Lamps standing on the map go on after the night mix for the same reason, and tint
            // by the surface's own colour so a floodlit red wall stays red.
            vec3 lamps = vColor * mapLights(vWorld, normalize(vNormal)) * uLitByLamps;
            // Water is as opaque as it is reflective, and no more.
            //
            // Looked straight down into, Fresnel is about 2% and the surface all but disappears,
            // which leaves the basemap's own painting of the water showing through - boat wakes,
            // harbour silt, the shading of a reef - with only the body colour's own share over
            // it. Seen across, Fresnel approaches one and the surface becomes the sky. So a
            // single number does both jobs, and plan view is not a flat blue slab laid over a
            // better picture. The instance colour's alpha is how much of the water's own colour
            // shows at the shallowest angle.
            float alpha = mix(vAlpha, mix(vAlpha, 1.0, waterFresnel), isWater);
            float fade = mix(vFade, 1.0 - clamp(
                (length(vWorld.xy) - uFadeStart) / max(uFadeEnd - uFadeStart, 1.0), 0.0, 1.0), isWater);
            fragColor = vec4(mix(night, surface, uDaylight) + glow + lamps, fade * alpha);
        }
        """;
}
