using System.Numerics;
using System.Text.RegularExpressions;
using TileRidge.Camera;
using TileRidge.Gl;
using TileRidge.Rendering;
using Xunit;

namespace TileRidge.Core.Tests;

public class SkyShadersTests
{
    /// <summary>
    /// Finds the repository root from the test binary, so this runs wherever the tests are run
    /// from. Null when the sources are not beside the build, which is the published case.
    /// </summary>
    private static string? RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TileRidge.sln")))
            dir = dir.Parent;
        return dir?.FullName;
    }

    /// <summary>
    /// Vulkan compiles its shaders from files on disk, so the scattering function exists twice:
    /// once as the C# string OpenGL and WebGL build from, once as sky.glsl. They have to be the
    /// same text, or the sky one backend draws quietly stops being the sky another draws -- and
    /// the two are never on screen together, so nobody would see it.
    ///
    /// Regenerate with: python tools/scripts/sync-sky-glsl.py
    /// </summary>
    [Fact]
    public void TheVulkanCopyOfTheScatteringIsTheSameTextAsTheOpenGlOne()
    {
        var root = RepositoryRoot();
        Assert.True(root is not null, "could not find the repository root from " + AppContext.BaseDirectory);

        var path = Path.Combine(root!, "src", "TileRidge.Vulkan", "Shaders", "sky.glsl");
        Assert.True(File.Exists(path), path + " is missing");

        var onDisk = File.ReadAllText(path).Replace("\r\n", "\n");
        // Everything after the generated-file notice, which has no counterpart in the C# string.
        var body = onDisk[(onDisk.IndexOf("// Rayleigh", StringComparison.Ordinal))..].TrimEnd();

        // Compared as the compiler hands it over: a raw string literal has already had the
        // indentation of its closing delimiter removed, so stripping any more here would be
        // comparing against something neither backend ever sees.
        var expected = SkyShaders.Common.Replace("\r\n", "\n").TrimEnd();

        Assert.Equal(expected, body);
    }

    /// <summary>
    /// Both the sky pass and the reflection on glass call the same function, so the glass can
    /// never reflect a different sky from the one drawn beside it.
    /// </summary>
    [Fact]
    public void TheSkyPassAndTheReflectionShareOneFunction()
    {
        Assert.Contains("skyScatter", SkyShaders.Fragment);
        Assert.Contains(SkyShaders.Common, SkyShaders.Fragment);
        Assert.Contains("skyScatter", SceneShaders.Fragment);
        Assert.Contains("vec3 skyScatter(", SceneShaders.Fragment);
    }

    /// <summary>
    /// A raw string literal pasted straight after a line ending in a // comment is swallowed by
    /// that comment, with nothing reported anywhere: the shader compiles and the function is
    /// simply absent. It has happened in this project before, to the map lights.
    ///
    /// Checked at the splice itself -- the line the shared text was dropped onto -- rather than
    /// at the function, which sits several lines inside the shared text and so could never have
    /// a comment above it whatever went wrong.
    /// </summary>
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void TheSharedTextWasNotSwallowedByTheCommentAboveTheSpliceInTheSceneShader(bool sky)
    {
        var shader = (sky ? SkyShaders.Fragment : SceneShaders.Fragment).Replace("\r\n", "\n");
        var firstSharedLine = SkyShaders.Common.Replace("\r\n", "\n")
            .Split('\n').First(l => l.Trim().Length > 0);

        var at = shader.IndexOf(firstSharedLine, StringComparison.Ordinal);
        Assert.True(at >= 0, "the shared scattering text is not in the shader at all");

        var before = shader[..at].TrimEnd('\n', ' ');
        var lastLine = before[(before.LastIndexOf('\n') + 1)..];
        var comment = lastLine.IndexOf("//", StringComparison.Ordinal);
        Assert.True(comment < 0, $"the line the shared text lands on is a comment: \"{lastLine}\"");
    }

    /// <summary>The GLSL version line is added by the header, so a body must not carry its own.</summary>
    [Fact]
    public void TheShaderBodiesLeaveTheVersionLineToTheHeader()
    {
        Assert.DoesNotContain("#version", SkyShaders.Vertex);
        Assert.DoesNotContain("#version", SkyShaders.Fragment);
        Assert.DoesNotContain("#version", SkyShaders.Common);
    }
}

public class SkyCameraTests
{
    private static MapCamera Camera(double pitch, double bearing) => new()
    {
        Width = 1280,
        Height = 720,
        Resolution = 4.0,
        CenterX = 544000,
        CenterY = 6868000,
        MaxPitch = MapCamera.PitchCeiling,
        Pitch = pitch,
        Bearing = bearing,
    };

