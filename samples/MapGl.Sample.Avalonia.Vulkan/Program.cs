using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MapGl;
using MapGl.Avalonia.Vulkan;
using MapGl.Camera;
using MapGl.Interop;
using MapGl.Scene;
using MapGl.Terrain;
using MapGl.Tiles;

namespace MapGl.Sample.Avalonia.Vulkan;

static class Program
{
    [STAThread]
    static void Main(string[] args) =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // Required, not a preference: in Avalonia's default ANGLE mode the compositor accepts
            // only Direct3D 11 texture handles, and a Vulkan image cannot be handed over as one.
            .With(new Win32PlatformOptions { RenderingMode = new[] { Win32RenderingMode.Vulkan } })
            // To the console, not Trace, which nothing was listening to: when the window came up
            // blank there was no way to find out why.
            .LogToTrace(global::Avalonia.Logging.LogEventLevel.Warning)
            .StartWithClassicDesktopLifetime(args);
}

class App : Application
{
    private const string UserAgent = "MapGl-Sample/0.1 (+https://github.com/unknown/mapgl)";

    private readonly MapGlVulkanControl _map = new() { Validate = Environment.GetEnvironmentVariable("MAPGL_VK_VALIDATE") == "1" };
    private readonly TextBlock _stats = new()
    {
        Foreground = Brushes.White, FontFamily = new FontFamily("Consolas"), FontSize = 12,
    };
    private readonly TextBlock _info = new()
    {
        Foreground = Brushes.LightGreen, FontFamily = new FontFamily("Consolas"), FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
    };

    public override void Initialize() => Styles.Add(new global::Avalonia.Themes.Fluent.FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        var engine = _map.Engine;
        engine.SetTileSource(Basemaps.Sentinel2Cloudless(UserAgent).WithDiskCache());
        engine.SetTerrainSource(TerrainSource.AwsTerrarium(UserAgent).WithDiskCache());
        engine.SetTerrainEnabled(true);
        engine.TerrainOptions.HillshadeStrength = 0.0;
        engine.Camera.MaxPitch = 70;

        var rainier = NotablePlaces.All.First(p => p.Name.Contains("Rainier", StringComparison.OrdinalIgnoreCase));
        var (rx, ry) = rainier.Center;
        engine.Camera.CenterX = rx; engine.Camera.CenterY = ry; engine.Camera.Resolution = rainier.Resolution;
        engine.SetPerspective(MapPerspective.Tilted45, animate: false);

        _map.PresentFailed += reason => Dispatcher.UIThread.Post(() =>
        {
            _info.Foreground = Brushes.Salmon;
            _info.Text = reason;
        });
        _map.Ready += (caps, failure) => Dispatcher.UIThread.Post(() =>
        {
            _info.Text = failure is null
                ? $"{caps}\n\nRendering with Vulkan. Avalonia is drawing this panel on top of a "
                  + "image the map produced on its own device."
                : "Vulkan map unavailable:\n" + failure;
            if (failure is not null) _info.Foreground = Brushes.Salmon;
        });

        var panel = new StackPanel { Spacing = 6, Margin = new Thickness(12), Width = 230 };
        panel.Children.Add(new TextBlock
        {
            Text = "MapGl — Vulkan", Foreground = Brushes.White, FontSize = 16, FontWeight = FontWeight.Bold,
        });
        panel.Children.Add(_info);

        panel.Children.Add(Header("Perspective"));
        var perspectives = new WrapPanel();
        foreach (var (label, p) in new (string, MapPerspective)[]
                 { ("2D", MapPerspective.TopDown2D), ("30°", MapPerspective.Tilted30),
                   ("45°", MapPerspective.Tilted45), ("60°", MapPerspective.Tilted60) })
        {
            var b = new Button { Content = label, Margin = new Thickness(0, 0, 4, 4) };
            b.Click += (_, _) => engine.SetPerspective(p);
            perspectives.Children.Add(b);
        }
        panel.Children.Add(perspectives);

        panel.Children.Add(Header("Go to"));
        var places = new WrapPanel();
        foreach (var place in NotablePlaces.All)
        {
            var b = new Button { Content = place.Name, Margin = new Thickness(0, 0, 4, 4), FontSize = 11 };
            var (px, py) = place.Center;
            var pres = place.Resolution;
            b.Click += (_, _) =>
            {
                // Deliberately not clearing the cache: that guarantees a black screen on arrival
                // and makes coming back as slow as the first visit.
                engine.Camera.CenterX = px; engine.Camera.CenterY = py; engine.Camera.Resolution = pres;
                engine.InvalidateNow();
                _map.Focus();
            };
            places.Children.Add(b);
        }
        panel.Children.Add(places);

        panel.Children.Add(Header("Terrain"));
        var terrain = new CheckBox { Content = "3D ground", IsChecked = true, Foreground = Brushes.White };
        terrain.IsCheckedChanged += (_, _) => engine.SetTerrainEnabled(terrain.IsChecked == true);
        panel.Children.Add(terrain);
        var exagLabel = Note("Exaggeration 1.0x");
        var exag = new Slider { Minimum = 0, Maximum = 3, Value = 1 };
        exag.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            engine.TerrainOptions.Exaggeration = exag.Value;
            exagLabel.Text = $"Exaggeration {exag.Value:F1}x";
            engine.SetTerrainEnabled(terrain.IsChecked == true);   // asks for a redraw
        };
        panel.Children.Add(exagLabel);
        panel.Children.Add(exag);

