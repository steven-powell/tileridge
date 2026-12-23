#version 450
// Solid models — vehicles, people, extruded buildings. Same arithmetic as the GL version in
// TileRidge.Core/Rendering/SceneShaders.cs. Everything per-call lives in push constants, because the
// building layer draws one tile at a time, each anchored somewhere different.

layout(location = 0) in vec3 aPos;      // model space, metres: x east, y north, z up
layout(location = 1) in vec3 aNormal;
layout(location = 2) in float aGround;  // metres of ground elevation under this vertex
layout(location = 3) in vec3 iPos;      // metres from the scene anchor; z is ground height
layout(location = 4) in float iYaw;     // radians, clockwise from north
layout(location = 5) in float iScale;
layout(location = 6) in vec4 iColor;   // rgb, then 0 invisible to 1 solid
layout(location = 7) in float aStyle;   // bits 1-3 style, 4-6 facade variant, 8 set on a roof
layout(location = 8) in vec2 aWall;     // bays across this wall and storeys up it

// One colour per building style, and whether to use them. A separate binding rather than more
// push constants: the push block is already 128 bytes, which is all any device guarantees.
layout(set = 0, binding = 2) uniform ScenePalette {
    vec4 colours[8];      // rgb per style; w is 1 in the first entry when colouring is on
    vec4 eye;             // xyz where the eye is in world space, w the reflection strength
    vec4 sky;             // rgb behind the map, which a reflection off glass must agree with
} palette;

// 128 bytes, exactly the limit every implementation guarantees.
layout(push_constant) uniform ScenePush {
    mat4 viewProj;
    vec4 anchor;      // xy = anchor, z = units per metre, w = ground units per metre
    vec4 light;       // xyz = direction, w = base shade metres
    vec4 fade;        // x = start, y = end
    vec4 shadow;      // x = strength, y = normal offset in world units, z = ray length
} pc;

layout(location = 0) out vec3 vNormal;
layout(location = 1) out vec3 vColor;
layout(location = 2) out float vFade;
layout(location = 3) out float vUp;
// Model space, in metres, after the instance scale but before the yaw: the facade pattern turns
// with the building, which is the whole point of working in the model's own frame.
layout(location = 4) out vec3 vModel;
// Where this vertex ends up, in the same space the acceleration structure is built in, so a
// shadow ray can start from the surface it is shading.
layout(location = 5) out vec3 vWorld;
layout(location = 6) out float vRoof;   // 1 on a roof face, 0 on a wall
layout(location = 7) out float vVariant;
layout(location = 8) out vec2 vWall;
layout(location = 9) out vec3 vWorldPos;   // map units from the render origin, for reflections
layout(location = 10) out float vAlpha;

void main()
{
    // Clockwise, because iYaw is a compass bearing: a model faces north at zero, and turning to
    // a bearing of 90 degrees should point it east.
    float c = cos(iYaw), s = sin(iYaw);
    vec3 p = aPos * iScale;
    vec3 r = vec3(p.x * c + p.y * s, -p.x * s + p.y * c, p.z);
    vec3 n = vec3(aNormal.x * c + aNormal.y * s, -aNormal.x * s + aNormal.y * c, aNormal.z);

    vec2 world = pc.anchor.xy + (iPos.xy + r.xy) * pc.anchor.z;
    float z = (iPos.z + aGround) * pc.anchor.w + r.z * pc.anchor.z;

    vNormal = n;
    vWorld = vec3(world, z);
    // The style's colour where the mesh carries one and colouring is on, otherwise the
    // instance's. A building tile is one instance for thousands of buildings, so this is the
    // only way one of them can differ from its neighbours.
    // Three bits, not seven: the palette has eight entries and the facade variant sits in the
    // bits just above the style. Masking wider reads off the end of the palette.
    int style = int(mod(aStyle, 8.0));
    float useStyle = palette.colours[0].w * step(0.5, float(style));
    vColor = mix(iColor.rgb, palette.colours[style].rgb, useStyle);
    vAlpha = iColor.a;
    // Bit eight of the style says roof. A pitched roof's normal still points most of the way
    // up, so deciding roof from the normal alone would give a 32-degree slope a share of the
    // window pattern and of the lit windows after dark.
    vRoof = step(128.0, aStyle);
    vVariant = floor(mod(aStyle / 8.0, 8.0));
    vWall = aWall;
    vWorldPos = vec3(world, z);
    vUp = p.z;
    vModel = p;
    float d = length(world);
    vFade = 1.0 - clamp((d - pc.fade.x) / max(pc.fade.y - pc.fade.x, 1.0), 0.0, 1.0);
    gl_Position = pc.viewProj * vec4(world, z, 1.0);
    // The camera builds an OpenGL projection, whose clip depth runs -w to w. Vulkan's runs 0 to
    // w. Corrected here, in the backend's own shader, rather than in the camera the other two
    // backends share. The Y flip is handled by a negative viewport height instead, which leaves
    // triangle winding alone.
    gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;
}
