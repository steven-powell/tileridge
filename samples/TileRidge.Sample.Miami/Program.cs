using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using TileRidge;
using TileRidge.Avalonia.Vulkan;
using TileRidge.Camera;
using TileRidge.Gl;
using TileRidge.Terrain;
using TileRidge.Tiles;

namespace TileRidge.Sample.Miami;

static class Program
{
    [STAThread]
    static void Main(string[] args) =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // Required, not a preference: in Avalonia's default ANGLE mode the compositor accepts
            // only Direct3D 11 texture handles, and a Vulkan image cannot be handed over as one.
            .With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Vulkan] })
            .LogToTrace(global::Avalonia.Logging.LogEventLevel.Warning)
            .StartWithClassicDesktopLifetime(args);
}

/// <summary>
/// South Beach, with a chase running round it.
///
/// Deliberately not the sample with all the switches on it. Everything this renderer can do is
/// simply on, the card is asked what it can manage rather than being told, and the map goes no
/// further than Miami. What is left is the thing itself: imagery, terrain, buildings with
/// windows and glass that reflects the sky, trees, and four cars and a crowd that move.
///
/// It shows both of the ways a program puts its own things on the map, because they are for
/// different jobs. The four cars have names and are moved where they stand, one call each. The
/// crowd has no names at all and goes over as a block of copies, which is how a thousand of
/// something gets drawn without the library keeping a thousand objects.
///
/// Models: pass a folder as the first argument and it reads the cars and people from it. With
/// none it builds its own shapes, so it runs with no files.
/// </summary>
class App : Application
{
    private const double Latitude = 25.782;
    private const double Longitude = -80.132;

    private readonly TileRidgeVulkanControl _map = new()
    {
        // Ask the card what it can do and turn that on, rather than naming settings here that
        // would be wrong on a different machine.
        AutoConfigureGpu = GpuPreset.Quality,
        MapBounds = new MapBounds(
            Places.MiamiDegrees.West, Places.MiamiDegrees.South,
            Places.MiamiDegrees.East, Places.MiamiDegrees.North),
    };

    private readonly TextBlock _status = new()
    {
        Foreground = Brushes.White,
        FontFamily = new FontFamily("Consolas"),
        FontSize = 11,
        Margin = new Thickness(10, 8, 10, 8),
        TextWrapping = TextWrapping.Wrap,
    };

    private Chase? _chase;
    private DispatcherTimer? _clock;
    private DateTime _lastTick = DateTime.UtcNow;
    private double _cameraBearing = double.NaN;
    private string _models = "";

