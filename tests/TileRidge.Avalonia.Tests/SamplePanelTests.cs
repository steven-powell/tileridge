using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using TileRidge.Geo;
using TileRidge.Samples;
using TileRidge.Scene;
using Avalonia.Threading;
using TileRidge;
using TileRidge.Avalonia;
using TileRidge.Gl;
using Xunit;

namespace TileRidge.Avalonia.Tests;

/// <summary>
/// The demos' own control panel, built headlessly.
///
/// The panel is the part of this project a person actually touches, and it had no test at all:
/// it grew to sixteen headings in one flat column with nothing explaining any of them, and
/// nothing would have failed if a control lost its label or a group lost its contents.
/// </summary>
public class SamplePanelTests
{
    private static (Control Root, TileRidgeControl Map) Build()
    {
        var map = new TileRidgeControl { Width = 800, Height = 600 };
        var panel = new MapSamplePanel(map);
        // No startup preset: Medium ticks World buildings, which goes to OpenFreeMap for its
        // tile URL. A headless test should not make a network call, and should certainly not
        // fail when one does. The tests that are about presets apply one themselves.
        panel.ApplyStartupPreset = false;
        var root = panel.Build();
        // The drawing controls hang off a flyout, which has no tree until it is opened, so they
        // are mounted beside the panel to be walked. Everything else is in the one column now:
        // there is no settings window any more.
        var both = new StackPanel { Children = { root, panel.DrawPalette! } };
        var window = new Window { Width = 900, Height = 700, Content = both };
        window.Show();
        return (both, map);
    }

    private static IEnumerable<Control> Walk(ILogical node)
    {
        foreach (var child in node.LogicalChildren)
        {
            if (child is Control c) yield return c;
            foreach (var deeper in Walk(child)) yield return deeper;
        }
    }

    /// <summary>Things a person clicks, types in or drags.</summary>
    private static bool IsInteractive(Control c) =>
        !IsPartOfATemplate(c) && c is CheckBox or Slider or ComboBox or TextBox or ListBox or Button;

    /// <summary>
    /// A control a template made — a combo box's own drop-down button, for one — is not
    /// something this panel wrote and cannot be given a tooltip here.
    /// </summary>
    private static bool IsPartOfATemplate(Control c) =>
        c.FindLogicalAncestorOfType<ComboBox>() is not null
        || c.FindLogicalAncestorOfType<Slider>() is not null
        || c.FindLogicalAncestorOfType<ScrollBar>() is not null;

    [AvaloniaFact]
    public void Every_control_a_person_can_touch_says_what_it_does()
    {
        var (root, _) = Build();
        var missing = Walk(root)
            .Where(IsInteractive)
            .Where(c => ToolTip.GetTip(c) is null)
            .Select(Describe)
            .ToList();

        Assert.True(missing.Count == 0,
            "these have no tooltip:\n  " + string.Join("\n  ", missing));

        static string Describe(Control c) =>
            $"{c.GetType().Name} \"{(c as ContentControl)?.Content ?? (c as TextBox)?.PlaceholderText ?? "?"}\"";
    }

    [AvaloniaFact]
    public void The_controls_are_grouped_rather_than_being_one_long_column()
    {
        var (root, _) = Build();
        var groups = Walk(root).OfType<PanelGroup>().ToList();
        Assert.InRange(groups.Count, 6, 16);
        Assert.All(groups, g => Assert.False(string.IsNullOrWhiteSpace(g.Title)));
        Assert.All(groups, g => Assert.NotNull(ToolTip.GetTip(g)));
    }

    /// <summary>
    /// The panel is longer than any window now that nothing collapses, so the column it sits in
    /// has to scroll. Without this the groups at the bottom -- the card, the credits -- are
    /// simply unreachable on a laptop screen, which is how the collapsing version came about.
    /// </summary>
    [AvaloniaFact]
    public void The_panel_scrolls_because_every_group_is_open()
    {
        var (root, _) = Build();
        var scroller = Walk(root).OfType<ScrollViewer>().First();
        Assert.Equal(ScrollBarVisibility.Auto, scroller.VerticalScrollBarVisibility);

        // And the column really is taller than a window, or the scroll bar is decoration.
        // Measured against an unbounded height: measuring the ScrollViewer instead returns its
        // own constraint back, which is 600 whatever is inside it.
        var column = (Control)scroller.Content!;
        column.Measure(new global::Avalonia.Size(400, double.PositiveInfinity));
        Assert.True(column.DesiredSize.Height > 700,
            $"the column is only {column.DesiredSize.Height:F0} tall, so nothing would ever "
            + "scroll and this test could not fail");
    }

