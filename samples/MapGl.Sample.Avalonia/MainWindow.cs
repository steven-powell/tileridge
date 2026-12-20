using Avalonia.Controls;
using Avalonia.Media;
using MapGl.Avalonia;
using MapGl.Samples;

namespace MapGl.Sample.Avalonia;

/// <summary>
/// The OpenGL sample: a window, a map control, and the panel that every sample shares.
///
/// Everything that is not about OpenGL specifically lives in <see cref="MapSamplePanel"/>, so
/// that adding a control here adds it to the Vulkan sample too rather than leaving the two to
/// drift apart.
/// </summary>
public class MainWindow : Window
{
    private readonly MapGlControl _map = new();

    public MainWindow(string? start, string? basemap, string? shade)
    {
        Title = "MapGl — Avalonia (OpenGL over Mapsui/BruTile)";
        Width = 1100;
        Height = 740;
        Background = Brushes.Black;

        var panel = new MapSamplePanel(_map);
        Content = panel.Build(start, basemap, shade);

        _map.Engine.Initialized += caps =>
            global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                panel.ContextInfo.Text = caps.ToString();
                // Also to stdout: terrain needs a depth buffer, and a host that provides none
                // would draw mountains inside out with no error anywhere.
                Console.WriteLine($"[MapGl] {caps}");
                Console.WriteLine($"[MapGl] optional features: {caps.FeatureSummary}");
            });

        Opened += (_, _) => _map.FocusMap();
    }
}
