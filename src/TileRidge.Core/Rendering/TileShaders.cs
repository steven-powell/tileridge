namespace TileRidge.Rendering;

/// <summary>
/// The tile shader, in one place because every backend compiles the same text.
///
/// The body carries no <c>#version</c> line: <see cref="TileRidge.Gl.GlCapabilities.ShaderHeader"/>
/// prepends the right one, so desktop GL gets <c>330 core</c> while GLES, ANGLE and WebGL2 all
/// get <c>300 es</c>. WebGL2 is GLES 3.0, which is why the browser needs no separate shader.
/// </summary>
public static class TileShaders
{
    public const string Vertex = """
        in vec3 aGrid;                // x,y = position in tile (0..1, east/north), z = 1 on skirt
        in vec3 aTerrain;             // x = elevation in metres, yz = dh/du, dh/dv across the tile
        uniform vec4 uTileRect;       // xy = origin, zw = size, metres relative to the render origin
        uniform vec3 uColorUv;        // x = scale, yz = offset into the colour texture
        uniform vec3 uOverlayUv;      // same, for the overlay texture, which may sit at a different level
        uniform vec3 uVectorUv;       // same, for the Mapsui vector layer
        uniform vec3 uNightUv;        // same, for the city lights, which stop at a far coarser level
        uniform vec3 uDataUv;         // same, for the data field
        uniform mat4 uViewProj;
        uniform float uUnitsPerMetre; // vertical scale, including Mercator stretch and exaggeration
        uniform float uSkirtDepth;    // metres to drop the skirt ring
        uniform float uBaseHeight;    // metres added to every vertex (reference plane when flat)
        uniform float uFadeStart;
        uniform float uFadeEnd;
        uniform float uGlobe;         // 0 = the flat plane, 1 = the sphere, between = the morph
        uniform float uGlobeRadius;   // the sphere's radius, in map units at the view centre
        uniform float uGlobeYr;       // the view centre's Mercator y, over the earth's radius
        uniform float uGlobeInvR;     // 1 / earth radius in metres
        out vec2 vUv;
        out vec2 vOverlayUv;
        out vec2 vVectorUv;
        out vec2 vNightUv;
        out vec2 vDataUv;
        out vec3 vNormal;
        out float vFade;
        out vec3 vWorld;          // map units from the view centre, z up: what a map light is in
        void main()
        {
            vec2 world = uTileRect.xy + aGrid.xy * uTileRect.zw;
            // Texture rows run north to south, so the north-running grid axis is flipped.
            vUv = vec2(uColorUv.y + aGrid.x * uColorUv.x,
                       uColorUv.z + (1.0 - aGrid.y) * uColorUv.x);
            vOverlayUv = vec2(uOverlayUv.y + aGrid.x * uOverlayUv.x,
                              uOverlayUv.z + (1.0 - aGrid.y) * uOverlayUv.x);
            vVectorUv = vec2(uVectorUv.y + aGrid.x * uVectorUv.x,
                             uVectorUv.z + (1.0 - aGrid.y) * uVectorUv.x);
            vNightUv = vec2(uNightUv.y + aGrid.x * uNightUv.x,
                            uNightUv.z + (1.0 - aGrid.y) * uNightUv.x);
            vDataUv = vec2(uDataUv.y + aGrid.x * uDataUv.x,
                           uDataUv.z + (1.0 - aGrid.y) * uDataUv.x);
            float h = (uBaseHeight + aTerrain.x - aGrid.z * uSkirtDepth) * uUnitsPerMetre;

            // Slope in world units per world unit: metres of rise per unit of tile, divided by
            // the tile's size on the ground, scaled by the same vertical factor as the height so
            // exaggeration lights the terrain without any mesh being rebuilt. A tile with no
            // elevation supplies zeros here, which gives the flat normal and neutral shading.
            vec2 slope = aTerrain.yz * uUnitsPerMetre / max(uTileRect.zw, vec2(1e-6));
            vec3 pos = vec3(world, h);
            vec3 normal = vec3(-slope, 1.0);
            float d = length(world);
            float fade = 1.0 - clamp((d - uFadeStart) / max(uFadeEnd - uFadeStart, 1.0), 0.0, 1.0);

            if (uGlobe > 0.0)
            {
                // Web Mercator inverts without one trigonometric call on the latitude:
                // sin(lat) = tanh(y/R) and cos(lat) = 1/cosh(y/R). The globe is built in the
                // view centre's own tangent frame - east +X, north +Y, up +Z, the very axes the
                // plane uses - so the centre stays at the origin and the view matrix is untouched.
                // world is already measured from the centre, which is what keeps this precise:
                // the longitude is a difference, and only the latitude needs an absolute value.
                float yr = uGlobeYr + world.y * uGlobeInvR;
                float dlon = world.x * uGlobeInvR;
                float sinp = tanh(yr), cosp = 1.0 / cosh(yr);

                // Mercator stops at 85.051 degrees, which on a sphere leaves a hole at each pole.
                // The vertices sitting on that edge are pulled the rest of the way onto the axis,
                // so the top row of quads becomes a fan that closes the cap. The bound is a
                // tolerance rather than a test for equality, because yr is a float built from two
                // values of order 1e7; it catches only the edge row, whose nearest neighbour is
                // 0.049 away at the coarsest level the globe ever draws. The interior row and the
                // skirt row behind it both land on the axis, which leaves the skirt's triangles
                // degenerate and harmless. The texture this stretches over the cap is painted
                // over in the fragment shader, which can work out where the cap is.
                if (abs(yr) > 3.14059)
                {
                    sinp = sign(yr);
                    cosp = 0.0;
                }
                float sin0 = tanh(uGlobeYr), cos0 = 1.0 / cosh(uGlobeYr);
                float cd = cos(dlon), sd = sin(dlon);
                vec3 n = vec3(cosp * sd,
                              cos0 * sinp - sin0 * cosp * cd,
                              sin0 * sinp + cos0 * cosp * cd);

                // A radius of R * unitsPerMetre(centre) is what makes the warp leave the middle
                // of the view alone: Mercator's scale factor there is sec(lat) and the sphere's
                // is cos(lat), so the two cancel and the map neither grows nor shrinks as the
                // morph runs. Height rides the normal, which carries the skirt down with it.
                pos = mix(pos, uGlobeRadius * (n - vec3(0.0, 0.0, 1.0)) + n * h, uGlobe);

                // Slope is a tangent-plane quantity. Left alone it would go on pointing at the
                // plane's sky, and the far side of the globe would light as though it were flat.
                vec3 axis = vec3(0.0, cos0, sin0);
                vec3 e = cross(axis, n);
                float el = length(e);
                vec3 east = el > 1e-6 ? e / el : vec3(1.0, 0.0, 0.0);
                normal = mix(normal, -slope.x * east - slope.y * cross(n, east) + n, uGlobe);

                // The fade is measured across the plane, and the limb of a globe is arbitrarily
                // far across it. Let the whole planet through rather than fading it to nothing.
                fade = mix(fade, 1.0, uGlobe);
            }

            vNormal = normal;
            vFade = fade;
            vWorld = pos;
            gl_Position = uViewProj * vec4(pos, 1.0);
        }
        """;

