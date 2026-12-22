using Silk.NET.OpenGL;
using TileRidge.Gl;

namespace TileRidge.Rendering;

/// <summary>A linked GL program, with compile and link logs surfaced as exceptions rather than swallowed.</summary>
public sealed class ShaderProgram : IDisposable
{
    private readonly GL _gl;
    private readonly Dictionary<string, int> _uniforms = new();

    public uint Handle { get; }

    public ShaderProgram(GL gl, GlCapabilities caps, string vertexBody, string fragmentBody)
    {
        _gl = gl;
        var header = caps.ShaderHeader;
        var vs = Compile(ShaderType.VertexShader, header + vertexBody);
        var fs = Compile(ShaderType.FragmentShader, header + fragmentBody);

        Handle = _gl.CreateProgram();
        _gl.AttachShader(Handle, vs);
        _gl.AttachShader(Handle, fs);
        _gl.LinkProgram(Handle);

        _gl.GetProgram(Handle, ProgramPropertyARB.LinkStatus, out int ok);
        if (ok == 0)
            throw new InvalidOperationException($"Shader link failed: {_gl.GetProgramInfoLog(Handle)}");

        _gl.DetachShader(Handle, vs);
        _gl.DetachShader(Handle, fs);
        _gl.DeleteShader(vs);
        _gl.DeleteShader(fs);
    }

    private uint Compile(ShaderType type, string source)
    {
        var shader = _gl.CreateShader(type);
        _gl.ShaderSource(shader, source);
        _gl.CompileShader(shader);
        _gl.GetShader(shader, ShaderParameterName.CompileStatus, out int ok);
        if (ok == 0)
        {
            var log = _gl.GetShaderInfoLog(shader);
            _gl.DeleteShader(shader);
            throw new InvalidOperationException($"{type} compile failed: {log}\n--- source ---\n{source}");
        }
        return shader;
    }

    public void Use() => _gl.UseProgram(Handle);

    public int Uniform(string name)
    {
        if (!_uniforms.TryGetValue(name, out var loc))
            _uniforms[name] = loc = _gl.GetUniformLocation(Handle, name);
        return loc;
    }

    public void Dispose() => _gl.DeleteProgram(Handle);
}
