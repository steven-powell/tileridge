// Generated from SkyShaders.Common in src/TileRidge.Core/Rendering/SkyShaders.cs.
// Do not edit here: SkyShadersTests asserts the two are the same text, so that the sky
// Vulkan draws and the sky OpenGL draws cannot drift apart without a test saying so.
// Regenerate with: python tools/scripts/sync-sky-glsl.py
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
