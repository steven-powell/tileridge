#version 450
// Soft at the edges and faded towards the tail, which is what keeps a two triangle quad from
// reading as a two triangle quad.

layout(location = 0) in float vAlongQuad;
layout(location = 1) in float vAcrossQuad;
layout(location = 2) in float vShade;

layout(location = 0) out vec4 fragColor;

void main()
{
    float across = 1.0 - abs(vAcrossQuad);
    float along = 0.35 + 0.65 * vAlongQuad;
    // No discard. glslc turns one into OpDemoteToHelperInvocation, a capability this device
    // does not have enabled, and no other shader here discards either. A fragment at the
    // corner of the quad simply blends as nothing, which is what the discard was for.
    float a = across * across * along * vShade;
    fragColor = vec4(vec3(0.86, 0.90, 0.96) * (0.5 + 0.5 * vShade), a);
}
