using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace TileRidge.Samples;

/// <summary>
/// One group of controls: a small heading and the things under it.
///
/// A plain <see cref="ContentControl"/> rather than an <see cref="Expander"/>, because nothing
/// here collapses any more. It exists as a type at all so that a control can be asked which
/// group it is in — <c>FindLogicalAncestorOfType&lt;PanelGroup&gt;()</c> — which is how the
/// tests catch a control that has drifted into the wrong heading.
/// </summary>
public sealed class PanelGroup : ContentControl
{
    public PanelGroup(string title, StackPanel body)
    {
        Title = title;
        Body = body;
        var heading = new TextBlock
        {
            Text = title.ToUpperInvariant(),
            Foreground = new SolidColorBrush(Color.FromRgb(0x8E, 0xA6, 0xC0)),
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            Margin = new global::Avalonia.Thickness(0, 7, 0, 2),
        };
        Content = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 2,
            Children = { heading, body },
        };
    }

    /// <summary>The heading, as it was asked for rather than as it is drawn.</summary>
    public string Title { get; }

    /// <summary>What is in the group. <see cref="ContentControl.Content"/> also holds the heading.</summary>
    public StackPanel Body { get; }
}

/// <summary>
/// A column of named groups.
///
/// It was a run of collapsible expanders, and before that one flat column of sixteen headings.
/// Collapsing turned out to be the wrong answer to the wrong problem: what made the panel hard
/// to use was never its length -- a scroll bar deals with length -- it was that half of it was
/// shut at any moment and the thing you wanted was usually in a shut one, so every change took
/// a hunt. Everything is open now, the headings are small, and the column scrolls. The one
/// thing that still hides is the whole panel, which is what you actually want hidden when you
/// are looking at the map.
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
            Spacing = 0,
            Margin = new global::Avalonia.Thickness(8, 4, 8, 8),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(205, 18, 22, 28)),
            Width = width,
        };
        // Anything added before the first group goes here rather than being lost.
        _current = _root;

        // Sliders, checkboxes and buttons all default to touch sizes, which for a column this
        // long is hundreds of pixels of padding.
        _root.Styles.Add(new Style(x => x.OfType<Slider>())
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0),
                        new Setter(Layoutable.HeightProperty, 18.0) },
        });
        _root.Styles.Add(new Style(x => x.OfType<CheckBox>())
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0),
                        new Setter(TemplatedControl.FontSizeProperty, 11.5),
                        new Setter(TemplatedControl.PaddingProperty, new global::Avalonia.Thickness(5, 0, 0, 0)) },
        });
        _root.Styles.Add(new Style(x => x.OfType<Button>())
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0),
                        new Setter(TemplatedControl.FontSizeProperty, 11.0),
                        new Setter(TemplatedControl.PaddingProperty, new global::Avalonia.Thickness(7, 2)) },
        });
        _root.Styles.Add(new Style(x => x.OfType<ComboBox>())
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0),
                        new Setter(TemplatedControl.FontSizeProperty, 11.5),
                        new Setter(TemplatedControl.PaddingProperty, new global::Avalonia.Thickness(7, 2)) },
        });
        _root.Styles.Add(new Style(x => x.OfType<TextBox>())
        {
            Setters = { new Setter(Layoutable.MinHeightProperty, 0.0),
                        new Setter(TemplatedControl.FontSizeProperty, 11.5),
                        new Setter(TemplatedControl.PaddingProperty, new global::Avalonia.Thickness(5, 2)) },
        });
        _root.Styles.Add(new Style(x => x.OfType<TextBlock>())
        {
            Setters = { new Setter(TextBlock.FontSizeProperty, 11.0) },
        });
    }

    public StackPanel Root => _root;

    /// <summary>The groups, in the order they are shown.</summary>
    public List<PanelGroup> Groups { get; } = new();

    /// <summary>Opens a new group. Everything added after this goes inside it.</summary>
    public void Group(string title, string? tooltip = null)
    {
        var body = new StackPanel { Orientation = Orientation.Vertical, Spacing = 3 };
        var group = new PanelGroup(title, body) { HorizontalAlignment = HorizontalAlignment.Stretch };
        if (tooltip is not null) ToolTip.SetTip(group, tooltip);
        _root.Children.Add(group);
        Groups.Add(group);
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
            if (g.Title == title) { _current = g.Body; return; }
        throw new ArgumentException($"no group called \"{title}\"", nameof(title));
    }
}