    public override void Initialize() => Styles.Add(new global::Avalonia.Themes.Fluent.FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        var credit = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)),
            FontSize = 10,
            Margin = new Thickness(10, 0, 10, 8),
            TextWrapping = TextWrapping.Wrap,
            Text = "Imagery: Esri, Vantor, Earthstar Geographics  |  Elevation: AWS Terrain Tiles  "
                 + "|  Buildings and roads \u00a9 OpenStreetMap contributors, OpenMapTiles, OpenFreeMap",
        };

        var overlay = new StackPanel
        {
            Orientation = global::Avalonia.Layout.Orientation.Vertical,
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Bottom,
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)),
            IsHitTestVisible = false,
            Children = { _status, credit },
        };

        var root = new Grid();
        root.Children.Add(_map);
        root.Children.Add(overlay);

        if (global::Avalonia.Application.Current?.ApplicationLifetime
            is global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new Window
            {
                Title = "TileRidge \u2014 Miami",
                Width = 1400,
                Height = 880,
                Background = Brushes.Black,
                Content = root,
            };
            desktop.MainWindow.Opened += (_, _) => Start(desktop.Args ?? []);
            desktop.Exit += (_, _) => _clock?.Stop();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void Start(IReadOnlyList<string> args)
    {
        var engine = _map.Engine;

        engine.SetTileSource(Basemaps.EsriWorldImagery().WithDiskCache());
        engine.SetTerrainSource(TerrainSource.AwsTerrarium("TileRidge-Miami/0.1").WithDiskCache());

        engine.TerrainOptions.Enabled = true;
        // South Beach is a sandbar: at the usual exaggeration the whole island ripples. Flat
        // ground is what is actually there.
        engine.TerrainOptions.Exaggeration = 1.0;
        engine.HillshadeStrength = 0;

        engine.Sky.Enabled = true;
        engine.Trees.Enabled = true;

        // A fixed late afternoon rather than the real clock, which would open on a black city
        // for most of the day's timezones and is not what anyone wants to look at.
        engine.Sun.Enabled = true;
        engine.Sun.TimeScale = 0;
        engine.Sun.SetTime(new DateTimeOffset(2026, 6, 21, 21, 10, 0, TimeSpan.Zero));   // ~5pm local

        engine.Camera.CenterX = Places.At(Longitude, Latitude).X;
        engine.Camera.CenterY = Places.At(Longitude, Latitude).Y;
        engine.Camera.Resolution = 0.35;
        engine.Camera.MaxPitch = 76;
        engine.Camera.Pitch = 68;

        var folder = args.Count > 0 ? args[0]
                   : Environment.GetEnvironmentVariable("TILERIDGE_MODELS");
        var meshes = Models3D.Load(folder);
        _models = meshes.Source;

        // Sized symbols are off: this opens in the street, where a car is a car-sized thing.
        var ground = engine.GroundMetresAt(engine.Camera.CenterX, engine.Camera.CenterY) ?? 2f;
        _chase = new Chase(engine.PlacedModels, engine.Instances, meshes, ground, crowd: 700);

        // Buildings come from a service whose address has to be asked for, so this is the one
        // thing that cannot be set up before the window opens.
        _ = LoadBuildingsAsync(engine);

        _lastTick = DateTime.UtcNow;
        _clock = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _clock.Tick += (_, _) => Tick();
        _clock.Start();
        _map.FocusMap();
    }

    private static async Task LoadBuildingsAsync(TileRidgeEngine engine)
    {
        try
        {
            var source = await BuildingSources.OpenFreeMapAsync("TileRidge-Miami/0.1");
            if (source is not null) engine.SetBuildingSource(source.WithDiskCache());
        }
        catch (Exception)
        {
            // No buildings is a poorer picture, not a reason to stop: the map still draws.
        }
    }

    /// <summary>
    /// Advances the chase and keeps the camera behind the leading car.
    ///
    /// On the thread that draws. The Vulkan control's frames are started from the dispatcher -
    /// <c>RequestFrame</c> is reached only from the invalidate handler, which marshals, and from
    /// layout - so this timer and the renderer are the same thread, and the layers need no locks.
    /// </summary>
    private void Tick()
    {
        if (_chase is null) return;
        var now = DateTime.UtcNow;
        var delta = Math.Clamp((now - _lastTick).TotalSeconds, 0, 0.1);
        _lastTick = now;

        _chase.Advance(delta);

        var lead = _chase.Lead;
        var metresPerUnit = Places.MetresPerUnit(Latitude);

        // Behind and above it, looking the way it is going. The bearing is eased rather than
        // taken outright, or every corner snaps the whole view round in one frame.
        var heading = lead.Heading;
        if (double.IsNaN(_cameraBearing)) _cameraBearing = heading;
        var turn = ((heading - _cameraBearing + 540) % 360) - 180;
        _cameraBearing += turn * Math.Min(1, delta * 2.2);

        var radians = _cameraBearing * Math.PI / 180;
        const double behind = 26;
        _map.Camera.CenterX = lead.X - Math.Sin(radians) * behind / metresPerUnit;
        _map.Camera.CenterY = lead.Y - Math.Cos(radians) * behind / metresPerUnit;
        // Bearing turns the map clockwise, which is the negative of where the camera looks.
        _map.Camera.Bearing = -_cameraBearing;

        var engine = _map.Engine;
        _status.Text =
            $"Miami Beach  \u2014  {_chase.Vehicles.Count} vehicles chased by name, "
          + $"{engine.Instances.Find("crowd")?.Count ?? 0} people in one block  \u2014  {_models}\n"
          + $"msaa {engine.Gpu.Multisampling}x  anisotropy {engine.Gpu.Anisotropy:F0}x  "
          + $"facades {engine.Gpu.BuildingFacades:F1}  glass {engine.Gpu.Reflections:F1}  "
          + $"ray shadows {engine.Gpu.RayTracedShadows:F1}  —  {engine.TreeCount} trees";
    }
}
