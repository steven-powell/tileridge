using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using TileRidge.Samples;
using Xunit;


namespace TileRidge.Avalonia.Tests;

/// <summary>
/// Prints what is in each group. Not an assertion — a way to read the panel's shape without a
/// window, which is how the misplaced controls were found in the first place.
/// </summary>
public class PanelLayoutDump(Xunit.ITestOutputHelper output)
{
    [AvaloniaFact]
    public void Print()
    {
        var map = new TileRidgeControl { Width = 800, Height = 600 };
        var root = new MapSamplePanel(map).Build();
        new Window { Width = 900, Height = 700, Content = root }.Show();

        foreach (var group in Walk(root).OfType<PanelGroup>())
        {
            output.WriteLine($"[{group.Title}]");
            foreach (var child in Walk(group))
            {
                var label = (child as ContentControl)?.Content as string
                            ?? (child as TextBlock)?.Text
                            ?? (child as TextBox)?.PlaceholderText;
                if (!string.IsNullOrWhiteSpace(label) && child.FindLogicalAncestorOfType<PanelGroup>() == group)
                    output.WriteLine($"    {child.GetType().Name,-10} {label.Split('\n')[0]}");
            }
        }
    }

    private static IEnumerable<Control> Walk(ILogical node)
    {
        foreach (var child in node.LogicalChildren)
        {
            if (child is Control c) yield return c;
            foreach (var deeper in Walk(child)) yield return deeper;
        }
    }
}
