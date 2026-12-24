namespace TileRidge.Rendering;

/// <summary>
/// A physically motivated sky: Rayleigh scattering off air molecules, which is why the zenith is
/// blue and a low sun is red, and Mie scattering off dust, which is why there is a white glare
/// around the sun.
///
/// <para>Closed form, not ray-marched. The integral of single scattering through a medium of
/// uniform density has an exact solution, and using it rather than a loop is what lets the same
/// function run in the sky pass and inside the glass reflection on a building: a loop in the
/// scene shader would cost a city of fragments many times over, and glass reflecting a different
/// sky from the one drawn beside it is exactly the incoherence this is meant to avoid.</para>
///
/// <para>Every coefficient is premultiplied by its scale height, so the numbers the shader works
/// with are around 0.1 rather than around 1e-6. GLES guarantees only <c>mediump</c> for
/// <c>float</c> in a fragment shader, whose smallest normal value is about 6e-5, and desktop
/// Chrome cannot show the difference because its mediump is 32 bits.</para>
/// </summary>
public static class SkyShaders
{
    /// <summary>
    /// The scattering function, shared by the sky pass and by the reflection on glass.
    ///
    /// <para><c>dir</c> is a unit view ray in world space with +Z up. <c>sunDir</c> points at the
    /// sun. Rays below the horizon return the haze that sits just above it, because that is what
    /// the distance-faded edge of the ground blends onto: a textbook atmosphere returns black
    /// there, and the fade would meet it as a visible step.</para>
    /// </summary>
    public const string Common = """
        // Rayleigh and Mie extinction, each already multiplied by its scale height (8 km and
        // 1.2 km), so these are optical depths at the zenith rather than per-metre coefficients.
        const vec3  kBetaRayleigh = vec3(0.0464, 0.1080, 0.2648);
        const float kBetaMie = 0.0252;
        const float kMieG = 0.76;          // how strongly dust throws light forward
        const float kMultiScatter = 0.012; // how much light has bounced more than once

        // How much atmosphere a ray passes through relative to straight up. Kasten and Young's
        // approximation, which stays finite all the way down to the horizon where a plain
        // 1/cos(zenith) diverges.
        float skyAirMass(float cosZenith)
        {
            float c = clamp(cosZenith, 0.0, 1.0);
            float zenithDeg = degrees(acos(c));
            return 1.0 / (c + 0.15 * pow(max(93.885 - zenithDeg, 1.0), -1.253));
        }

        vec3 skyScatter(vec3 dir, vec3 sunDir, float daylight, float haze)
        {
            // Looking down there is no atmosphere to integrate, so take the answer from just
            // above the horizon instead. The ground fades to transparent at its far edge and
            // settles onto this colour, and a step here would draw itself as a line along the
            // horizon. The same floor applies to rays pointing up: flooring only the downward
            // ones puts the step back, because what follows changes fastest near zero.
            float up = dir.z;
            vec3 ray = normalize(vec3(dir.xy, max(up, 1e-3)));

            float mView = skyAirMass(ray.z);

            // How much air the sunlight crossed before it was scattered towards the eye.
            //
            // Not simply the air mass at the observer, which is the single thing that decides
            // whether a low sun leaves a blue sky or an olive one. Scattering happens at height,
            // and the sun's path from up there is shorter: a ray climbing towards the zenith
            // leaves the dense air almost at once, while one along the horizon stays low for a
            // long way. Use the same air mass taken as though the observer stood that high.
            //
            // The curve between the two rises fast and then levels off. Keeping the horizon low
            // is what keeps a sunset red, and lifting the rest quickly is what keeps the sky
            // above it blue; a straight line between them gives one or the other but not both.
            //
            // An exponential rather than a fractional power, which was the first thing tried: a
            // power below one has an infinite slope at zero, so the few rows either side of the
            // horizon changed many times faster than the rest of the sky and drew themselves as
            // a line along it. This one has a finite slope at zero and so cannot.
            float scatterHeight = 0.1 + 1.8 * (1.0 - exp(-7.0 * clamp(ray.z, 0.0, 1.0)));
            float mSun = skyAirMass(sunDir.z) * exp(-scatterHeight);

            float cosTheta = dot(ray, sunDir);
            float phaseRayleigh = (3.0 / (16.0 * 3.14159265)) * (1.0 + cosTheta * cosTheta);
            float g2 = kMieG * kMieG;
            float phaseMie = (1.0 - g2) /
                (4.0 * 3.14159265 * pow(max(1.0 + g2 - 2.0 * kMieG * cosTheta, 1e-4), 1.5));

            vec3 betaMie = vec3(kBetaMie * haze);
            vec3 betaTotal = kBetaRayleigh + betaMie;

            // Single scattering through a medium of uniform density, integrated exactly: what
            // scatters towards the eye from each point along the ray is attenuated by the sun's
            // path to that point and by the eye's path back from it. With constant coefficients
            // that integral is beta * phase * exp(-beta * mSun) * (1 - exp(-beta * mView)) / beta.
            vec3 sunPath = exp(-betaTotal * mSun);
            vec3 viewPath = exp(-betaTotal * mView);
            vec3 single = (kBetaRayleigh * phaseRayleigh + betaMie * phaseMie)
                        / max(betaTotal, vec3(1e-4)) * sunPath;

            // Light that has bounced more than once. It arrives from the whole dome rather than
            // from the sun's direction, so it has not been reddened by the sun's long path, and
            // it is what keeps the sky overhead blue while the sun itself is setting. Without it
            // single scattering alone turns the upper sky olive at dusk, which reads as wrong
            // immediately even though every term producing it is correct.
            //
            // Faded out towards the horizon: multiply scattered light reaches the eye over a
            // short path looking up and is swamped by the direct, reddened beam looking along
            // the ground, and leaving it in down there would wash the sunset out of the horizon.
            vec3 multi = kBetaRayleigh / max(betaTotal, vec3(1e-4))
                       * kMultiScatter * smoothstep(0.0, 0.35, clamp(ray.z, 0.0, 1.0));

            vec3 scattered = (single + multi) * (1.0 - viewPath);

            // The sun below the horizon still lights the sky from beneath, which is the whole of
            // twilight; a few degrees further down and there is nothing left to scatter.
            float sunUp = smoothstep(-0.18, 0.06, sunDir.z);
            scattered *= sunUp * 30.0;

            // Tonemapped here rather than by the caller, so a reflection is mapped exactly as the
            // sky it reflects. Otherwise bright glass ends up brighter than the sky behind it.
            vec3 mapped = vec3(1.0) - exp(-1.3 * scattered);

            // What is left when the sun has gone: not black, which reads as a hole in the frame,
            // but the deep blue a clear night actually is, darkest overhead.
            vec3 night = mix(vec3(0.030, 0.043, 0.075), vec3(0.008, 0.012, 0.028),
                             clamp(ray.z, 0.0, 1.0));
            vec3 lit = mix(night, mapped, clamp(sunUp, 0.0, 1.0));

            // Follow the map's own light level where a caller has set one by hand. Normally the
            // sun sets both and this is exactly 1, because the two are functions of the same
            // solar altitude; where an application has dimmed the map itself, a sky still at
            // noon over a city at dusk is precisely the mismatch a shared sky is meant to end.
            // It reaches the glass too, because the glass calls this same function.
            //
            // Towards the night sky rather than towards black. Scaling the colour instead left
            // the sky pure black every night, because the quotient is zero once the sun is more
            // than six degrees down -- which took the night colour with it, and a hole in the
            // frame is the one thing that colour is there to prevent.
            float daylightFromSun = smoothstep(-0.105, 0.105, sunDir.z);
            float follow = clamp(clamp(daylight, 0.0, 1.0) / max(daylightFromSun, 0.02), 0.0, 1.0);
            vec3 colour = mix(night, lit, follow);

            // Looking down: the same haze, dimmed, so the faded edge of the ground has somewhere
            // to go and the two meet without a seam.
            return up < 0.0 ? colour * mix(1.0, 0.55, clamp(-up * 3.0, 0.0, 1.0)) : colour;
        }
        """;