    /// <summary>
    /// Picking a preset must not immediately read as the person having touched one of the
    /// switches it sets, or the box drops to Custom the moment it is used and the label is a
    /// lie. The guard inside the panel is what stops that; this is what notices if it goes.
    /// </summary>
    [AvaloniaFact]
    public void A_preset_stays_selected_after_it_has_been_applied()
    {
        var (root, _) = Build();
        var presets = Walk(root).OfType<ComboBox>()
            .First(b => b.Items.Count == 4 && (b.Items[0] as string) == "Low");

        foreach (var level in new[] { 2, 0, 1 })
        {
            presets.SelectedIndex = level;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(level, presets.SelectedIndex);
        }
    }

    [AvaloniaFact]
    public void Touching_a_switch_a_preset_owns_drops_it_to_Custom()
    {
        var (root, _) = Build();
        var presets = Walk(root).OfType<ComboBox>()
            .First(b => b.Items.Count == 4 && (b.Items[0] as string) == "Low");
        presets.SelectedIndex = 1;
        Dispatcher.UIThread.RunJobs();

        var owned = Walk(root).OfType<CheckBox>()
            .First(c => (c.Content as string) == "World buildings");
        owned.IsChecked = owned.IsChecked != true;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(3, presets.SelectedIndex);
        Assert.Equal("Custom", presets.Items[3] as string);
    }

    /// <summary>
    /// The sun is not a quality setting. A preset that reset the time of day would throw away
    /// what the person had just set up to look at, so nothing it owns touches the clock.
    /// </summary>
    [AvaloniaFact]
    public void The_sun_is_not_owned_by_the_presets()
    {
        var (root, _) = Build();
        var presets = Walk(root).OfType<ComboBox>()
            .First(b => b.Items.Count == 4 && (b.Items[0] as string) == "Low");
        var sun = Walk(root).OfType<CheckBox>()
            .First(c => (c.Content as string) == "Follow the real sun");

        sun.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        presets.SelectedIndex = 0;              // Low: everything else off
        Dispatcher.UIThread.RunJobs();

        Assert.True(sun.IsChecked, "Low turned the sun off, and no preset should touch it");
        Assert.Equal(0, presets.SelectedIndex);
    }

    /// <summary>
    /// And the other way round, which is the case that actually went wrong: High owns the city
    /// lights, and the city lights turn the sun on by themselves, because lights drawn where the
    /// sun has set would never appear with a fixed light. That is the right thing when a person
    /// ticks the box and the wrong thing when a preset does it, so the side effect stands down
    /// while a preset is being applied.
    /// </summary>
    [AvaloniaFact]
    public void High_does_not_turn_the_sun_on_through_the_city_lights()
    {
        var (root, _) = Build();
        var presets = Walk(root).OfType<ComboBox>()
            .First(b => b.Items.Count == 4 && (b.Items[0] as string) == "Low");
        var sun = Walk(root).OfType<CheckBox>()
            .First(c => (c.Content as string) == "Follow the real sun");
        var lights = Walk(root).OfType<CheckBox>()
            .First(c => (c.Content as string) == "City lights at night");

        sun.IsChecked = false;
        Dispatcher.UIThread.RunJobs();

        presets.SelectedIndex = 2;              // High, which turns the city lights on
        Dispatcher.UIThread.RunJobs();

        Assert.True(lights.IsChecked, "High should turn the city lights on");
        Assert.False(sun.IsChecked, "and it must not reach the sun on its way past");
        Assert.Equal(2, presets.SelectedIndex);
    }

