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
        in float aStyle;              // low 7 bits a building style, bit 8 set on a roof
        in vec3 iPos;                 // metres from the scene anchor; z is ground height
        in float iYaw;                // radians, clockwise from north
        in float iScale;
        in vec3 iColor;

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
        out float vFade;
        out float vUp;                        // height of this vertex above its own object's base
        out float vRoof;                      // 1 on a roof face, 0 on a wall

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
            int style = int(mod(aStyle, 128.0));
            vColor = mix(iColor, uStylePalette[style], uStyleColouring * step(0.5, float(style)));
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
        in float vFade;
        in float vUp;
        in float vRoof;
        uniform vec3 uLightDir;

        /// Height over which a wall darkens towards its foot. Zero switches it off, which is what
        /// the marker pass does: a pin is not a building and should stay the colour it was given.
        uniform float uBaseShadeMetres;

        /// 1 by day, 0 at night. Markers pass 1 so a pin keeps its colour after dark.
        uniform float uDaylight;

        out vec4 fragColor;

        void main()
        {
            vec3 n = normalize(vNormal);
            float lit = max(dot(n, uLightDir), 0.0);
            // Lit by the same direction as the terrain hillshade, so a wall facing the light
            // agrees with the ground beside it. The floor keeps unlit faces from going black.
            float shade = mix(0.42, 1.0, lit);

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
                occlusion = mix(mix(0.58, 1.0, ramp), 1.0, upness);

                // Roofs read lighter than walls, and a high roof lighter still. That height cue
                // is most of what separates a skyline into buildings rather than one grey mass,
                // and it costs nothing: the vertex already knows how far up it is.
                roof = upness * (0.05 + 0.11 * clamp(vUp / 80.0, 0.0, 1.0));
            }

            vec3 surface = vColor * (shade * occlusion + roof);
            // Night. The directional term flattens as well as darkening, or a wall would go on
            // being lit from one side all night as the sun circled below the horizon.
            // Flat moonlight at night: the directional term goes away with the sun, or a
            // wall would be lit from one side all night while the light circled below.
            vec3 night = vColor * 0.42 * vec3(0.10, 0.12, 0.18);
            fragColor = vec4(mix(night, surface, uDaylight), vFade);
        }
        """;
}