    /// <summary>
    /// A triangle big enough to cover the frame, built from the vertex index alone so the pass
    /// needs no vertex buffer at all. One triangle rather than two: a quad's diagonal makes the
    /// hardware shade the pixels along it twice.
    /// </summary>
    public const string Vertex = """
        out vec2 vNdc;
        void main()
        {
            vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2) * 2.0 - 1.0;
            vNdc = p;
            gl_Position = vec4(p, 1.0, 1.0);
        }
        """;

    public const string Fragment = """
        in vec2 vNdc;
        out vec4 fragColor;

        uniform vec3 uForward;      // the view ray at the centre of the frame
        uniform vec3 uRight;        // already scaled by tan(fov/2) * aspect
        uniform vec3 uUp;           // already scaled by tan(fov/2)
        uniform vec3 uSunDir;
        uniform float uDaylight;
        uniform float uHaze;
        uniform float uSunDisc;

        """ + Common + """

        void main()
        {
            vec3 dir = normalize(uForward + uRight * vNdc.x + uUp * vNdc.y);
            vec3 c = skyScatter(dir, uSunDir, uDaylight, uHaze);

            // The disc itself, only in the sky: a mirrored disc on a tower is a hard white dot,
            // whereas the glare around it reflects perfectly well through the scattering above.
            float cosTheta = dot(dir, uSunDir);
            float disc = smoothstep(0.99993, 0.99998, cosTheta)
                       * smoothstep(-0.02, 0.05, uSunDir.z) * step(0.0, dir.z);
            c += disc * uSunDisc * vec3(1.0, 0.94, 0.84);

            fragColor = vec4(c, 1.0);
        }
        """;
}
