using Xunit;
using MapGl.Gl;

namespace MapGl.Core.Tests;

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

    private static GlCapabilities Caps(
        bool isGles = false, int major = 3, int minor = 3, int maxSamples = 0,
        float maxAnisotropy = 16f, string[]? extensions = null) =>
        new("test", "test", "test", "test", isGles, major, minor, 4096, maxAnisotropy)
        {
            MaxSamples = maxSamples,
            Extensions = new HashSet<string>(extensions ?? Array.Empty<string>(), StringComparer.Ordinal),
        };
}