    public const string Fragment = """
        in vec2 vUv;
        in vec2 vOverlayUv;
        in vec2 vVectorUv;
        in vec2 vNightUv;
        in vec2 vDataUv;
        in vec3 vNormal;
        in float vFade;
        in vec3 vWorld;
        uniform sampler2D uTexture;
        uniform sampler2D uOverlay;
        uniform sampler2D uVector;    // Mapsui's own vector layers, drawn by Mapsui into tiles
        uniform float uOpacity;
        uniform float uOverlayOpacity;
        uniform float uVectorOpacity;
        uniform vec3 uLightDir;       // world space, unit length, surface towards the light
        uniform float uHillshade;     // 0 = off, 1 = full
        uniform float uDaylight;      // 1 by day, 0 at night
        uniform sampler2D uNight;     // city lights, drawn only where the sun has set
        uniform float uNightOpacity;
        uniform sampler2D uData;      // the data field: weather, or whatever the caller put there
        uniform float uDataOpacity;
        uniform float uDataLit;       // 1 for something really there, 0 for a reading drawn over it
        uniform vec3 uSunGeo;         // the sun, unit length, in the globe normal's own frame
        uniform float uGlobe;         // 0 = the flat plane, 1 = the sphere
        uniform float uGlobeRadius;   // map units, so the geocentric normal can be recovered
        uniform float uGlobeYr;       // the view centre's Mercator y over the earth's radius
        uniform vec3 uPolarCap;       // what the hole at each pole is filled with
        """ + "\n" + TileRidge.Rendering.LightShaders.Common + "\n" + """
        out vec4 fragColor;
        void main()
        {
            vec4 c = texture(uTexture, vUv);
            vec3 rgb = c.rgb;

            // Where the sun is for THIS pixel, which on a globe is not where it is for the view
            // centre. uDaylight is one number for the whole frame, so on the flat map -- where
            // you can see a few hundred kilometres -- it is right everywhere, and on a globe,
            // where you can see a third of the planet, it puts the whole disc into day or into
            // night together. That is the effect that looked wrong.
            //
            // The sphere's own normal comes back out of the position rather than riding down as
            // another varying: the warp sets pos = n * (radius + h) - (0, 0, radius), so adding
            // the radius back on the up axis leaves n times a positive length. It is the SNAPPED
            // normal, which is what the polar cap below needs.
            //
            // The sun is far enough away to be at infinity, so uSunGeo is its direction at every
            // point on the earth at once and this dot product is the sine of the sun's elevation
            // here. The band is the real one: the sun's disc and refraction keep some light in
            // the sky to about six degrees below the horizon, and a hard edge on a planet reads
            // as a drawing error.
            //
            // A zero-length uSunGeo means nothing is following the sun, and the frame keeps
            // the one daylight value it always had -- NOT a flat 1.0, which would light the
            // whole planet by day whatever a fixed light level or a test had set. It cannot
            // mean "the sun is straight up" either: that would put a terminator on the limb of
            // every globe ever drawn, because a point on the limb is ninety degrees from the
            // view centre at noon as much as at midnight.
            // max() guards the one undefined case: a radius of zero -- which the struct's
            // own default is -- would make this normalize(0) at the exact centre of the view,
            // and a NaN there survives mix(a, b, 0) because 0 * (NaN - a) is still NaN.
            vec3 geo = normalize(vWorld + vec3(0.0, 0.0, max(uGlobeRadius, 1.0)));
            float globeDay = dot(uSunGeo, uSunGeo) < 0.25
                           ? uDaylight
                           : smoothstep(-0.105, 0.105, dot(geo, uSunGeo));
            float day = clamp(mix(uDaylight, globeDay, uGlobe), 0.0, 1.0);

            if (uHillshade > 0.0)
            {
                vec3 n = normalize(vNormal);
                float lit = max(dot(n, uLightDir), 0.0);
                // Flat ground has n = (0,0,1), so dot() is exactly uLightDir.z. Dividing by it
                // keeps level ground at its original colour and makes the effect purely relief.
                float ratio = lit / max(uLightDir.z, 1e-3);

                // Shading only ever darkens, as a cartographic hillshade does. Allowing it to
                // brighten burns out light basemaps: the ratio reaches 1/sin(altitude), about
                // 1.41 at 45 degrees, and Rainier's snow on OpenStreetMap already sits near 240,
                // so even a 1.18 ceiling pushed a quarter of the frame to pure white. Relief
                // still reads, because the slopes facing away darken. The floor is ambient light,
                // which keeps those slopes from going to black. A ratio of exactly 1 — level
                // ground — passes through untouched either way.
                ratio = clamp(ratio, 0.30, 1.0);

                rgb *= mix(1.0, ratio, uHillshade * (1.0 - uGlobe));
            }

            // The polar caps.
            //
            // Mercator has no poles, so the globe had a hole at each one: 0.19% of the sphere,
            // and a plain 38-by-25 pixel ellipse in a 371-pixel disc, which reads as a puncture
            // rather than as a planet. The warp closes it geometrically by pulling the Mercator
            // edge onto the axis, and what that leaves is the top row of texels stretched into
            // a fan. This paints over the fan.
            //
            // sin(latitude) is the geocentric normal against the earth's axis, which in this
            // frame is (0, cos, sin) of the view centre's own latitude -- the same tanh and cosh
            // pair the warp is built from. 0.9962 is sin(85.051), the edge of Mercator, and
            // 0.9995 is 88.2 degrees, so the cap is solid over the inner part of the fan and
            // feathers out exactly where real imagery takes over. No part of this reaches a
            // pixel the flat map draws.
            //
            // The colour is one flat value, and it has to be. The first attempt scaled a pale
            // ice towards the basemap's own brightness at each pixel, so that a dark basemap
            // would not get a glaring white disc -- and that put the streaks straight back,
            // because the brightness it read was the brightness of the smear. A cap whose
            // colour varies with what is being painted over cannot hide what it is painting
            // over. So: flat, caller's choice, defaulting to polar ice.
            //
            // Full strength from 86.5 degrees inwards, which covers the whole fan, feathering
            // out to 78 -- seven degrees past Mercator's edge and well onto real imagery.
            // Stopping the feather at the edge leaves a disc with a rim, which trades a hole in
            // the planet for a sticker on it, and even a narrow feather still reads as one
            // against an ocean a basemap has painted open water right up to 85. The long fade
            // is the haze an atmosphere would give anyway. Mixed into c.rgb as well as into
            // rgb, so the night tint below carries the cap into darkness with everything else.
            if (uGlobe > 0.0)
            {
                float sinLat = dot(geo, vec3(0.0, 1.0 / cosh(uGlobeYr), tanh(uGlobeYr)));
                float cap = smoothstep(0.9781, 0.9981, abs(sinLat)) * uGlobe;
                if (cap > 0.0)
                {
                    rgb = mix(rgb, uPolarCap, cap);
                    c.rgb = mix(c.rgb, uPolarCap, cap);
                }
            }

            // Shade the basemap before the roads go on, so labels stay legible on dark slopes.
            // The overlay is premultiplied, so fading it scales colour and coverage together and
            // compositing is base*(1-a) + overlay. Drawing it as a second pass instead would
            // apply the distance fade twice and redraw the skirts.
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

            // The cities, on the dark side only, and added rather than mixed because that is
            // what a light does to the ground it is on. Squaring the darkness holds them off
            // until dusk is genuinely over, so a city does not glow through its own afternoon.
            if (uNightOpacity > 0.0)
            {
                float dark = 1.0 - day;
                rgb += texture(uNight, vNightUv).rgb * (uNightOpacity * dark * dark);
            }

            // Lamps standing on the map, after the night tint because that is what they are for:
            // a floodlight is worth having at dusk and pointless at noon. Before the overlays,
            // because a road label is a drawing on the map rather than ground to be lit.
            rgb += c.rgb * mapLights(vWorld, normalize(vNormal));

            vec4 o = texture(uOverlay, vOverlayUv) * uOverlayOpacity;
            rgb = rgb * (1.0 - o.a) + o.rgb;

            // The data field over the ground and its roads, and under the caller's own
            // graphics, so a weather icon or a legend drawn through the vector layer lands on
            // top of the field it is labelling. Premultiplied, like the two either side of it.
            //
            // uDataLit decides whether the field is part of the world or a reading drawn over
            // it. Cloud is really there and goes dark with the ground; a heat map means what
            // its legend says at midnight as much as at noon. The floor is the same moonlight
            // the ground gets, so lit cloud at night is dim rather than gone.
            vec4 d = texture(uData, vDataUv) * uDataOpacity;
            rgb = rgb * (1.0 - d.a) + d.rgb * mix(1.0, max(day, 0.12), uDataLit);

            // Mapsui's vector layers last, so a polygon or a label the caller added sits on top of
            // the road overlay rather than under it. Premultiplied like the overlay, and lit by
            // neither the hillshade nor the night tint: it is the caller's own graphics, not ground.
            vec4 v = texture(uVector, vVectorUv) * uVectorOpacity;
            rgb = rgb * (1.0 - v.a) + v.rgb;

            fragColor = vec4(rgb, c.a * uOpacity * vFade);
        }
        """;
}
