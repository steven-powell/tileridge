using Silk.NET.OpenGL;

namespace MapGl.Gl;

/// <summary>What the host's context actually gave us. Decided at runtime, never assumed.</summary>
public sealed record GlCapabilities(
    string Version,
    string Renderer,
    string Vendor,
    string ShadingLanguageVersion,
    bool IsGles,
    int MajorVersion,
    int MinorVersion,
    int MaxTextureSize,
    float MaxAnisotropy)
{
    public bool SupportsAnisotropy => MaxAnisotropy > 1f;

    /// <summary>GLSL header matching this context, so one shader body serves desktop GL and GLES.</summary>
    public string ShaderHeader => IsGles
        ? "#version 300 es\nprecision highp float;\nprecision highp sampler2D;\n"
        : "#version 330 core\n";

    /// <summary>
    /// Depth bits of the framebuffer actually being drawn into, or 0 when there is no depth buffer.
    ///
    /// <c>GL_DEPTH_BITS</c> is gone from core profiles, and the host chooses the framebuffer, so
    /// this asks the attachment directly. It matters: terrain needs depth testing, and a host that
    /// hands over a depth-less framebuffer would silently draw mountains inside out.
    /// </summary>
    public static int QueryDepthBits(GL gl, int framebuffer)
    {
        const GLEnum depthAttachmentDefault = (GLEnum)0x1801;      // GL_DEPTH
        const GLEnum depthAttachmentFbo = (GLEnum)0x8D00;          // GL_DEPTH_ATTACHMENT
        const GLEnum depthSize = (GLEnum)0x8216;                   // GL_FRAMEBUFFER_ATTACHMENT_DEPTH_SIZE (0x8213 is GREEN_SIZE)
        var attachment = framebuffer == 0 ? depthAttachmentDefault : depthAttachmentFbo;
        try
        {
            gl.GetFramebufferAttachmentParameter(GLEnum.Framebuffer, attachment, depthSize, out int bits);
            if (gl.GetError() != GLEnum.NoError) return 0;
            return bits;
        }
        catch { return 0; }
    }

    public static unsafe GlCapabilities Query(GL gl)
    {
        string Get(StringName n)
        {
            var p = gl.GetString(n);
            return p == null ? "" : new string((sbyte*)p);
        }

        var version = Get(StringName.Version);
        var sl = Get(StringName.ShadingLanguageVersion);
        // "OpenGL ES 3.0 (ANGLE ...)" vs "4.6.0 NVIDIA ...". ANGLE on Windows reports GLES.
        var isGles = version.Contains("OpenGL ES", StringComparison.OrdinalIgnoreCase);

        gl.GetInteger(GLEnum.MajorVersion, out int major);
        gl.GetInteger(GLEnum.MinorVersion, out int minor);
        if (major == 0) // GLES2-era contexts don't answer MAJOR_VERSION; parse the string.
        {
            var digits = new string(version.SkipWhile(c => !char.IsDigit(c)).TakeWhile(c => char.IsDigit(c) || c == '.').ToArray());
            var parts = digits.Split('.');
            if (parts.Length > 0) int.TryParse(parts[0], out major);
            if (parts.Length > 1) int.TryParse(parts[1], out minor);
        }
        gl.GetError(); // clear any error the probe raised

        gl.GetInteger(GLEnum.MaxTextureSize, out int maxTex);

        float aniso = 1f;
        try { gl.GetFloat((GLEnum)0x84FF /* MAX_TEXTURE_MAX_ANISOTROPY */, out aniso); } catch { }
        if (gl.GetError() != GLEnum.NoError) aniso = 1f;

        return new GlCapabilities(version, Get(StringName.Renderer), Get(StringName.Vendor), sl,
            isGles, major, minor, maxTex, aniso);
    }

    public override string ToString() =>
        $"{(IsGles ? "GLES" : "GL")} {MajorVersion}.{MinorVersion} | {Version} | {Renderer} | {Vendor} | GLSL {ShadingLanguageVersion} | maxTex={MaxTextureSize} aniso={MaxAnisotropy}";
}
