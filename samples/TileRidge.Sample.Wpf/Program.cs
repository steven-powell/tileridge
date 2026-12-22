using System.Windows;

namespace TileRidge.Sample.Wpf;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // The same switches the Avalonia sample takes, so a launcher or a script can open either
        // one on a chosen view without anybody clicking:
        //   --at x,y,resolution[,pitch]   EPSG:3857
        //   --basemap 0|1|2               aerial, OpenStreetMap, topographic
        //   --shade 0..1                  relief shading strength
        string? at = null, basemap = null, shade = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--at") at = args[i + 1];
            else if (args[i] == "--basemap") basemap = args[i + 1];
            else if (args[i] == "--shade") shade = args[i + 1];
        }

        var app = new Application();
        app.Run(new MainWindow(at, basemap, shade));
    }
}