        panel.Children.Add(Header("Graphics card"));
        var gpuNote = Note("");
        var msaa = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var label in new[] { "No antialiasing", "2x", "4x", "8x", "16x" }) msaa.Items.Add(label);
        msaa.SelectedIndex = 0;   // after the items: set before them, it does not take
        var anisoLabel = Note("Anisotropy 8x");
        var aniso = new Slider { Minimum = 1, Maximum = 16, Value = 8 };
        var timing = new CheckBox { Content = "Measure GPU time", Foreground = Brushes.White };

        void ApplyGpu()
        {
            engine.Gpu.Multisampling = msaa.SelectedIndex switch { 1 => 2, 2 => 4, 3 => 8, 4 => 16, _ => 0 };
            engine.Gpu.Anisotropy = (float)aniso.Value;
            engine.Gpu.GpuTiming = timing.IsChecked == true;
            anisoLabel.Text = $"Anisotropy {aniso.Value:F0}x";
            Dispatcher.UIThread.Post(() => gpuNote.Text = engine.GpuFeatures.ToString(), DispatcherPriority.Background);
        }
        msaa.SelectionChanged += (_, _) => ApplyGpu();
        aniso.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplyGpu(); };
        timing.IsCheckedChanged += (_, _) => ApplyGpu();
        panel.Children.Add(msaa);
        panel.Children.Add(anisoLabel);
        panel.Children.Add(aniso);
        panel.Children.Add(timing);
        panel.Children.Add(gpuNote);

        panel.Children.Add(Header("Sun"));
        var azLabel = Note("From 315° (NW)");
        var azimuth = new Slider { Minimum = 0, Maximum = 360, Value = 315 };
        var altLabel = Note("Altitude 45°");
        var altitude = new Slider { Minimum = 2, Maximum = 80, Value = 45 };
        void ApplySun()
        {
            engine.TerrainOptions.LightAzimuthDegrees = azimuth.Value;
            engine.TerrainOptions.LightAltitudeDegrees = altitude.Value;
            azLabel.Text = $"From {azimuth.Value:F0}°";
            altLabel.Text = $"Altitude {altitude.Value:F0}°";
            engine.InvalidateNow();
        }
        azimuth.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplySun(); };
        altitude.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplySun(); };
        panel.Children.Add(azLabel);
        panel.Children.Add(azimuth);
        panel.Children.Add(altLabel);
        panel.Children.Add(altitude);

        panel.Children.Add(Header("Ray-traced shadows"));
        panel.Children.Add(Note("Vulkan only. Hillshading asks which way the ground faces; this "
                              + "asks what stands between it and the sun. Lower the sun to see it."));
        var shadowLabel = Note("Off");
        var shadows = new Slider { Minimum = 0, Maximum = 1, Value = 0 };
        shadows.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            engine.Gpu.RayTracedShadows = (float)shadows.Value;
            shadowLabel.Text = shadows.Value <= 0.001 ? "Off" : $"Strength {shadows.Value:F2}";
        };
        panel.Children.Add(shadowLabel);
        panel.Children.Add(shadows);

        panel.Children.Add(Header("Markers"));
        var markers = new CheckBox { Content = "Show pins", Foreground = Brushes.White };
        markers.IsCheckedChanged += (_, _) =>
        {
            engine.Markers.Clear();
            if (markers.IsChecked == true) engine.Markers.AddRange(MapGl.Samples.DemoMarkers.For(engine.Camera));
            engine.SetTerrainEnabled(terrain.IsChecked == true);
        };
        panel.Children.Add(markers);

        panel.Children.Add(Header("Frame"));
        var saveNote = Note("");
        var save = new Button { Content = "Save this frame as a PNG" };
        save.Click += (_, _) =>
        {
            var device = _map.Device;
            if (device is null) { saveNote.Text = "no device"; return; }
            var w = device.Target.Width;
            var h = device.Target.Height;
            if (w == 0) { saveNote.Text = "nothing rendered yet"; return; }
            var pixels = new byte[w * h * 4];
            device.Readback(pixels);
            var path = Path.Combine(Path.GetTempPath(), $"mapgl-vulkan-{DateTime.Now:HHmmss}.png");
            var info = new SkiaSharp.SKImageInfo(w, h, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul);
            using (var bmp = new SkiaSharp.SKBitmap())
            {
                var pin = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
                try
                {
                    bmp.InstallPixels(info, pin.AddrOfPinnedObject(), w * 4);
                    using var image = SkiaSharp.SKImage.FromBitmap(bmp);
                    using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 95);
                    using var fs = File.Create(path);
                    data.SaveTo(fs);
                }
                finally { pin.Free(); }
            }
            saveNote.Text = $"{w}x{h} written to\n{path}";
            Console.WriteLine("saved " + path);
        };
        panel.Children.Add(save);
        panel.Children.Add(saveNote);

        panel.Children.Add(Header("Status"));
        panel.Children.Add(_stats);
        panel.Children.Add(Note("drag to pan · wheel to zoom · right-drag to tilt and rotate"));
        panel.Children.Add(Note(Basemaps.Sentinel2CloudlessAttribution + "  |  Elevation: AWS Terrain Tiles"));

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        grid.Children.Add(_map);
        var scroll = new ScrollViewer
        {
            Content = panel,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(Color.FromArgb(200, 16, 18, 22)),
        };
        grid.Children.Add(scroll);

        var window = new Window
        {
            Width = 1280, Height = 820,
            Title = "MapGl — Avalonia on Vulkan",
            Background = Brushes.Black,
            Content = grid,
        };

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            var s = engine.LastFrame;
            _stats.Text = $"{s}\npitch {engine.Camera.Pitch:F1}°  bearing {engine.Camera.Bearing:F0}°\n"
                        + $"res {engine.Camera.Resolution:F2} m/px  {engine.Camera.Projection}\n"
                        + $"presented {_map.PresentedFrames}  failed {_map.PresentFailures}";
        };
        timer.Start();

        window.Opened += (_, _) => _map.Focus();
        if (ApplicationLifetime is global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime d)
            d.MainWindow = window;
        base.OnFrameworkInitializationCompleted();
    }

    private static TextBlock Header(string text) => new()
    {
        Text = text, Foreground = Brushes.White, FontWeight = FontWeight.Bold,
        Margin = new Thickness(0, 8, 0, 2),
    };

    private static TextBlock Note(string text) => new()
    {
        Text = text, Foreground = Brushes.Gainsboro, FontSize = 11, TextWrapping = TextWrapping.Wrap,
    };
}
