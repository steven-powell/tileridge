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
        var root = panel.Build();
        var window = new Window { Width = 900, Height = 700, Content = root };
        window.Show();
        return (root, map);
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
    /// A control a template made — a combo box's own drop-down button, an expander's chevron — is
    /// not something this panel wrote and cannot be given a tooltip here.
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
        var groups = Walk(root).OfType<Expander>().ToList();
        Assert.InRange(groups.Count, 6, 14);
        Assert.All(groups, g => Assert.False(string.IsNullOrWhiteSpace(g.Header as string)));
        Assert.All(groups, g => Assert.NotNull(ToolTip.GetTip(g)));

        // One group open at the start. All of them open is the flat column again.
        Assert.Equal(1, groups.Count(g => g.IsExpanded));
    }

    [AvaloniaFact]
    public void Every_group_has_something_in_it()
    {
        var (root, _) = Build();
        foreach (var group in Walk(root).OfType<Expander>())
        {
            var body = group.Content as Panel;
            Assert.True(body is { Children.Count: > 0 },
                $"the \"{group.Header}\" group is empty");
        }
    }

    [InlineData("Rotate the view", "View")]
    [InlineData("3D ground", "Terrain")]
    [InlineData("Roads and labels", "Basemap")]
    [InlineData("Traffic and people", "City")]
    [InlineData("World buildings", "City")]
    [InlineData("Traffic on streamed roads", "City")]
    [InlineData("Markers", "City")]
    [InlineData("Follow the real sun", "Light")]
    [InlineData("Hillshade", "Light")]
    [InlineData("Measure GPU time", "Graphics card")]
    [InlineData("Draw a path", "Draw")]
    [InlineData("Detach / re-attach", "Window")]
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
        var holder = control!.FindLogicalAncestorOfType<Expander>();
        Assert.True(holder is not null, $"\"{content}\" is not in any group");
        Assert.Equal(group, holder!.Header as string);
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
    public void The_landmarks_are_in_the_list_rather_than_a_row_of_buttons()
    {
        // The ask was for a box to type in, not a box plus the twelve buttons it replaced. None
        // of the landmarks is a settlement, so none is in GeoNames: they are merged into the
        // front of the list rather than dropped.
        var (root, _) = Build();
        var list = Walk(root).OfType<ListBox>().First();
        var items = list.ItemsSource!.Cast<string>().ToList();
        Assert.Contains("Rainier", items);
        Assert.Contains("Moraine Lake", items);
        Assert.Contains("Amsterdam 3D", items);

        Assert.DoesNotContain(Walk(root).OfType<Button>(),
            b => (b.Content as string) == "Moraine Lake");
    }

    [AvaloniaFact]
    public void A_landmark_keeps_the_zoom_it_was_chosen_for()
    {
        var (root, map) = Build();
        var list = Walk(root).OfType<ListBox>().First();
        var items = list.ItemsSource!.Cast<string>().ToList();
        var i = items.IndexOf("Amsterdam 3D");
        Assert.True(i >= 0);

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
    public void Under_two_letters_the_list_falls_back_to_the_landmarks()
    {
        // Scanning thirty thousand places for one letter gives a list of nothing useful. The box
        // shows the landmarks instead, which is also what it shows before anything is typed.
        var (root, _) = Build();
        var box = Walk(root).OfType<TextBox>()
            .First(t => t.PlaceholderText?.StartsWith("Search") == true);
        var list = Walk(root).OfType<ListBox>().First();

        box.Text = "w";
        Assert.Contains(list.ItemsSource!.Cast<string>(), s => s == "Rainier");

        box.Text = "wh";
        var hits = list.ItemsSource!.Cast<string>().ToList();
        Assert.NotEmpty(hits);
        Assert.All(hits, s => Assert.StartsWith("Wh", s, StringComparison.OrdinalIgnoreCase));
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
