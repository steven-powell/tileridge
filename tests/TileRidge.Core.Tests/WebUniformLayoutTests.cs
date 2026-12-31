using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TileRidge.Gl;
using Xunit;

namespace TileRidge.Core.Tests;

/// <summary>
/// The web head hands the frame uniforms to JavaScript as a flat array of floats and indexes
/// them there by number, written out by hand. Nothing connects those numbers to the structs, so
/// appending a field in C# can silently move one and leave the browser reading the wrong value —
/// a daylight level read from the wrong slot is zero, and the whole map goes dark.
///
/// Checked by putting in a value that appears nowhere else and finding which float it lands on,
/// rather than by counting fields, which is the thing that goes wrong in the first place.
/// </summary>
public class WebUniformLayoutTests
{
    private const float Marker = 1234.5f;

    private static int FloatIndexOf<T>(T value) where T : struct
    {
        var bytes = MemoryMarshal.AsBytes(new Span<T>(ref value));
        var floats = MemoryMarshal.Cast<byte, float>(bytes);
        for (var i = floats.Length - 1; i >= 0; i--) if (floats[i] == Marker) return i;
        return -1;
    }

    // These are the indices written into src/TileRidge.Web/wwwroot/tileridge-webgl.js. Changing a struct
    // without changing the JavaScript to match should stop here, not in a browser.
    [Fact]
    public void TheBrowserReadsDaylightFromTheSlotTheTileStructPutsItIn() =>
        Assert.Equal(24, FloatIndexOf(new TileFrameUniforms { Daylight = Marker }));

    [Fact]
    public void TheBrowserReadsDaylightFromTheSlotTheSceneStructPutsItIn() =>
        Assert.Equal(26, FloatIndexOf(new SceneFrameUniforms { Daylight = Marker }));

    /// <summary>
    /// The browser does not read this one — WebGL cannot trace a ray — but its place still has
    /// to be at the end, because everything before it is read by index and a field inserted
    /// anywhere else silently shifts the light direction and the fade into the wrong slots.
    /// </summary>
    [Fact]
    public void TheShadowFlagIsAppendedAfterEverythingTheBrowserReads() =>
        Assert.Equal(27, FloatIndexOf(new SceneFrameUniforms { ReceivesShadows = Marker }));

    [Fact]
    public void TheBrowserReadsStyleColouringFromTheSlotTheStructPutsItIn() =>
        Assert.Equal(28, FloatIndexOf(new SceneFrameUniforms { StyleColouring = Marker }));

    /// <summary>
    /// Whether the lamps on the map may brighten a pass, which the browser does read.
    ///
    /// Found by searching the bytes for a value nothing else holds, not by counting the fields
    /// above: counting is how the index in the JavaScript and the index in the struct come to
    /// disagree, and a wrong one here would read the sky's blue as a flag and switch the lamps
    /// off on half the passes.
    /// </summary>
    [Fact]
    public void TheBrowserReadsTheLampFlagFromTheSlotTheStructPutsItIn() =>
        Assert.Equal(36, FloatIndexOf(new SceneFrameUniforms { LitByLamps = Marker }));

    /// <summary>
    /// Nothing in this struct may be a reference.
    ///
    /// It goes to the card as raw bytes and is walked by index in JavaScript. The first attempt
    /// at the style palette put a float[] in here, which added a pointer, changed the size and
    /// shifted every uniform after the matrix — the daylight and shadow tests above caught it,
    /// and this says the rule rather than the symptom.
    /// </summary>
    [Fact]
    public void TheSceneUniformsAreNothingButFloats() =>
        Assert.Equal(42 * sizeof(float), Unsafe.SizeOf<SceneFrameUniforms>());

    /// <summary>
    /// A scene vertex is walked in JavaScript at a stride written out by hand, and every field
    /// after a wrongly placed one is read from the neighbouring vertex.
    /// </summary>
    [Fact]
    public void TheBrowserWalksSceneVerticesAtTheStrideTheMeshBuilderWrites() =>
        Assert.Equal(40, TileRidge.Scene.MeshBuilder.Stride * 4);

    /// <summary>
    /// The browser reads these by index, so each is found by the value it was given rather than
    /// by counting fields: a field inserted above one of these would move it silently, and a
    /// reflection drawn against a stale eye looks plausible and is wrong.
    /// </summary>
    [Fact]
    public void TheBrowserReadsTheEyeAndTheSkyFromTheSlotsTheStructPutsThemIn()
    {
        Assert.Equal(29, FloatIndexOf(new SceneFrameUniforms { EyeX = Marker }));
        Assert.Equal(30, FloatIndexOf(new SceneFrameUniforms { EyeY = Marker }));
        Assert.Equal(31, FloatIndexOf(new SceneFrameUniforms { EyeZ = Marker }));
        Assert.Equal(32, FloatIndexOf(new SceneFrameUniforms { Reflections = Marker }));
        Assert.Equal(33, FloatIndexOf(new SceneFrameUniforms { SkyR = Marker }));
        Assert.Equal(34, FloatIndexOf(new SceneFrameUniforms { SkyG = Marker }));
        Assert.Equal(35, FloatIndexOf(new SceneFrameUniforms { SkyB = Marker }));
    }

    [Fact]
    public void TheBrowserReadsTheVectorOpacityFromTheSlotTheStructPutsItIn() =>
        Assert.Equal(25, FloatIndexOf(new TileFrameUniforms { VectorOpacity = Marker }));

