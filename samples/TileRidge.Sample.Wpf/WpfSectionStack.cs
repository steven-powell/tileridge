using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TileRidge.Samples;

/// <summary>
/// One group of controls in the WPF demo: a small heading and the things under it.
///
/// The Avalonia twin is <c>PanelGroup</c>, and the reasoning is there. Nothing collapses in
/// either any more.
/// </summary>
public sealed class WpfPanelGroup : ContentControl
{
    public WpfPanelGroup(string title, StackPanel body)
    {
        Title = title;
        Body = body;
        var heading = new TextBlock
        {
            Text = title.ToUpperInvariant(),
            Foreground = new SolidColorBrush(Color.FromRgb(0x8E, 0xA6, 0xC0)),
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 7, 0, 2),
        };
        var stack = new StackPanel { Orientation = Orientation.Vertical };
        stack.Children.Add(heading);
        stack.Children.Add(body);
        Content = stack;
    }

    public string Title { get; }

    public StackPanel Body { get; }
}

/// <summary>
/// The same column of named groups the Avalonia samples use, in WPF.
///
/// A separate class rather than a shared one because the two toolkits' controls are unrelated
/// types. What <em>is</em> shared is <see cref="UiText"/>: the titles and the tooltip under each
/// one come from one table, so the WPF demo and the Avalonia ones cannot quietly start saying
/// different things about the same control.
/// </summary>
public sealed class WpfSectionStack
{
    private readonly StackPanel _root;
    private StackPanel _current;

    public WpfSectionStack(double width)
    {
        _root = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(8, 4, 8, 8),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(205, 18, 22, 28)),
            Width = width,
        };
        _current = _root;
    }

    public StackPanel Root => _root;

    public List<WpfPanelGroup> Groups { get; } = new();

    public void Group(string title, string? tooltip = null)
    {
        var body = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(2, 0, 0, 2) };
        var group = new WpfPanelGroup(title, body);
        if (tooltip is not null) group.ToolTip = tooltip;
        _root.Children.Add(group);
        Groups.Add(group);
        _current = body;
    }

    public void Add(UIElement control) => _current.Children.Add(control);

    /// <summary>
    /// Puts the named groups at the top, in the order given; anything unnamed keeps its place
    /// behind them.
    ///
    /// This panel declares each group where its controls are built, and the order things are
    /// built in is not the order they should be read in -- the search box is made two thirds of
    /// the way down because it needs the basemap list. Sorting afterwards is how the column
    /// comes out in a sensible order without moving six hundred lines of construction about.
    /// </summary>
    public void Reorder(params string[] titles)
    {
        for (var i = titles.Length - 1; i >= 0; i--)
        {
            var group = Groups.Find(g => g.Title == titles[i]);
            if (group is null) continue;
            _root.Children.Remove(group);
            _root.Children.Insert(0, group);
        }
    }

    /// <summary>
    /// Reopens a group made earlier, so controls built further down the file can still be put in
    /// the group they belong to. See the Avalonia <c>SectionStack.Into</c> for why.
    /// </summary>
    public void Into(string title)
    {
        foreach (var g in Groups)
            if (g.Title == title) { _current = g.Body; return; }
        throw new ArgumentException($"no group called \"{title}\"", nameof(title));
    }
}
