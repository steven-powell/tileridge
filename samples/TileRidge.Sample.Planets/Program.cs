using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using Avalonia.Threading;
using TileRidge.Avalonia.Vulkan;
using TileRidge.Camera;
using TileRidge.Gl;
using TileRidge.Planets;

namespace TileRidge.Sample.Planets;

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
/// Another world, in the same renderer.
///
/// <para>Pick a body, look around it, and pull back until it rolls up into a sphere. There are
/// no buildings, no traffic and no weather, because none of them is on any of these worlds - and
/// that is the point of the sample. What is left is what TileRidge actually is underneath: a
/// tile pyramid, a camera, a globe, and three backends that do not care which planet the tiles
/// are of.</para>
///
/// <para>Imagery comes from NASA's Solar System Treks, keyless and in the simple cylindrical
/// projection everything planetary uses; <see cref="EquirectangularSource"/> turns it into the
/// Mercator tiles the engine already knows how to draw. Names come from the IAU gazetteer,
/// embedded.</para>
/// </summary>
class App : Application
{
    private readonly TileRidgeVulkanControl _map = new()
    {
        // Ask the card what it can do rather than naming settings that would be wrong elsewhere.
        // Balanced rather than Quality: the extra in Quality is ray-traced shadows, which have
        // nothing to cast here and still draw hard-edged rectangles over terrain.
        AutoConfigureGpu = GpuPreset.Balanced,
    };

    private readonly Canvas _labelCanvas = new() { IsHitTestVisible = false };
    private readonly TextBlock _status = new()
    {
        Foreground = new SolidColorBrush(Color.FromArgb(235, 190, 248, 255)),
        FontFamily = new FontFamily("Consolas"),
        FontSize = 11,
        Margin = new Thickness(12, 8, 12, 2),
    };
    private readonly TextBlock _credit = new()
    {
        Foreground = new SolidColorBrush(Color.FromArgb(150, 190, 248, 255)),
        FontFamily = new FontFamily("Consolas"),
        FontSize = 10,
        Margin = new Thickness(12, 0, 12, 8),
        TextWrapping = TextWrapping.Wrap,
    };

