#version 460

layout(location = 0) out vec2 vNdc;

// A triangle big enough to cover the frame, from the vertex index alone, so the pass needs no
// vertex buffer at all. One triangle rather than two: a quad's diagonal makes the hardware
// shade the pixels along it twice.
void main()
{
    vec2 p = vec2((gl_VertexIndex << 1) & 2, gl_VertexIndex & 2) * 2.0 - 1.0;
    vNdc = p;
    // The viewport has negative height, which is how this backend tells Vulkan that Y runs up,
    // so the same coordinates land on the same rows as they do in OpenGL and no flip is needed
    // here. Depth is the far plane; nothing tests against it.
    gl_Position = vec4(p, 1.0, 1.0);
}