    /// <summary>
    /// The basis the sky casts its rays from is read out of the view matrix. It has to agree
    /// with the camera's own eye and target exactly, at every tilt and every bearing: the sky is
    /// the one pass that bypasses the view-projection, so nothing else would catch it being
    /// mirrored or turned the wrong way.
    /// </summary>
    [Theory]
    [InlineData(0.0, 0.0)] [InlineData(0.0, 90.0)] [InlineData(30.0, 37.0)]
    [InlineData(60.0, 180.0)] [InlineData(85.0, 0.0)] [InlineData(85.0, 270.0)]
    public void ForwardPointsFromTheEyeAtWhatTheCameraIsLookingAt(double pitch, double bearing)
    {
        var cam = Camera(pitch, bearing);
        var (right, up, forward) = cam.GetBasis();
        var (ex, ey, ez) = cam.Eye;
        var want = Vector3.Normalize(new Vector3(
            (float)(cam.CenterX - ex), (float)(cam.CenterY - ey), (float)(cam.GroundHeight - ez)));

        Assert.True((forward - want).Length() < 1e-5f, $"forward {forward} should be {want}");
        Assert.True(Math.Abs(Vector3.Dot(right, up)) < 1e-5f, "right and up are not perpendicular");
        Assert.True(Math.Abs(Vector3.Dot(right, forward)) < 1e-5f, "right and forward are not perpendicular");
        Assert.True(Math.Abs(right.Length() - 1f) < 1e-5f, "right is not unit length");
    }

    /// <summary>
    /// Bearing turns the view anticlockwise, which is the opposite of a compass bearing, and the
    /// sky is cast from a basis rather than from that angle. Looking north, screen right is east.
    /// </summary>
    [Fact]
    public void LookingNorthPutsEastOnTheRight()
    {
        var (right, _, _) = Camera(60, 0).GetBasis();
        Assert.True(right.X > 0.99f, $"right should point east, it points {right}");
    }

    /// <summary>
    /// Where the rays say the horizon is, against where the ground actually stops. These are two
    /// entirely separate pieces of maths -- one a basis, one a ray against a plane -- and the
    /// seam between the sky and the ground is exactly where a disagreement would show.
    /// </summary>
    [Theory]
    [InlineData(70.0)] [InlineData(80.0)] [InlineData(85.0)]
    public void TheRaysPutTheHorizonWhereTheGroundStops(double pitch)
    {
        var cam = Camera(pitch, 0);
        var (_, up, forward) = cam.GetBasis();
        var tan = (float)Math.Tan(cam.FieldOfView * Math.PI / 360.0);
        var ndc = -forward.Z / (up.Z * tan);
        var rowFromRays = (1.0 - ndc) * 0.5 * cam.Height;

        var lastSkyRow = -1;
        for (var y = 0; y < (int)cam.Height; y++)
            if (cam.TryScreenToGround(cam.Width / 2.0, y) is null) lastSkyRow = y;

        Assert.InRange(rowFromRays, lastSkyRow, lastSkyRow + 2);
    }

    /// <summary>
    /// Scaled into the uniforms, a ray at the centre of the frame is the view direction and one
    /// at the edge is at half the field of view from it.
    /// </summary>
    [Fact]
    public void TheEdgeOfTheFrameIsHalfAFieldOfViewFromTheCentre()
    {
        using var engine = new TileRidgeEngine();
        engine.Camera.Width = 1280;
        engine.Camera.Height = 720;
        engine.Camera.MaxPitch = MapCamera.PitchCeiling;
        engine.Camera.Pitch = 70;
        var u = engine.SkyUniformsNow(0, 0, 1);

        Assert.True((u.RayAt(0, 0) - u.Forward).Length() < 1e-5f, "the centre ray is not the view direction");

        var top = u.RayAt(0, 1);
        var halfFov = engine.Camera.FieldOfView * 0.5;
        var measured = Math.Acos(Math.Clamp(Vector3.Dot(top, u.Forward), -1, 1)) * 180.0 / Math.PI;
        Assert.Equal(halfFov, measured, 3);
    }
}

public class SkyOptionsTests
{
    [Fact]
    public void TurningTheSkyOnAsksTheHostForAFrame()
    {
        var asked = 0;
        var sky = new SkyOptions { Changed = () => asked++ };
        sky.Enabled = true;
        sky.Haze = 2.5;
        sky.SunDisc = 0.0;
        Assert.Equal(3, asked);
    }

    [Fact]
    public void SettingASettingToWhatItAlreadyIsAsksForNothing()
    {
        var asked = 0;
        var sky = new SkyOptions { Enabled = true, Haze = 2.0 };
        sky.Changed = () => asked++;
        sky.Enabled = true;
        sky.Haze = 2.0;
        Assert.Equal(0, asked);
    }

    [Fact]
    public void ASkyIsOffUntilItIsAskedFor()
    {
        using var engine = new TileRidgeEngine();
        Assert.False(engine.Sky.Enabled);
        Assert.False(engine.SkyDrawn);
    }