    private Labels? _labels;
    private PlanetaryBody _body = PlanetaryBodies.Mars;
    private PlanetaryLayer _layer = PlanetaryBodies.Mars.Default;
    private ComboBox? _layerBox;
    private DispatcherTimer? _clock;
    private bool _fitWanted;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(25) };

    public override void Initialize()
    {
        Styles.Add(new global::Avalonia.Themes.Fluent.FluentTheme());
        // Generic by design: never put the end user's identity in an outgoing request.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "TileRidge-Planets/0.1 (+https://github.com/steven-powell/tileridge)");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        _labels = new Labels(_labelCanvas);

        var bodyBox = new ComboBox
        {
            ItemsSource = PlanetaryBodies.All,
            SelectedItem = _body,
            Width = 150,
            Focusable = false,
        };
        ToolTip.SetTip(bodyBox, "Which world to look at");
        bodyBox.SelectionChanged += (_, _) =>
        {
            if (bodyBox.SelectedItem is PlanetaryBody picked && !ReferenceEquals(picked, _body))
                ShowBody(picked, picked.Default);
        };

        _layerBox = new ComboBox
        {
            Width = 230,
            Focusable = false,
            // A record's own ToString is its field list; the box wants the label.
            ItemTemplate = new FuncDataTemplate<PlanetaryLayer>((layer, _) =>
                new TextBlock { Text = layer?.Label ?? "", VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center }),
        };
        ToolTip.SetTip(_layerBox, "Which published mosaic of this world to paint on it");
        _layerBox.SelectionChanged += (_, _) =>
        {
            if (_layerBox.SelectedItem is PlanetaryLayer picked && !ReferenceEquals(picked, _layer))
                ShowBody(_body, picked);
        };

        var names = new CheckBox { Content = "Names", IsChecked = true, Focusable = false };
        ToolTip.SetTip(names, "Named features from the IAU gazetteer, placed on the surface and hidden round the far side");
        names.IsCheckedChanged += (_, _) =>
        {
            if (_labels is not null) _labels.Enabled = names.IsChecked == true;
            Tick();
        };

        var whole = new Button { Content = "Whole planet", Focusable = false, Padding = new Thickness(10, 5, 10, 5) };
        ToolTip.SetTip(whole, "Pull back until the body is a sphere in the middle of the frame");
        whole.Click += (_, _) => { FitWholeBody(); _map.FocusMap(); };

        var bar = new StackPanel
        {
            Orientation = global::Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Top,
            Margin = new Thickness(12),
            Spacing = 8,
            Children = { bodyBox, _layerBox, names, whole },
        };

        var footer = new StackPanel
        {
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Bottom,
            Background = new SolidColorBrush(Color.FromArgb(130, 0, 8, 14)),
            IsHitTestVisible = false,
            Children = { _status, _credit },
        };

        var root = new Grid();
        root.Children.Add(_map);
        root.Children.Add(_labelCanvas);
        root.Children.Add(footer);
        root.Children.Add(bar);

        if (global::Avalonia.Application.Current?.ApplicationLifetime
            is global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new Window
            {
                Title = "TileRidge \u2014 Planets",
                Width = 1400,
                Height = 880,
                Background = Brushes.Black,
                Content = root,
            };
            desktop.MainWindow.Opened += (_, _) => Start();
            desktop.Exit += (_, _) => { _clock?.Stop(); _http.Dispose(); };
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void Start()
    {
        // Space, not a horizon: there is no atmosphere on most of these and the globe reads as a
        // planet because of the silhouette it cuts against the background.
        _map.Engine.BackgroundColor = (0.02f, 0.03f, 0.05f, 1f);
        ShowBody(_body, _layer);
        FitWholeBody();

        _clock = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _clock.Tick += (_, _) => Tick();
        _clock.Start();

        // Say out loud, once, whether the backend came up. A Vulkan control that cannot present
        // leaves a window that looks exactly like a map which has not loaded, and the status
        // line that would tell you is itself on the surface that is not being drawn.
        if (Environment.GetEnvironmentVariable("TILERIDGE_REPORT") is not null)
        {
            var report = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            report.Tick += (_, _) =>
            {
                report.Stop();
                Console.WriteLine($"unavailable: {_map.Unavailable ?? "no"}");
                Console.WriteLine($"presented frames: {_map.PresentedFrames}");
                Console.WriteLine($"present failures: {_map.PresentFailures}");
                Console.WriteLine($"camera: {_map.Camera.Width}x{_map.Camera.Height} res {_map.Camera.Resolution:F1}");
                Console.WriteLine($"last frame: {_map.Engine.LastFrame}");
                if (Environment.GetEnvironmentVariable("TILERIDGE_SHOT") is { } shot) SaveFrame(shot);
                Console.Out.Flush();
                if (Environment.GetEnvironmentVariable("TILERIDGE_SWEEP") is { } dir) Sweep(dir);
            };
            report.Start();
        }
    }

    private void ShowBody(PlanetaryBody body, PlanetaryLayer layer)
    {
        _body = body;
        _layer = layer;

        var attribution = PlanetView.Show(_map.Engine, body, layer, _http);
        _credit.Text = attribution + "  |  " + PlanetaryNames.Attribution;

        if (_layerBox is not null)
        {
            _layerBox.ItemsSource = body.Layers;
            _layerBox.SelectedItem = layer;
            _layerBox.IsEnabled = body.Layers.Count > 1;
        }

        FitWholeBody();
    }

    /// <summary>
    /// Pulls back until the body fills about four fifths of the frame.
    ///
    /// <para>The globe's radius on screen is the body's own radius in map units, and the camera's
    /// resolution is map units a pixel, so the resolution that puts a disc of a given width in
    /// the frame follows directly - no search, no animation to settle.</para>
    /// </summary>
    private void FitWholeBody()
    {
        var camera = _map.Camera;
        // The control has no size until it has been laid out, and the window's Opened fires
        // before that. BodyView.Fit refuses a frame that small rather than dividing by it, so
        // ask again on the first tick that has one.
        if (camera.Width <= 2 || camera.Height <= 2) { _fitWanted = true; return; }
        _fitWanted = false;
        BodyView.Face(_map.Engine, BodyOrientation.Front);
        BodyView.Fit(_map.Engine, 0.8);
        _map.Engine.InvalidateNow();
    }

    /// <summary>
    /// Writes the frame as the renderer has it, read back off the card.
    ///
    /// <para>Not a convenience: on this machine a screen grab of a Vulkan client area comes back
    /// white, chrome and all other windows intact, while the application is demonstrably drawing
    /// - 245 frames presented, no failures. Reading the image back from the device is the only
    /// way to see what is actually on screen.</para>
    /// </summary>
    private void SaveFrame(string path)
    {
        var device = _map.Device;
        if (device is null) { Console.WriteLine("save: no device"); return; }
        var w = device.Target.Width;
        var h = device.Target.Height;
        if (w == 0) { Console.WriteLine("save: nothing rendered yet"); return; }

        var pixels = new byte[w * h * 4];
        device.Readback(pixels);
        var info = new SkiaSharp.SKImageInfo(w, h, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul);
        using var bmp = new SkiaSharp.SKBitmap();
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
        Console.WriteLine($"saved {w}x{h} -> {path}");
    }

    /// <summary>
    /// Walks every body and every layer, waiting for each to settle and writing the frame.
    ///
    /// <para>Here because a screen grab of this window comes back white on this machine while
    /// the application is demonstrably drawing, so the only way to see twelve worlds is to have
    /// the sample show them to itself. It exercises exactly the path the picker does - the same
    /// ShowBody, the same fit, the same sources.</para>
    /// </summary>
    private async void Sweep(string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (var body in PlanetaryBodies.All)
        {
            foreach (var layer in body.Layers)
            {
                ShowBody(body, layer);
                // Long enough for the reprojection to fetch and build; it is doing real work.
                for (var i = 0; i < 60 && _map.Engine.LastFrame.TilesInFlight > 0 || i < 12; i++)
                    await Task.Delay(500);

                var name = $"{body.Name}-{layer.Label}".Replace(' ', '-').Replace('/', '-').ToLowerInvariant();
                var frame = _map.Engine.LastFrame;
                Console.WriteLine($"{body.Name,-10} {layer.Label,-26} drawn {frame.TilesDrawn,3}  " +
                                  $"in flight {frame.TilesInFlight}  names {_labels?.Count ?? 0}  " +
                                  $"{_map.Camera.GroundResolution / 1000:N1} km/px");
                SaveFrame(Path.Combine(directory, name + ".png"));
                Console.Out.Flush();
            }
        }
        Console.WriteLine("SWEEP DONE");
        Console.Out.Flush();
    }

    private void Tick()
    {
        var camera = _map.Camera;
        if (_fitWanted) FitWholeBody();
        _labels?.Update(camera, _body);

        var blend = camera.GlobeBlend;
        var ground = camera.GroundResolution;
        var scale = ground >= 1000 ? $"{ground / 1000:N1} km/px" : $"{ground:N0} m/px";
        var place = blend >= 1.0
            ? "whole body"
            : $"{Math.Abs(LatitudeNow()):F1}\u00b0{(LatitudeNow() >= 0 ? 'N' : 'S')} "
              + $"{Math.Abs(LongitudeNow()):F1}\u00b0{(LongitudeNow() >= 0 ? 'E' : 'W')}";

        // Whether the backend came up at all, said plainly. A Vulkan control that cannot get a
        // device draws nothing and the window is simply blank, which looks exactly like a map
        // that has not loaded - so the one thing that tells them apart belongs on screen.
        var backend = _map.Unavailable is { } why
            ? $"  VULKAN UNAVAILABLE: {why}"
            : _map.PresentFailures > 0 ? $"  present failures {_map.PresentFailures}" : "";

        _status.Text =
            $"{_body.Name.ToUpperInvariant()}   r {_body.RadiusMetres / 1000:N0} km   "
            + $"{scale}   {place}   globe {blend:F2}   "
            + $"names {_labels?.Count ?? 0}   tiles {_map.Engine.LastFrame.TilesDrawn} drawn, {_map.Engine.LastFrame.TilesInFlight} in flight"
            + $"   frames {_map.PresentedFrames}{backend}";
    }

    private double LongitudeNow() => _map.Camera.CenterX / GlobeOptions.EarthRadiusMetres * 180.0 / Math.PI;

    private double LatitudeNow() => Terrain.MercatorElevation.LatitudeDegrees(_map.Camera.CenterY);
}
