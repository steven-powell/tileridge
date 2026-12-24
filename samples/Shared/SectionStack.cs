using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace TileRidge.Samples;

/// <summary>
/// A column of collapsible groups.
///
/// The panel was one long run of headings and controls, which is fine at six headings and
/// unusable at sixteen: everything is on screen at once, nothing is related to anything, and the
/// one control being looked for is somewhere in a list two screens long. Groups give each topic
/// a name that can be shut.
///
/// <see cref="Add"/> puts a control in the group opened last, so the panel's own code reads the
/// same as it did before — <c>Group</c> where it used to say <c>Header</c>.
/// </summary>
public sealed class SectionStack
{
    private readonly StackPanel _root;
    private StackPanel _current;

    public SectionStack(double width)
    {
        _root = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 2,
            Margin = new global::Avalonia.Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(205, 18, 22, 28)),
            Width = width,
        };
        // Anything added before the first group goes here rather than being lost.
        _current = _root;

        // The default expander header is sized for a touch screen: about sixty pixels, which for
        // ten groups is six hundred pixels of nothing but headings. These styles reach into the
        // template to bring that down to something a control panel can afford.
        _root.Styles.Add(new Style(x => x.OfType<Expander>().Template().OfType<ToggleButton>())
        {
            Setters =
            {
                new Setter(Layoutable.MinHeightProperty, 0.0),
                new Setter(TemplatedControl.PaddingProperty, new global::Avalonia.Thickness(8, 3)),
                new Setter(TemplatedControl.FontSizeProperty, 12.0),
            },
        });
        _root.Styles.Add(new Style(x => x.OfType<Expander>())
        {
            Setters =
            {
                new Setter(Layoutable.MinHeightProperty, 0.0),
                new Setter(TemplatedControl.PaddingProperty, new global::Avalonia.Thickness(8, 2, 4, 6)),
            },
        });
        // Sliders, checkboxes and buttons all default to touch-sized too.
        _root.Styles.Add(new Style(x => x.OfType<Slider>())
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0),
                        new Setter(Layoutable.HeightProperty, 20.0) },
        });
        _root.Styles.Add(new Style(x => x.OfType<CheckBox>())
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0),
                        new Setter(TemplatedControl.FontSizeProperty, 12.0),
                        new Setter(TemplatedControl.PaddingProperty, new global::Avalonia.Thickness(6, 0, 0, 0)) },
        });
        _root.Styles.Add(new Style(x => x.OfType<Button>())
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0),
                        new Setter(TemplatedControl.PaddingProperty, new global::Avalonia.Thickness(8, 3)) },
        });
        _root.Styles.Add(new Style(x => x.OfType<TextBlock>())
        {
            Setters = { new Setter(TextBlock.FontSizeProperty, 11.0) },
        });
    }

    public StackPanel Root => _root;

    /// <summary>
    /// The second column, for groups marked <c>settings: true</c>.
    ///
    /// One stack with two roots rather than two stacks, because the panel is built in one long
    /// pass and the order things are declared in is not the order they are shown in: a control
    /// built next to the basemap list may belong in a settings window three groups away.
    /// <see cref="Into"/> finds a group wherever it lives, which only works while they are all
    /// in one list.
    /// </summary>
    public StackPanel SettingsRoot { get; } = new() { Orientation = Orientation.Vertical, Spacing = 2 };

    /// <summary>The groups, so a host can open or shut them.</summary>
    public List<Expander> Groups { get; } = new();

    /// <summary>Opens a new group. Everything added after this goes inside it.</summary>
    /// <param name="settings">Put it in <see cref="SettingsRoot"/> rather than on the main panel.</param>
    public void Group(string title, string? tooltip = null, bool expanded = false, bool settings = false)
    {
        var body = new StackPanel { Orientation = Orientation.Vertical, Spacing = 4 };
        var expander = new Expander
        {
            Header = title,
            IsExpanded = expanded,
            Content = body,
            Foreground = Brushes.White,
            Margin = new global::Avalonia.Thickness(0, 1, 0, 1),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        if (tooltip is not null) ToolTip.SetTip(expander, tooltip);
        (settings ? SettingsRoot : _root).Children.Add(expander);
        Groups.Add(expander);
        _current = body;
    }

    public void Add(Control control) => _current.Children.Add(control);

    /// <summary>
    /// Reopens a group made earlier, so controls built further down the file can still be put in
    /// the group they belong to.
    ///
    /// The panel is one long method and the order it builds things in is not the order they
    /// should be read in: the spin controls are declared after the basemap list because the
    /// basemap switch reads them, but spinning the view is nothing to do with which imagery is
    /// underneath it. Without this they land in whichever group happened to be open, which is
    /// exactly what happened — spin ended up under Basemap, and the overlay and the detach
    /// button under Light.
    /// </summary>
    public void Into(string title)
    {
        foreach (var g in Groups)
            if ((g.Header as string) == title && g.Content is StackPanel body) { _current = body; return; }
        throw new ArgumentException($"no group called \"{title}\"", nameof(title));
    }

    /// <summary>Shuts every group but the one named, so the panel opens on one topic.</summary>
    public void OpenOnly(string title)
    {
        foreach (var g in Groups) g.IsExpanded = (g.Header as string) == title;
    }
}