    /// <summary>
    /// The sky needs the sun's real altitude, which the lighting vector does not carry: that one
    /// is held above the horizon so no slope is ever shaded from underneath. Without this there
    /// is no sunset, only a sky that goes from blue to black.
    /// </summary>
    [Fact]
    public void TheSkyIsGivenTheSunsRealAltitudeAndNotTheOneHeldAboveTheHorizon()
    {
        using var engine = new TileRidgeEngine();
        engine.TerrainOptions.LightAltitudeDegrees = -10;
        engine.TerrainOptions.LightAzimuthDegrees = 0;

        var lighting = engine.TerrainOptions.LightDirection();
        Assert.True(lighting.Z > 0, "the lighting vector is supposed to stay above the horizon");

        // With the sun switched off there is no real altitude to have, so the sky uses the same
        // manual vector; the point of the test is the path that reads the solar position.
        engine.Camera.CenterX = 0;
        engine.Camera.CenterY = 8300000;              // far north, so midnight is well below
        engine.Sun.Enabled = true;
        engine.Sun.SetTime(new DateTimeOffset(2026, 12, 21, 23, 0, 0, TimeSpan.Zero));

        var sky = engine.SunDirectionForSky();
        Assert.True(sky.Z < 0, $"the sky should see the sun below the horizon, it sees z={sky.Z}");
    }

public class TiltedDragTests
{
    private static TileRidgeEngine Tilted(double pitch)
    {
        var engine = new TileRidgeEngine();
        engine.Camera.Width = 1280;
        engine.Camera.Height = 720;
        engine.Camera.Resolution = 4.0;
        engine.Camera.CenterX = 544000;
        engine.Camera.CenterY = 6868000;
        engine.Camera.MaxPitch = MapCamera.PitchCeiling;
        engine.Camera.Pitch = pitch;
        return engine;
    }

    private static int LastSkyRow(MapCamera cam)
    {
        var last = -1;
        for (var y = 0; y < (int)cam.Height; y++)
            if (cam.TryScreenToGround(cam.Width / 2.0, y) is null) last = y;
        return last;
    }

    /// <summary>
    /// Ground near the horizon is foreshortened, so a pixel there covers more ground and a
    /// sticky drag has to move further. Past a point the ray is so nearly parallel to the ground
    /// that the answer stops meaning anything: at 70 degrees of tilt a ten-pixel drag one row
    /// under the horizon moves the map over a thousand kilometres. Measured, not reasoned.
    /// </summary>
    [Fact]
    public void ADragJustUnderTheHorizonDoesNotThrowTheMapAcrossTheWorld()
    {
        using var engine = Tilted(70);
        var y = LastSkyRow(engine.Camera) + 1;
        var before = (engine.Camera.CenterX, engine.Camera.CenterY);

        engine.MaxDragLeverage = 0;                 // off, which is what the code used to do
        engine.Drag((640, y), (640, y + 10));
        var unbounded = Math.Sqrt(Math.Pow(engine.Camera.CenterX - before.CenterX, 2)
                                + Math.Pow(engine.Camera.CenterY - before.CenterY, 2));
        Assert.True(unbounded > 100_000, $"expected a wild jump to measure against, got {unbounded:F0} units");

        engine.Camera.CenterX = before.CenterX;
        engine.Camera.CenterY = before.CenterY;
        engine.MaxDragLeverage = 64;
        Assert.False(engine.Drag((640, y), (640, y + 10)), "the drag should have been refused");
        Assert.Equal(before.CenterX, engine.Camera.CenterX);
        Assert.Equal(before.CenterY, engine.Camera.CenterY);
    }

    /// <summary>
    /// And leaves every tilt the library allowed before exactly as it was. The bound is 64 times
    /// what a drag asked for; the worst any row reaches at 60 degrees is 24.
    /// </summary>
    [Theory]
    [InlineData(0.0)] [InlineData(30.0)] [InlineData(45.0)] [InlineData(60.0)]
    public void TheBoundChangesNothingAtTheTiltsTheLibraryAlreadyAllowed(double pitch)
    {
        for (var y = 20; y < 700; y += 20)
        {
            using var free = Tilted(pitch);
            using var bounded = Tilted(pitch);
            free.MaxDragLeverage = 0;
            bounded.MaxDragLeverage = 64;

            var movedFree = free.Drag((640, y), (700, y + 40));
            var movedBounded = bounded.Drag((640, y), (700, y + 40));

            Assert.Equal(movedFree, movedBounded);
            Assert.Equal(free.Camera.CenterX, bounded.Camera.CenterX, 6);
            Assert.Equal(free.Camera.CenterY, bounded.Camera.CenterY, 6);
        }
    }

    /// <summary>A drag well inside the ground still moves the map, tilted right over.</summary>
    [Fact]
    public void ADragInTheMiddleOfTheGroundStillWorksAtFullTilt()
    {
        using var engine = Tilted(85);
        var before = engine.Camera.CenterY;
        Assert.True(engine.Drag((640, 600), (640, 640)), "a drag in the near ground should work");
        Assert.NotEqual(before, engine.Camera.CenterY);
    }
}
}