    /// <summary>
    /// What High actually does to the engine, rather than to the tick boxes.
    ///
    /// Every other preset test here asserts that a box is ticked, which says nothing about
    /// whether the renderer was told. These are the settings that take effect synchronously;
    /// the three that go through an awaited tile source -- buildings, roads and water -- are
    /// checked at the switch, because a headless test has no network.
    /// </summary>
    [AvaloniaFact]
    public void High_reaches_the_engine_and_Low_puts_it_back()
    {
        var (root, map) = Build();
        var presets = Walk(root).OfType<ComboBox>()
            .First(b => b.Items.Count == 4 && (b.Items[0] as string) == "Low");
        var engine = map.Engine;

        presets.SelectedIndex = 2;              // High
        Dispatcher.UIThread.RunJobs();

        Assert.True(engine.Globe.Enabled, "High should curve the ground when zoomed out");
        Assert.True(engine.Sky.Enabled, "High should draw the atmosphere");
        Assert.True(engine.Trees.Enabled, "High should plant trees");
        Assert.True(engine.Roofs.Enabled, "High should pitch the roofs");
        Assert.True(engine.BuildingColours.Enabled, "High should colour buildings by use");
        Assert.True(engine.HasNightLights, "High should light the cities on the night side");
        Assert.Equal(4, engine.Gpu.Multisampling);
        Assert.Equal(8f, engine.Gpu.Anisotropy, 3);
        Assert.Equal(1f, engine.Gpu.BuildingFacades, 3);
        Assert.Equal(1f, engine.Gpu.Reflections, 3);

        presets.SelectedIndex = 0;              // Low
        Dispatcher.UIThread.RunJobs();

        Assert.False(engine.Globe.Enabled, "Low should leave the ground flat");
        Assert.False(engine.Sky.Enabled);
        Assert.False(engine.Trees.Enabled);
        Assert.False(engine.Roofs.Enabled);
        Assert.False(engine.BuildingColours.Enabled);
        Assert.False(engine.HasNightLights);
        Assert.Equal(0, engine.Gpu.Multisampling);
        Assert.Equal(1f, engine.Gpu.Anisotropy, 3);
        Assert.Equal(0f, engine.Gpu.BuildingFacades, 3);
        Assert.Equal(0f, engine.Gpu.Reflections, 3);
    }

    /// <summary>
    /// A preset is a quality choice and must leave the camera where it is.
    ///
    /// The sky switch tilts the view up to 72 degrees when it is ticked, which is the right
    /// courtesy for a person clicking it and quite wrong for a preset: the panel applies one as
    /// it is built, so it would have thrown away the pitch a launcher asked for with --start
    /// before the first frame was drawn.
    /// </summary>
    [AvaloniaFact]
    public void A_preset_leaves_the_camera_alone()
    {
        var (root, map) = Build();
        var presets = Walk(root).OfType<ComboBox>()
            .First(b => b.Items.Count == 4 && (b.Items[0] as string) == "Low");

        map.Engine.SetPitch(41);
        var before = (map.Camera.CenterX, map.Camera.CenterY, map.Camera.Resolution, map.Camera.Pitch);

        foreach (var level in new[] { 2, 0, 1 })
        {
            presets.SelectedIndex = level;
            Dispatcher.UIThread.RunJobs();
        }

        Assert.Equal(before.Pitch, map.Camera.Pitch, 3);
        Assert.Equal(before.CenterX, map.Camera.CenterX, 3);
        Assert.Equal(before.CenterY, map.Camera.CenterY, 3);
        Assert.Equal(before.Resolution, map.Camera.Resolution, 3);
    }

    [AvaloniaFact]
    public void Every_group_has_something_in_it()
    {
        var (root, _) = Build();
        foreach (var group in Walk(root).OfType<PanelGroup>())
            Assert.True(group.Body.Children.Count > 0, $"the \"{group.Title}\" group is empty");
    }

    [InlineData("Rotate the view", "View")]
    [InlineData("3D ground", "Terrain & basemap")]
    [InlineData("Roads and labels", "Terrain & basemap")]
    [InlineData("Traffic and people", "Buildings & city")]
    [InlineData("World buildings", "Buildings & city")]
    [InlineData("Traffic on streamed roads", "Buildings & city")]
    [InlineData("Markers", "Markers & vector layers")]
    [InlineData("Follow the real sun", "Sun & time")]
    [InlineData("Hillshade", "Terrain & basemap")]
    [InlineData("Measure GPU time", "GPU settings")]
    [AvaloniaTheory]
    public void A_control_is_in_the_group_it_belongs_to(string content, string group)
    {
        // Grouping was done by renaming headings in the order the panel's method happens to
        // build things, which is not the order they should be read in. Spin landed under
        // Basemap, and the overlay and the detach button under Light, and nothing noticed:
        // every group had a name and something in it. This is what notices.
        var (root, _) = Build();
        var control = Walk(root).FirstOrDefault(c => (c as ContentControl)?.Content as string == content);
        Assert.True(control is not null, $"no control labelled \"{content}\"");
        var holder = control!.FindLogicalAncestorOfType<PanelGroup>();
        Assert.True(holder is not null, $"\"{content}\" is not in any group");
        Assert.Equal(group, holder!.Title);
    }

