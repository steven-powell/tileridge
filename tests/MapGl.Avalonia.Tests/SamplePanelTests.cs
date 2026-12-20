using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using MapGl.Samples;
using Xunit;

namespace MapGl.Avalonia.Tests;

/// <summary>
/// The demos' own control panel, built headlessly.
///
/// The panel is the part of this project a person actually touches, and it had no test at all:
/// it grew to sixteen headings in one flat column with nothing explaining any of them, and
/// nothing would have failed if a control lost its label or a group lost its contents.
/// </summary>
public class SamplePanelTests
{
    private static (Control Root, MapGlControl Map) Build()
    {
        var map = new MapGlControl { Width = 800, Height = 600 };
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
        // Hiding the panel must give the keyboard back to the map, or the next key press goes to
        // a button that is no longer on screen.
        Assert.True(map.IsFocused || map.IsKeyboardFocusWithin);

        RaiseClick(showButton);
        Assert.True(scroller.IsVisible);
        Assert.False(showButton.IsVisible);
    }

    private static void RaiseClick(Button b) =>
        b.RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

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
    public void Two_letters_is_the_shortest_search_worth_running()
    {
        var (root, _) = Build();
        var box = Walk(root).OfType<TextBox>()
            .First(t => t.PlaceholderText?.StartsWith("Search") == true);
        var list = Walk(root).OfType<ListBox>().First();

        box.Text = "w";
        Assert.False(list.IsVisible);
        box.Text = "wh";
        Assert.True(list.IsVisible);
    }
}
