using System.Runtime.InteropServices;
using Silk.NET.Core.Contexts;
using Silk.NET.OpenGL;

namespace TileRidge.Gl;

/// <summary>
/// Builds a Silk.NET <see cref="GL"/> from whatever proc-address mechanism the host offers,
/// so Core has exactly one renderer for every host.
/// </summary>
public static class GlProcLoader
{
    /// <summary>Creates a GL instance from a raw getProcAddress delegate (e.g. Avalonia's GlInterface.GetProcAddress).</summary>
    public static GL FromGetProcAddress(Func<string, IntPtr> getProcAddress)
        => GL.GetApi(new LamdaNativeContext(name =>
        {
            var p = getProcAddress(name);
            // Some loaders expose only the core name, others only the ARB/EXT alias. Try common suffixes.
            if (p == IntPtr.Zero)
                foreach (var suffix in Suffixes)
                {
                    p = getProcAddress(name + suffix);
                    if (p != IntPtr.Zero) break;
                }
            return p;
        }));

    private static readonly string[] Suffixes = ["ARB", "EXT", "OES", "KHR"];

    /// <summary>
    /// Creates a GL instance for a current WGL (desktop Windows) context, as created by GLWpfControl.
    /// wglGetProcAddress returns null for GL 1.0/1.1 entry points, so opengl32.dll is used as a fallback;
    /// getting this wrong is the classic cause of a null glClear/glGetString on WPF.
    /// </summary>
    public static GL FromWgl()
    {
        var opengl32 = NativeLibrary.Load("opengl32.dll");
        return FromGetProcAddress(name =>
        {
            var p = wglGetProcAddress(name);
            // wglGetProcAddress may return these sentinel "error" values rather than null.
            if (p == IntPtr.Zero || p == 1 || p == 2 || p == 3 || p == -1)
                p = NativeLibrary.TryGetExport(opengl32, name, out var ex) ? ex : IntPtr.Zero;
            return p;
        });
    }

    [DllImport("opengl32.dll", CharSet = CharSet.Ansi)]
    private static extern IntPtr wglGetProcAddress(string lpszProc);
}