    [AvaloniaFact]
    public void The_panel_can_be_hidden_and_brought_back()
    {
        var (root, map) = Build();
        var scroller = Walk(root).OfType<ScrollViewer>().First();
        var showButton = Walk(root).OfType<Button>()
            .First(b => (b.Content as string)?.Contains("Controls") == true);
        var hideButton = Walk(root).OfType<Button>()
            .First(b => (b.Content as string)?.Contains("Hide") == true);

        Assert.True(scroller.IsVisible);
        Assert.False(showButton.IsVisible);

        hideButton.Command?.Execute(null);
        RaiseClick(hideButton);
        Assert.False(scroller.IsVisible);
        Assert.True(showButton.IsVisible);
        // Hiding the panel must not leave focus on a button that is no longer on screen: a
        // hidden control holding focus swallows Tab and the space bar with nothing to show for
        // it, so the map takes it back.
        Assert.True(map.IsFocused || map.IsKeyboardFocusWithin);

        RaiseClick(showButton);
        Assert.True(scroller.IsVisible);
        Assert.False(showButton.IsVisible);
    }

    private static void RaiseClick(Button b) =>
        b.RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public void Recording_the_view_writes_a_leg_the_renderer_can_fly()
    {
        // Composing a flight by typing coordinates is the slow way round: the window already has
        // a camera pointed at something, and the thing that is hard to write down is exactly what
        // it knows. What this checks is that the button records what the camera is actually
        // doing, rather than a default or a stale value.
        var (root, map) = Build();
        map.Engine.Camera.Width = 800;
        map.Engine.Camera.Height = 600;
        map.Engine.Camera.CenterX = 1_234_567;
        map.Engine.Camera.CenterY = 6_300_000;
        map.Engine.Camera.Bearing = 213.4;
        map.Engine.Camera.Pitch = 57.5;
        map.Engine.Camera.Resolution = 2.4;

        var record = Walk(root).OfType<Button>()
            .First(b => (b.Content as string)?.Contains("Record") == true);
        RaiseClick(record);

        var leg = Assert.Single(map.Engine.Shapes.Shapes);
        Assert.Equal(ShapeKind.Point, leg.Kind);
        Assert.Equal(1_234_567, leg.Points[0].X, 3);
        Assert.NotNull(leg.Properties);
        Assert.Equal(213.4, Convert.ToDouble(leg.Properties![TourRecorder.BearingKey]), 1);
        Assert.Equal(57.5, Convert.ToDouble(leg.Properties[TourRecorder.PitchKey]), 1);

        // A second click records a second leg rather than replacing the first.
        RaiseClick(record);
        Assert.Equal(2, map.Engine.Shapes.Shapes.Count);
        Assert.NotEqual(map.Engine.Shapes.Shapes[0].Id, map.Engine.Shapes.Shapes[1].Id);
    }

    [AvaloniaFact]
    public void Nothing_is_listed_until_something_is_typed()
    {
        // The standing list of landmarks was a third of the panel showing places nobody had
        // asked for. The box stays; what appears under it while you type is a different thing
        // and is covered by TypingInTheSearchBoxTests.
        var (root, _) = Build();
        var list = Walk(root).OfType<ListBox>().First();
        Assert.False(list.IsVisible, "the results list is showing before anything was typed");
        Assert.Null(list.ItemsSource);

        // And still not a row of buttons, which is what the box replaced.
        Assert.DoesNotContain(Walk(root).OfType<Button>(),
            b => (b.Content as string) == "Moraine Lake");
    }

    [AvaloniaFact]
    public void A_landmark_keeps_the_zoom_it_was_chosen_for()
    {
        var (root, map) = Build();
        // Nothing is listed until something is typed, so type it.
        Walk(root).OfType<TextBox>().First(t => ToolTip.GetTip(t) is not null).Text = "Amsterdam";
        var list = Walk(root).OfType<ListBox>().First();
        var items = list.ItemsSource!.Cast<string>().ToList();
        var i = items.FindIndex(x => x.StartsWith("Amsterdam 3D", StringComparison.Ordinal));
        Assert.True(i >= 0, "typing \"Amsterdam\" did not offer the landmark: " + string.Join(", ", items));

        list.SelectedIndex = i;
        // The baked district is only worth looking at from close up; a town searched by name
        // gets 4 m/px, and sending a landmark there too would miss the point of listing it.
        Assert.True(map.Camera.Resolution < 2,
            $"went to {map.Camera.Resolution} m/px, not the landmark's own zoom");
    }

    [AvaloniaFact]
    public void Searching_for_a_place_lists_it()
    {
        var (root, _) = Build();
        var box = Walk(root).OfType<TextBox>()
            .First(t => t.PlaceholderText?.StartsWith("Search") == true);
        var list = Walk(root).OfType<ListBox>().First();

        box.Text = "whitehorse";
        Assert.True(list.IsVisible, "the results list stayed hidden");
        var items = list.ItemsSource!.Cast<string>().ToList();
        Assert.Contains(items, s => s.StartsWith("Whitehorse"));
    }