    [Fact]
    public void TheBrowserReadsTheGlobeFromTheSlotsTheStructPutsThemIn()
    {
        Assert.Equal(26, FloatIndexOf(new TileFrameUniforms { Globe = Marker }));
        Assert.Equal(27, FloatIndexOf(new TileFrameUniforms { GlobeRadius = Marker }));
        Assert.Equal(28, FloatIndexOf(new TileFrameUniforms { GlobeYr = Marker }));
        Assert.Equal(29, FloatIndexOf(new TileFrameUniforms { GlobeInvR = Marker }));
    }

    /// <summary>
    /// The sun that draws the terminator, and how brightly the cities burn behind it. Read by
    /// index in the browser like everything above: a slot out of step here would light the night
    /// side of the planet from whatever the neighbouring field happened to hold.
    /// </summary>
    [Fact]
    public void TheBrowserReadsTheGlobeSunFromTheSlotsTheStructPutsThemIn()
    {
        Assert.Equal(30, FloatIndexOf(new TileFrameUniforms { SunGeoX = Marker }));
        Assert.Equal(31, FloatIndexOf(new TileFrameUniforms { SunGeoY = Marker }));
        Assert.Equal(32, FloatIndexOf(new TileFrameUniforms { SunGeoZ = Marker }));
        Assert.Equal(33, FloatIndexOf(new TileFrameUniforms { NightOpacity = Marker }));
        Assert.Equal(34, FloatIndexOf(new TileFrameUniforms { PolarR = Marker }));
        Assert.Equal(35, FloatIndexOf(new TileFrameUniforms { PolarG = Marker }));
        Assert.Equal(36, FloatIndexOf(new TileFrameUniforms { PolarB = Marker }));
        Assert.Equal(37, FloatIndexOf(new TileFrameUniforms { DataOpacity = Marker }));
        Assert.Equal(38, FloatIndexOf(new TileFrameUniforms { DataLit = Marker }));
    }

    [Fact]
    public void TheStructsAreTheSizeTheBrowserExpects()
    {
        Assert.Equal(39 * 4, Unsafe.SizeOf<TileFrameUniforms>());
        Assert.Equal(42 * 4, Unsafe.SizeOf<SceneFrameUniforms>());
        Assert.Equal(16 * 4, Unsafe.SizeOf<SkyUniforms>());
    }

    /// <summary>
    /// The per-tile record is walked in JavaScript at a stride written out by hand, and every
    /// field after a wrongly placed one is read from the neighbouring tile's record.
    /// </summary>
    [Fact]
    public void TheBrowserWalksTheTileRecordsAtTheStrideTheStructHas() =>
        Assert.Equal(28 * 4, Unsafe.SizeOf<TileDrawRecord>());

    [Fact]
    public void TheBrowserReadsTheVectorTextureFromTheSlotTheRecordPutsItIn()
    {
        var record = new TileDrawRecord { VectorU0 = Marker };
        Assert.Equal(18, FloatIndexOf(record));
    }

    [Fact]
    public void TheBrowserReadsTheNightTextureFromTheSlotTheRecordPutsItIn() =>
        Assert.Equal(22, FloatIndexOf(new TileDrawRecord { NightU0 = Marker }));

    /// <summary>
    /// The data field's own slot. Its two frame uniforms were first written in front of the
    /// polar colour rather than after it, which moved that colour two floats along and would
    /// have painted the caps with whatever the browser found there.
    /// </summary>
    [Fact]
    public void TheBrowserReadsTheDataTextureFromTheSlotTheRecordPutsItIn() =>
        Assert.Equal(26, FloatIndexOf(new TileDrawRecord { DataU0 = Marker }));

    /// <summary>
    /// How far a reflection off glass is the real sky, which the browser reads. Found by its
    /// value, as above: if this moved and the JavaScript did not, every window in the city would
    /// reflect whatever the haze slot happened to hold.
    /// </summary>
    [Fact]
    public void TheBrowserReadsTheSkyStrengthFromTheSlotTheStructPutsItIn() =>
        Assert.Equal(37, FloatIndexOf(new SceneFrameUniforms { SkyStrength = Marker }));

    [Fact]
    public void TheBrowserReadsTheSkyHazeFromTheSlotTheStructPutsItIn() =>
        Assert.Equal(38, FloatIndexOf(new SceneFrameUniforms { SkyHaze = Marker }));

    [Fact]
    public void TheBrowserReadsTheSunFromTheSlotsTheStructPutsItIn()
    {
        Assert.Equal(39, FloatIndexOf(new SceneFrameUniforms { SunX = Marker }));
        Assert.Equal(40, FloatIndexOf(new SceneFrameUniforms { SunY = Marker }));
        Assert.Equal(41, FloatIndexOf(new SceneFrameUniforms { SunZ = Marker }));
    }

    /// <summary>
    /// The sky pass has its own struct, read in the browser by index just as the scene's is.
    /// </summary>
    [Fact]
    public void TheBrowserReadsTheSkyPassFromTheSlotsItsStructPutsThemIn()
    {
        Assert.Equal(0, FloatIndexOf(new SkyUniforms { ForwardX = Marker }));
        Assert.Equal(3, FloatIndexOf(new SkyUniforms { Daylight = Marker }));
        Assert.Equal(4, FloatIndexOf(new SkyUniforms { RightX = Marker }));
        Assert.Equal(7, FloatIndexOf(new SkyUniforms { Haze = Marker }));
        Assert.Equal(8, FloatIndexOf(new SkyUniforms { UpX = Marker }));
        Assert.Equal(11, FloatIndexOf(new SkyUniforms { SunDisc = Marker }));
        Assert.Equal(12, FloatIndexOf(new SkyUniforms { SunX = Marker }));
    }
}
