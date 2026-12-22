using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;

namespace TileRidge.Sample.Avalonia;

public class App : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // --at x,y,resolution[,pitch] in EPSG:3857 picks the opening view.
            var args = desktop.Args ?? [];
            string? start = null, basemap = null, shade = null, bounds = null;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--at") start = args[i + 1];
                else if (args[i] == "--basemap") basemap = args[i + 1];   // 0 aerial, 1 OSM, 2 topo
                else if (args[i] == "--shade") shade = args[i + 1];       // 0..1, overrides the basemap default
                // lon,lat,km for a square around a place, or west,south,east,north outright
                else if (args[i] == "--bounds") bounds = args[i + 1];
            }
            desktop.MainWindow = new MainWindow(start, basemap, shade, bounds);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