    [AvaloniaFact]
    public void Under_two_letters_nothing_is_listed()
    {
        // Scanning thirty thousand places for one letter gives a list of nothing useful, and
        // the standing list of landmarks it used to fall back to has gone: the box shows
        // nothing until it has something to go on.
        var (root, _) = Build();
        var box = Walk(root).OfType<TextBox>()
            .First(t => t.PlaceholderText?.StartsWith("Search") == true);
        var list = Walk(root).OfType<ListBox>().First();

        box.Text = "w";
        Assert.False(list.IsVisible, "one letter put something in the list");

        box.Text = "wh";
        var hits = list.ItemsSource!.Cast<string>().ToList();
        Assert.NotEmpty(hits);
        Assert.True(list.IsVisible);
        Assert.All(hits, s => Assert.StartsWith("Wh", s, StringComparison.OrdinalIgnoreCase));

        // And clearing it puts the list away again.
        box.Text = "";
        Assert.False(list.IsVisible, "clearing the box left the list showing");
    }
    /// <summary>
    /// The vector-layer switch actually gives the engine a source, and takes it away again.
    ///
    /// Four heads offer this and three of them share this panel; a checkbox that toggles its own
    /// tick and nothing else would look exactly the same on screen.
    /// </summary>
    [AvaloniaFact]
    public void Turning_on_Mapsui_vector_layers_gives_the_engine_a_source()
    {
        var (root, map) = Build();
        var box = Walk(root).OfType<CheckBox>()
                            .Single(c => c.Content is string t && t.Contains("vector", StringComparison.OrdinalIgnoreCase));

        Assert.False(map.Engine.HasVectorLayer);

        box.IsChecked = true;
        Assert.True(map.Engine.HasVectorLayer);

        box.IsChecked = false;
        Assert.False(map.Engine.HasVectorLayer);
    }

    [AvaloniaFact]
    public void The_settings_dropdown_arms_the_preset_on_the_control()
    {
        var (root, map) = Build();
        var box = Walk(root).OfType<ComboBox>()
                            .Single(c => c.Items.Count > 0 && c.Items[0] is string t && t.StartsWith("Settings:", StringComparison.Ordinal));

        Assert.Equal(GpuPreset.Off, map.AutoConfigureGpu);
        box.SelectedIndex = 1;
        Assert.Equal(GpuPreset.Balanced, map.AutoConfigureGpu);
        box.SelectedIndex = 2;
        Assert.Equal(GpuPreset.Quality, map.AutoConfigureGpu);
        box.SelectedIndex = 0;
        Assert.Equal(GpuPreset.Off, map.AutoConfigureGpu);
    }

    [AvaloniaFact]
    public void The_panel_shows_what_the_preset_chose_rather_than_its_own_old_numbers()
    {
        // The failure this guards is not a wrong label. ApplyGpu writes all four settings at
        // once, so a panel still holding its defaults would undo the preset the moment anyone
        // moved any one slider — the preset would look as if it had never run.
        var (root, map) = Build();
        var controls = Walk(root).ToList();
        var msaa = controls.OfType<ComboBox>()
                           .Single(c => c.Items.Count > 0 && c.Items[0] is string t && t.Contains("antialiasing", StringComparison.OrdinalIgnoreCase));
        var aniso = controls.OfType<Slider>().Single(sl => sl.Maximum == 16 && sl.Minimum == 1);

        // There is no GL context in a headless test, so the engine cannot run the preset itself.
        // Do what it does — write the settings, then raise the event the panel listens to.
        map.Engine.Gpu.ApplyRecommended(
            new GlCapabilities("t", "t", "t", "t", false, 3, 3, 4096, 16f)
            {
                MaxSamples = 8,
                DeviceClass = GpuClass.Discrete,
            });
        RaisePresetApplied(map.Engine);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(4, map.Engine.Gpu.Multisampling);
        Assert.Equal(2, msaa.SelectedIndex);          // "4x"
        Assert.Equal(16d, aniso.Value);

        // And the panel must not have sent its old values back on the way through.
        aniso.Value = 12;
        Assert.Equal(4, map.Engine.Gpu.Multisampling);
        Assert.Equal(12f, map.Engine.Gpu.Anisotropy);
    }

    private static void RaisePresetApplied(TileRidgeEngine engine) =>
        typeof(TileRidgeEngine)
            .GetField("GpuPresetApplied", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(engine)
            .As<Action<GpuPreset>>()?.Invoke(GpuPreset.Balanced);
}

file static class ReflectionHelp
{
    public static T? As<T>(this object? value) where T : class => value as T;
}
