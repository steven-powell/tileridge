using Xunit;
using TileRidge.Gl;

namespace TileRidge.Core.Tests;

/// <summary>
/// The switch itself: what a request is turned into, and whether asking changes anything.
///
/// Separate from the render checks on purpose. Those prove the features do something on a real
/// card; these prove the request is interpreted the same way whether or not a card is present,
/// which is what a host binding a slider to <see cref="GpuOptions"/> depends on.
/// </summary>
public class GpuOptionTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]      // one sample per pixel is no multisampling
    [InlineData(-4, 0)]
    [InlineData(2, 2)]
    [InlineData(4, 4)]
    [InlineData(8, 8)]
    [InlineData(16, 16)]
    [InlineData(3, 4)]      // snapped to the nearest power of two
    [InlineData(5, 4)]
    [InlineData(7, 8)]
    [InlineData(64, 16)]    // capped: beyond this the renderbuffers cost more than they are worth
    public void A_sample_count_becomes_something_gl_will_accept(int asked, int expected)
    {
        var gpu = new GpuOptions { Multisampling = asked };
        Assert.Equal(expected, gpu.Multisampling);
    }

    [Theory]
    [InlineData(0.5f, 1f)]
    [InlineData(1f, 1f)]
    [InlineData(8f, 8f)]
    [InlineData(16f, 16f)]
    [InlineData(64f, 16f)]
    public void Anisotropy_stays_within_what_any_context_could_allow(float asked, float expected)
    {
        var gpu = new GpuOptions { Anisotropy = asked };
        Assert.Equal(expected, gpu.Anisotropy);
    }

    [Fact]
    public void Changing_a_switch_asks_for_a_frame()
    {
        // Without this the switches look dead on a still view: every host draws on demand, so
        // nothing would redraw until the camera happened to move.
        var changes = 0;
        var gpu = new GpuOptions();
        typeof(GpuOptions).GetProperty("Changed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(gpu, (Action)(() => changes++));

        gpu.Multisampling = 4;
        Assert.Equal(1, changes);
        gpu.Anisotropy = 16f;
        Assert.Equal(2, changes);
        gpu.GpuTiming = true;
        Assert.Equal(3, changes);
        gpu.SizeCachesFromVideoMemory = true;
        Assert.Equal(4, changes);
    }

    [Fact]
    public void Setting_a_switch_to_what_it_already_is_asks_for_nothing()
    {
        // A host that rebinds a slider every frame would otherwise request a frame every frame,
        // which is exactly the kind of loop that keeps an on-demand renderer permanently awake.
        var changes = 0;
        var gpu = new GpuOptions { Multisampling = 4, Anisotropy = 8f };
        typeof(GpuOptions).GetProperty("Changed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(gpu, (Action)(() => changes++));

        gpu.Multisampling = 4;
        gpu.Multisampling = 5;      // snaps to 4, which it already is
        gpu.Anisotropy = 8f;
        gpu.GpuTiming = false;
        gpu.SizeCachesFromVideoMemory = false;
        Assert.Equal(0, changes);
    }

    [Fact]
    public void A_feature_given_less_than_was_asked_for_reports_the_shortfall()
    {
        var capped = new GpuFeatureStatus("msaa", "16x", "8x", "capped to the context maximum of 8");
        Assert.True(capped.IsOn);
        Assert.True(capped.Disappointed);
        Assert.Contains("asked 16x, got 8x", capped.ToString());
        Assert.Contains("maximum of 8", capped.ToString());
    }

    [Fact]
    public void A_feature_given_what_was_asked_for_reports_only_that()
    {
        var fine = new GpuFeatureStatus("msaa", "4x", "4x", "");
        Assert.False(fine.Disappointed);
        Assert.Equal("msaa: 4x", fine.ToString());
    }

    [Fact]
    public void A_report_lists_only_what_is_on_and_names_what_failed()
    {
        var report = new GpuFeatureReport(new[]
        {
            new GpuFeatureStatus("anisotropy", "16x", "16x", ""),
            new GpuFeatureStatus("msaa", "off", "off", ""),
            new GpuFeatureStatus("gpu timing", "on", "off", "no timer query here"),
        });
        Assert.Equal("anisotropy: 16x", report.Summary);
        var failed = report.Unavailable.Single();
        Assert.Equal("gpu timing", failed.Name);
        Assert.Equal("no timer query here", failed.Reason);
    }

    [Fact]
    public void With_nothing_on_a_report_says_none_rather_than_nothing()
    {
        var report = new GpuFeatureReport(new[] { new GpuFeatureStatus("msaa", "off", "off", "") });
        Assert.Equal("none", report.Summary);
    }

    [Fact]
    public void Multisampling_needs_a_sample_count_the_context_will_accept()
    {
        Assert.False(Caps(maxSamples: 0).SupportsMultisampling);
        Assert.False(Caps(maxSamples: 1).SupportsMultisampling);
        Assert.True(Caps(maxSamples: 4).SupportsMultisampling);
    }

    [Theory]
    // Desktop GL has the timer query in core from 3.3; GLES and WebGL need an extension, and the
    // two spell it differently. Getting this wrong means claiming a measurement nothing produced.
    [InlineData(false, 3, 3, new string[0], true)]
    [InlineData(false, 4, 6, new string[0], true)]
    [InlineData(false, 3, 2, new string[0], false)]
    [InlineData(false, 3, 2, new[] { "GL_ARB_timer_query" }, true)]
    [InlineData(true, 3, 0, new string[0], false)]
    [InlineData(true, 3, 0, new[] { "GL_EXT_disjoint_timer_query" }, true)]
    [InlineData(true, 3, 0, new[] { "EXT_disjoint_timer_query_webgl2" }, true)]
    public void A_timer_query_is_claimed_only_where_one_exists(
        bool isGles, int major, int minor, string[] extensions, bool expected)
    {
        var caps = Caps(isGles: isGles, major: major, minor: minor, extensions: extensions);
        Assert.Equal(expected, caps.SupportsTimerQuery);
    }

    [Fact]
    public void Free_video_memory_is_claimed_only_where_the_driver_reports_it()
    {
        Assert.False(Caps().SupportsGpuMemoryInfo);
        Assert.True(Caps(extensions: new[] { "GL_NVX_gpu_memory_info" }).SupportsGpuMemoryInfo);
    }


    // ---- choosing the settings for a device -------------------------------
    //
    // The policy, exercised against made-up devices, because the interesting cases are the ones
    // this machine is not: a software rasteriser, a card with no anisotropy, a context that
    // cannot trace. Each of these would otherwise only be found on hardware nobody here has.

    [Theory]
    [InlineData(GpuClass.Software, 8, 0)]      // accepts 8x and would take a second over it
    [InlineData(GpuClass.Discrete, 8, 4)]      // 4 is enough; 8 costs twice the memory for little
    [InlineData(GpuClass.Discrete, 2, 2)]      // never more than the device allows
    [InlineData(GpuClass.Integrated, 8, 2)]    // sharing the processor's memory bandwidth
    [InlineData(GpuClass.Unknown, 8, 2)]       // unrecognised: treated as the cautious case
    [InlineData(GpuClass.Discrete, 0, 0)]      // no multisampling to be had at all
    public void Multisampling_is_chosen_for_the_kind_of_device(GpuClass kind, int maxSamples, int expected)
    {
        var gpu = new GpuOptions();
        gpu.ApplyRecommended(Caps(maxSamples: maxSamples, deviceClass: kind));
        Assert.Equal(expected, gpu.Multisampling);
    }

    [Fact]
    public void Anisotropy_is_taken_to_the_limit_where_there_is_one()
    {
        var gpu = new GpuOptions();
        gpu.ApplyRecommended(Caps(maxAnisotropy: 16f));
        Assert.Equal(16f, gpu.Anisotropy);

        // A context that offers none reports a maximum of 1, and asking for 1 is asking for off.
        var none = new GpuOptions();
        none.ApplyRecommended(Caps(maxAnisotropy: 1f));
        Assert.Equal(1f, none.Anisotropy);

        // And a software rasteriser will accept 16x, then fetch sixteen samples a pixel on the
        // processor. It reports the same limit as a card and must not be given the same work.
        var software = new GpuOptions();
        software.ApplyRecommended(Caps(maxAnisotropy: 16f, deviceClass: GpuClass.Software));
        Assert.Equal(1f, software.Anisotropy);
    }

    [Fact]
    public void Ray_traced_shadows_are_a_choice_rather_than_a_default()
    {
        var tracing = Caps(rayQuery: true);

        var balanced = new GpuOptions();
        balanced.ApplyRecommended(tracing, GpuPreset.Balanced);
        Assert.Equal(0f, balanced.RayTracedShadows);

        var quality = new GpuOptions();
        quality.ApplyRecommended(tracing, GpuPreset.Quality);
        Assert.True(quality.RayTracedShadows > 0);

        // And quality on a device that cannot trace asks for nothing, rather than asking and
        // being refused: every other setting it chooses is one the device can actually give.
        var cannot = new GpuOptions();
        cannot.ApplyRecommended(Caps(rayQuery: false), GpuPreset.Quality);
        Assert.Equal(0f, cannot.RayTracedShadows);
    }

    [Fact]
    public void Gpu_timing_is_never_turned_on_for_you()
    {
        // It is a diagnostic, and it holds a frame back to read the query.
        foreach (var preset in new[] { GpuPreset.Balanced, GpuPreset.Quality })
        {
            var gpu = new GpuOptions { GpuTiming = true };
            gpu.ApplyRecommended(Caps(), preset);
            Assert.False(gpu.GpuTiming);
        }
    }

    [Fact]
    public void Facades_and_vram_sized_caches_follow_what_the_backend_offers()
    {
        var plain = new GpuOptions();
        plain.ApplyRecommended(Caps());
        Assert.Equal(0f, plain.BuildingFacades);
        Assert.False(plain.SizeCachesFromVideoMemory);

        var rich = new GpuOptions();
        rich.ApplyRecommended(Caps(facades: true, extensions: new[] { "GL_NVX_gpu_memory_info" }));
        Assert.Equal(1f, rich.BuildingFacades);
        Assert.True(rich.SizeCachesFromVideoMemory);

        // Every window in a facade is drawn by the processor on a software rasteriser, so a
        // backend offering them is not a reason to ask for them there.
        var software = new GpuOptions();
        software.ApplyRecommended(Caps(facades: true, deviceClass: GpuClass.Software));
        Assert.Equal(0f, software.BuildingFacades);
    }

    [Fact]
    public void Nothing_at_all_happens_for_the_off_preset()
    {
        var gpu = new GpuOptions { Multisampling = 8, Anisotropy = 2f, GpuTiming = true };
        var version = gpu.Version;
        Assert.Equal(GpuPreset.Off, gpu.ApplyRecommended(Caps(maxSamples: 8), GpuPreset.Off));
        Assert.Equal(8, gpu.Multisampling);
        Assert.Equal(2f, gpu.Anisotropy);
        Assert.True(gpu.GpuTiming);
        Assert.Equal(version, gpu.Version);
    }

    [Fact]
    public void A_preset_asks_for_one_frame_however_many_settings_it_moves()
    {
        // Every host turns this into a request to draw, and six requests draw the same frame.
        var gpu = new GpuOptions();
        var asked = 0;
        typeof(GpuOptions).GetProperty("Changed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(gpu, new Action(() => asked++));
        gpu.ApplyRecommended(Caps(maxSamples: 8, deviceClass: GpuClass.Discrete, facades: true));
        Assert.Equal(1, asked);
        Assert.True(gpu.Version > 1, "several settings should have moved");

        // And a preset that changes nothing asks for nothing.
        asked = 0;
        gpu.ApplyRecommended(Caps(maxSamples: 8, deviceClass: GpuClass.Discrete, facades: true));
        Assert.Equal(0, asked);
    }

    [Fact]
    public void What_is_set_after_a_preset_stands()
    {
        // The documented rule, and the one a host depends on: the preset runs once when the
        // context arrives, and the application's own choices go on top.
        var gpu = new GpuOptions();
        gpu.ApplyRecommended(Caps(maxSamples: 8, deviceClass: GpuClass.Discrete));
        Assert.Equal(4, gpu.Multisampling);
        gpu.Multisampling = 8;
        Assert.Equal(8, gpu.Multisampling);
    }

    [Fact]
    public void Arming_the_preset_asks_for_a_frame()
    {
        // The preset is applied in a frame, and every host draws on demand. Without this it
        // would sit there doing nothing on a still view until the map was moved — and nothing
        // else catches it, because every harness calls RenderFrame on its own schedule.
        var engine = new TileRidgeEngine();
        var asked = 0;
        engine.InvalidateRequested += () => asked++;

        engine.AutoConfigureGpu = GpuPreset.Balanced;
        Assert.True(asked > 0, "setting the preset should ask for a frame");

        // And setting it to what it already is asks for nothing.
        var before = asked;
        engine.AutoConfigureGpu = GpuPreset.Balanced;
        Assert.Equal(before, asked);
    }

    [Theory]
    [InlineData("llvmpipe (LLVM 15.0.7, 256 bits)", GpuClass.Software)]
    [InlineData("Google SwiftShader", GpuClass.Software)]
    [InlineData("Microsoft Basic Render Driver", GpuClass.Software)]
    [InlineData("NVIDIA GeForce RTX 2070/PCIe/SSE2", GpuClass.Discrete)]
    [InlineData("ANGLE (NVIDIA, NVIDIA GeForce RTX 2070 Direct3D11 vs_5_0 ps_5_0, D3D11)", GpuClass.Discrete)]
    [InlineData("AMD Radeon RX 6800 XT", GpuClass.Discrete)]
    [InlineData("Intel(R) UHD Graphics 630", GpuClass.Integrated)]
    [InlineData("Apple M2", GpuClass.Integrated)]
    [InlineData("WebKit WebGL", GpuClass.Unknown)]   // what a browser says when it masks the card
    [InlineData("", GpuClass.Unknown)]
    public void A_renderer_string_is_read_for_what_kind_of_device_it_names(string renderer, GpuClass expected)
    {
        Assert.Equal(expected, GlCapabilities.ClassifyRenderer(renderer));
    }

    private static GlCapabilities Caps(
        bool isGles = false, int major = 3, int minor = 3, int maxSamples = 0,
        float maxAnisotropy = 16f, string[]? extensions = null,
        GpuClass deviceClass = GpuClass.Unknown, bool rayQuery = false, bool facades = false) =>
        new("test", "test", "test", "test", isGles, major, minor, 4096, maxAnisotropy)
        {
            MaxSamples = maxSamples,
            Extensions = new HashSet<string>(extensions ?? Array.Empty<string>(), StringComparer.Ordinal),
            DeviceClass = deviceClass,
            SupportsRayQuery = rayQuery,
            SupportsBuildingFacades = facades,
        };
}
