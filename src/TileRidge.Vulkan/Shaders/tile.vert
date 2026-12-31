#version 450
// The tile shader, as Vulkan needs it. Same arithmetic as the GL version in
// TileRidge.Core/Rendering/TileShaders.cs — only the plumbing differs: explicit locations, the
// per-frame block in a uniform buffer and the per-tile values in push constants.

layout(location = 0) in vec3 aGrid;     // x,y = position in tile (0..1, east/north), z = 1 on skirt
layout(location = 1) in vec3 aTerrain;  // x = elevation in metres, yz = dh/du, dh/dv across the tile

layout(set = 0, binding = 0) uniform TileFrame {
    mat4 viewProj;
    vec4 light;        // xyz = direction, w = hillshade strength
    vec4 fade;         // x = start, y = end, z = opacity, w = overlay opacity
    vec4 shadow;       // declared only to reach what follows it; the fragment stage reads it
    vec4 vectorParams; // likewise
    vec4 globe;        // x = blend, y = radius in map units, z = centre y over R, w = 1/R
    vec4 sun;          // declared only to reach what follows it; the fragment stage reads it
    vec4 polar;        // likewise
    vec4 data;         // x = data-field opacity, y = whether it takes the light
} frame;

// 112 bytes, which fits the 128 every Vulkan implementation guarantees.
layout(push_constant) uniform TilePush {
    vec4 rect;         // xy = origin, zw = size, relative to the render origin
    vec4 colorUv;      // x = scale, yz = offset
    vec4 overlayUv;
    vec4 params;       // x = units per metre, y = skirt depth, z = base height
    vec4 vectorUv;     // Mapsui's vector layer, on the same terms as the overlay
    vec4 nightUv;      // the city lights, likewise; they stop at a far coarser level
    vec4 dataUv;       // the data field, likewise
} tile;

layout(location = 0) out vec2 vUv;
layout(location = 1) out vec2 vOverlayUv;
layout(location = 2) out vec3 vNormal;
layout(location = 3) out float vFade;
layout(location = 4) out vec3 vWorld;      // render-origin space, where a shadow ray starts
layout(location = 5) out vec2 vVectorUv;
layout(location = 6) out vec2 vNightUv;
layout(location = 7) out vec2 vDataUv;

void main()
{
    vec2 world = tile.rect.xy + aGrid.xy * tile.rect.zw;
    // Texture rows run north to south, so the north-running grid axis is flipped.
    vUv = vec2(tile.colorUv.y + aGrid.x * tile.colorUv.x,
               tile.colorUv.z + (1.0 - aGrid.y) * tile.colorUv.x);
    vOverlayUv = vec2(tile.overlayUv.y + aGrid.x * tile.overlayUv.x,
                      tile.overlayUv.z + (1.0 - aGrid.y) * tile.overlayUv.x);
    vVectorUv = vec2(tile.vectorUv.y + aGrid.x * tile.vectorUv.x,
                     tile.vectorUv.z + (1.0 - aGrid.y) * tile.vectorUv.x);
    vNightUv = vec2(tile.nightUv.y + aGrid.x * tile.nightUv.x,
                    tile.nightUv.z + (1.0 - aGrid.y) * tile.nightUv.x);
    vDataUv = vec2(tile.dataUv.y + aGrid.x * tile.dataUv.x,
                   tile.dataUv.z + (1.0 - aGrid.y) * tile.dataUv.x);
    float h = (tile.params.z + aTerrain.x - aGrid.z * tile.params.y) * tile.params.x;

    vec2 slope = aTerrain.yz * tile.params.x / max(tile.rect.zw, vec2(1e-6));
    vec3 pos = vec3(world, h);
    vec3 normal = vec3(-slope, 1.0);
    float d = length(world);
    float fade = 1.0 - clamp((d - frame.fade.x) / max(frame.fade.y - frame.fade.x, 1.0), 0.0, 1.0);

    // The same warp as TileShaders.Vertex, field for field. See the comments there.
    if (frame.globe.x > 0.0)
    {
        float yr = frame.globe.z + world.y * frame.globe.w;
        float dlon = world.x * frame.globe.w;
        float sinp = tanh(yr), cosp = 1.0 / cosh(yr);
        // Mercator's edge pulled onto the axis, which closes the hole at each pole. See the
        // comment in TileShaders.Vertex.
        if (abs(yr) > 3.14059)
        {
            sinp = sign(yr);
            cosp = 0.0;
        }
        float sin0 = tanh(frame.globe.z), cos0 = 1.0 / cosh(frame.globe.z);
        float cd = cos(dlon), sd = sin(dlon);
        vec3 n = vec3(cosp * sd,
                      cos0 * sinp - sin0 * cosp * cd,
                      sin0 * sinp + cos0 * cosp * cd);
        pos = mix(pos, frame.globe.y * (n - vec3(0.0, 0.0, 1.0)) + n * h, frame.globe.x);

        vec3 axis = vec3(0.0, cos0, sin0);
        vec3 e = cross(axis, n);
        float el = length(e);
        vec3 east = el > 1e-6 ? e / el : vec3(1.0, 0.0, 0.0);
        normal = mix(normal, -slope.x * east - slope.y * cross(n, east) + n, frame.globe.x);
        fade = mix(fade, 1.0, frame.globe.x);
    }

    vNormal = normal;
    vWorld = pos;
    vFade = fade;
    gl_Position = frame.viewProj * vec4(pos, 1.0);
    // The camera builds an OpenGL projection, whose clip depth runs -w to w. Vulkan's runs 0 to
    // w. Corrected here, in the backend's own shader, rather than in the camera the other two
    // backends share. The Y flip is handled by a negative viewport height instead, which leaves
    // triangle winding alone.
    gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5;
}
