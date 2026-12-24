namespace TileRidge.Rendering;

/// <summary>
/// The lights standing on the map, as one piece of GLSL both the tile pass and the scene pass
/// compile.
///
/// One copy, because the ground and the buildings have to agree: a pool of light that stops dead
/// at a kerb because the two passes computed it differently is worse than no light at all.
/// </summary>
public static class LightShaders
{
    /// <summary>How many lights the shaders declare. Matches MapLightSet.Capacity.</summary>
    public const int Capacity = 4;

    /// <summary>
    /// The uniforms and the function. Put this in a fragment shader that has a world position and
    /// a surface normal, then add <c>mapLights(world, normal)</c> to the lit colour.
    /// </summary>
    public const string Common = """
        // Three vec4 a light: xyz position with range in w, xyz direction with the outer cosine
        // in w, and rgb colour times intensity with the inner cosine in w. Positions are in the
        // same space as the pass's own world position: map units from the view centre.
        uniform vec4 uLightPos[4];
        uniform vec4 uLightDirCone[4];
        uniform vec4 uLightColour[4];
        uniform int uLightCount;

        /// What the lights on the map add to a surface at `world` facing `n`.
        ///
        /// Returns light to add, never a multiplier: these are lamps, and a lamp can only make
        /// somewhere brighter. Zero lights returns zero and costs one comparison, which is what
        /// keeps a map with none of these bit-identical to one built before they existed.
        vec3 mapLights(vec3 world, vec3 n)
        {
            vec3 sum = vec3(0.0);
            for (int i = 0; i < 4; i++)
            {
                if (i >= uLightCount) break;

                vec3 toFrag = world - uLightPos[i].xyz;
                float range = uLightPos[i].w;
                float dist = length(toFrag);
                if (dist > range || dist < 1e-5) continue;

                vec3 L = toFrag / dist;
                float cosA = dot(L, uLightDirCone[i].xyz);
                // Full strength inside the inner cone, nothing outside the outer one, and a
                // smooth edge between. smoothstep wants its edges in increasing order and a
                // wider angle has a SMALLER cosine, so the outer cosine is the low edge.
                float cone = smoothstep(uLightDirCone[i].w, uLightColour[i].w, cosA);
                if (cone <= 0.0) continue;

                // Falls off to nothing exactly at the range, rather than inverse-square. A real
                // inverse square never reaches zero, so a light either has a hard edge where it
                // is cut off or has to be cut off so far away that every pixel pays for it. This
                // is a pool of light on a map, and a pool has an edge.
                //
                // Eased rather than squared. Squared is half dark at a third of the way out,
                // which for a camera's coverage cone -- the thing this was built for -- leaves
                // most of the area it can see unlit and says the wrong thing. This holds up
                // through the middle and softens at the rim.
                float t = 1.0 - dist / range;
                float fall = t * t * (3.0 - 2.0 * t);

                // Mostly flat rather than fully lambert. The point of this on a map is to show
                // where the light reaches, and a floor that drops to black on ground tilted away
                // hides exactly that. A slope facing the lamp is still brighter.
                float lambert = max(dot(n, -L), 0.0);
                sum += uLightColour[i].rgb * cone * fall * (0.35 + 0.65 * lambert);
            }
            return sum;
        }
        """;
}
