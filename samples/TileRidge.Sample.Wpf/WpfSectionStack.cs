using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TileRidge.Samples;

/// <summary>
/// The same column of collapsible groups the Avalonia samples use, in WPF.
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
            Margin = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(205, 18, 22, 28)),
            Width = width,
        };
        _current = _root;
    }

    public StackPanel Root => _root;
    public List<Expander> Groups { get; } = new();

    public void Group(string title, string? tooltip = null, bool expanded = false)
    {
        var body = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(4, 2, 0, 4) };
        var expander = new Expander
        {
            Header = title,
            IsExpanded = expanded,
            Content = body,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 1, 0, 1),
            FontSize = 12,
        };
        if (tooltip is not null) expander.ToolTip = tooltip;
        _root.Children.Add(expander);
        Groups.Add(expander);
        _current = body;
    }

    public void Add(UIElement control) => _current.Children.Add(control);

    /// <summary>
    /// Reopens a group made earlier, so controls built further down the file can still be put in
    /// the group they belong to. See the Avalonia <c>SectionStack.Into</c> for why.
    /// </summary>
    public void Into(string title)
    {
        foreach (var g in Groups)
            if ((g.Header as string) == title && g.Content is StackPanel body) { _current = body; return; }
        throw new ArgumentException($"no group called \"{title}\"", nameof(title));
    }
}
