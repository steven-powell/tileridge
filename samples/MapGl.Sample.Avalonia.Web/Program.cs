using Avalonia.Threading;
using Avalonia;
using Avalonia.Browser;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using MapGl.Camera;
using MapGl.Terrain;
using MapGl.Tiles;
using MapGl.Web;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        // The map first: it owns its own canvas, because Avalonia's browser backend does not give
        // a custom control a WebGL context (docs/web-spikes.md). Avalonia then renders its UI
        // beside it, in the same page, from the same WebAssembly module.
        var view = await MapGlView.CreateAsync("mapgl");
        if (view is null)
        {
            Console.Error.WriteLine("MapGl: this browser has no WebGL2.");
            return;
        }
        view.UseDefaultSources();
        view.GoTo(centerX: -13554253, centerY: 5912730, resolution: 24, pitch: 55);
        view.Camera.MaxPitch = 65;

        // Fetched after the map is already drawing, so the page is useful immediately.
        await view.LoadCityAsync("cities/amsterdam.json");

        ControlPanel.View = view;
        await AppBuilder.Configure<PanelApp>().StartBrowserAppAsync("avalonia-panel");
    }
}

public class PanelApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is ISingleViewApplicationLifetime single)
            single.MainView = new ControlPanel();
        base.OnFrameworkInitializationCompleted();
    }
}

/// <summary>Ordinary Avalonia controls, compiled to WebAssembly, driving the WebGL map next door.</summary>
public class ControlPanel : UserControl
{
    internal static MapGlView? View;

    public ControlPanel()
    {
        Background = new SolidColorBrush(Color.Parse("#1b1e24"));
        var map = View!;
        var engine = map.Engine;

        var panel = new StackPanel { Margin = new Thickness(14), Spacing = 6, Width = 360 };

        panel.Children.Add(Header("MapGl"));
        panel.Children.Add(Note("Avalonia running on WebAssembly, driving a WebGL2 map in the same page."));

        panel.Children.Add(Header("Perspective"));
        var perspectives = new WrapPanel();
        foreach (var (label, p) in new (string, MapPerspective)[]
                 { ("2D", MapPerspective.TopDown2D), ("30°", MapPerspective.Tilted30),
                   ("45°", MapPerspective.Tilted45), ("60°", MapPerspective.Tilted60) })
        {
            var b = new Button { Content = label, Margin = new Thickness(0, 0, 6, 6) };
            b.Click += (_, _) => engine.SetPerspective(p);
            perspectives.Children.Add(b);
        }
        panel.Children.Add(perspectives);

        panel.Children.Add(Header("Go to"));
        var places = new WrapPanel();
        foreach (var place in NotablePlaces.All)
        {
            var b = new Button { Content = place.Name, Margin = new Thickness(0, 0, 6, 6) };
            var (px, py) = place.Center;
            var pres = place.Resolution;
            b.Click += (_, _) => map.GoTo(px, py, pres, engine.Camera.Pitch);
            places.Children.Add(b);
        }
        panel.Children.Add(places);

        // ---- the sun -------------------------------------------------------
        panel.Children.Add(Header("Sun"));
        var sunCheck = new CheckBox { Content = "Follow the real sun", Foreground = Brushes.White };
        var sunNote = Note("Drives the light from the time of day and where on the earth you are "
                         + "looking. On aerial imagery nothing changes by day — the difference "
                         + "shows at dawn and dusk.");
        var sunState = Note("");
        var sunSpeeds = new[] { 1.0, 4.0, 16.0, 64.0, 256.0 };
        var sunSpeed = new ComboBox();
        foreach (var sp in sunSpeeds) sunSpeed.Items.Add($"{sp:0}x");
        sunSpeed.SelectedIndex = 0;   // after the items: on an empty box this does nothing
        void ApplySun()
        {
            engine.Sun.TimeScale = sunSpeeds[Math.Clamp(sunSpeed.SelectedIndex, 0, sunSpeeds.Length - 1)];
            engine.Sun.Enabled = sunCheck.IsChecked == true;
            engine.InvalidateNow();
        }
        sunCheck.IsCheckedChanged += (_, _) => ApplySun();
        sunSpeed.SelectionChanged += (_, _) => ApplySun();
        var sunBack = new Button { Content = "-6h" };
        var sunForward = new Button { Content = "+6h", Margin = new Thickness(4, 0, 0, 0) };
        sunBack.Click += (_, _) => engine.Sun.SetTime(engine.Sun.Now.AddHours(-6));
        sunForward.Click += (_, _) => engine.Sun.SetTime(engine.Sun.Now.AddHours(6));
        panel.Children.Add(sunCheck);
        panel.Children.Add(sunNote);
        panel.Children.Add(sunSpeed);
        panel.Children.Add(new WrapPanel { Children = { sunBack, sunForward } });
        panel.Children.Add(sunState);

        // The clock advances on its own, so it has to be read rather than pushed.
        var sunTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        sunTimer.Tick += (_, _) => sunState.Text = engine.Sun.Enabled
            ? $"{engine.Sun.Now:yyyy-MM-dd HH:mm} UTC   daylight {engine.Daylight:F2}"
            : "";
        sunTimer.Start();

        panel.Children.Add(Header("Spin"));
        var spin = new CheckBox { Content = "Rotate the view", Foreground = Brushes.White };
        var spinNote = Note("12 deg/s");
        var spinRate = new Slider { Minimum = 2, Maximum = 60, Value = 12 };
        void ApplySpin()
        {
            engine.SpinDegreesPerSecond = spin.IsChecked == true ? spinRate.Value : 0;
            spinNote.Text = $"{spinRate.Value:F0} deg/s";
            engine.InvalidateNow();
        }
        spin.IsCheckedChanged += (_, _) => ApplySpin();
        spinRate.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplySpin(); };
        panel.Children.Add(spin);
        panel.Children.Add(spinNote);
        panel.Children.Add(spinRate);

        panel.Children.Add(Header("World buildings"));
        // The credit line is built further down, with the basemap table it reads; this is a
        // forward handle so turning the buildings on can refresh it.
        Action? refreshAttribution = null;
        var worldNote = Note("Off");
        var worldBuildings = new CheckBox { Content = "Stream 3D buildings", Foreground = Brushes.White };
        var worldLoading = false;
        worldBuildings.IsCheckedChanged += async (_, _) =>
        {
            if (worldBuildings.IsChecked != true)
            {
                engine.SetBuildingSource(null);
                worldNote.Text = "Off";
                refreshAttribution?.Invoke();
                return;
            }
            if (worldLoading) return;
            worldLoading = true;
            worldNote.Text = "Resolving tile URL\u2026";
            try
            {
                var source = await MapGl.Tiles.BuildingSources.OpenFreeMapAsync();
                if (source is null)
                {
                    worldNote.Text = "OpenFreeMap would not answer";
                    worldBuildings.IsChecked = false;
                    return;
                }
                engine.SetBuildingSource(source);
                worldNote.Text = "On \u2014 zoom in to a city";
                refreshAttribution?.Invoke();
            }
            finally { worldLoading = false; }
        };
        panel.Children.Add(worldBuildings);
        panel.Children.Add(worldNote);

        panel.Children.Add(Header("Markers"));
        var markerNote = Note("Markers off");
        var markers = new CheckBox { Content = "Show pins", Foreground = Brushes.White };
        markers.IsCheckedChanged += (_, _) =>
        {
            engine.Markers.Clear();
            if (markers.IsChecked == true)
            {
                engine.Markers.AddRange(MapGl.Samples.DemoMarkers.For(engine.Camera));
                markerNote.Text = $"{engine.Markers.Count} pins \u2014 click one";
            }
            else markerNote.Text = "Markers off";
            engine.InvalidateNow();
        };
        engine.MarkerClicked += marker =>
            markerNote.Text = $"Clicked: {marker.Id ?? "(unnamed)"}"
                            + (marker.GroundMetres is { } gm ? $" at {gm:F0} m" : "");
        panel.Children.Add(markers);
        panel.Children.Add(markerNote);

        var city = engine.Scene;
        if (city is not null)
        {
            panel.Children.Add(Header("City"));
            panel.Children.Add(Note($"{city.Name}: {city.BuildingCount} buildings, " +
                                    $"{city.CarCount} cars, {city.WalkerCount} on foot"));
            var traffic = new CheckBox { Content = "Traffic and people", IsChecked = true, Foreground = Brushes.White };
            traffic.IsCheckedChanged += (_, _) =>
            {
                engine.ShowMovers = traffic.IsChecked == true;
                engine.InvalidateNow();
            };
            panel.Children.Add(traffic);
        }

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

        // ---- optional graphics-card features ----------------------------------
        //
        // The same switches as the desktop samples, so the difference between a WebGL2 context
        // and the desktop driver shows up as a reported reason rather than as a dead control.
        panel.Children.Add(Header("Graphics card"));
        var gpuNote = Note("");
        var msaaBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var label in new[] { "No antialiasing", "2x", "4x", "8x", "16x" }) msaaBox.Items.Add(label);
        msaaBox.SelectedIndex = 0;   // after the items: set before them, it does not take

        var anisoLabel = Note("Anisotropy 8x");
        var anisoSlider = new Slider { Minimum = 1, Maximum = 16, Value = 8 };
        var gpuTiming = new CheckBox { Content = "Measure GPU time", Foreground = Brushes.White };

        void ApplyGpu()
        {
            engine.Gpu.Multisampling = msaaBox.SelectedIndex switch { 1 => 2, 2 => 4, 3 => 8, 4 => 16, _ => 0 };
            engine.Gpu.Anisotropy = (float)anisoSlider.Value;
            engine.Gpu.GpuTiming = gpuTiming.IsChecked == true;
            anisoLabel.Text = $"Anisotropy {anisoSlider.Value:F0}x";
            // Read back on the next frame: the backend is what decides whether this browser can
            // honour the request, and it has not seen the change yet.
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => gpuNote.Text = engine.GpuFeatures.ToString(),
                Avalonia.Threading.DispatcherPriority.Background);
        }
        msaaBox.SelectionChanged += (_, _) => ApplyGpu();
        anisoSlider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplyGpu(); };
        gpuTiming.IsCheckedChanged += (_, _) => ApplyGpu();

        panel.Children.Add(msaaBox);
        panel.Children.Add(anisoLabel);
        panel.Children.Add(anisoSlider);
        panel.Children.Add(gpuTiming);
        panel.Children.Add(gpuNote);

        panel.Children.Add(Header("Relief shading"));
        var shadeLabel = Note("Strength 0%");
        var shade = new Slider { Minimum = 0, Maximum = 1, Value = 0 };
        shade.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            engine.HillshadeStrength = shade.Value;
            shadeLabel.Text = $"Strength {shade.Value * 100:F0}%";
        };
        panel.Children.Add(shadeLabel);
        panel.Children.Add(shade);

        panel.Children.Add(Header("Layers"));
        // Off by default: the startup basemap is free, and the only global labels layer
        // available is Esri's.
        var roads = new CheckBox { Content = "Roads and labels (Esri)", IsChecked = false, Foreground = Brushes.White };
        roads.IsCheckedChanged += (_, _) =>
        {
            if (roads.IsChecked == true) engine.SetOverlaySource(Basemaps.EsriWorldTransportation());
            else engine.ClearOverlaySource();
        };
        panel.Children.Add(roads);

        var basemaps = new (string Label, Func<ITileByteSource> Make, double Shade, string Attribution)[]
        {
            // Free sources first, and the default. Esri stays selectable.
            ("Sentinel-2 aerial · world · free", () => Basemaps.Sentinel2Cloudless(), 0.0,
                Basemaps.Sentinel2CloudlessAttribution),
            ("OpenStreetMap · world · free", () => MapGl.Interop.MapsuiInterop.OpenStreetMapSource(), 0.7,
                "(c) OpenStreetMap contributors"),
            ("Canada NRCan · Canada · free", () => Basemaps.CanadaBaseMap(), 0.5,
                Basemaps.CanadaBaseMapAttribution),
            ("USGS Topo · US, z12 world · free", () => Basemaps.UsgsTopo(), 0.6, Basemaps.UsgsTopoAttribution),
            ("Esri aerial · world · Esri terms", () => Basemaps.EsriWorldImagery(), 0.0, Basemaps.EsriWorldImageryAttribution),
        };
        var index = 0;

        // Attribution is a licence condition for the default imagery, not decoration, so it is
        // on screen from the first frame rather than only after a basemap is chosen.
        var attribution = new TextBlock
        {
            Foreground = Brushes.LightGray,
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
            Text = basemaps[0].Attribution + "  |  Elevation: AWS Terrain Tiles",
        };

        panel.Children.Add(Header("Basemap"));
        var basemapNames = new string[basemaps.Length];
        for (int i = 0; i < basemaps.Length; i++) basemapNames[i] = basemaps[i].Label;
        var basemapBox = new ComboBox
        {
            ItemsSource = basemapNames,
            SelectedIndex = 0,
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        basemapBox.SelectionChanged += (_, _) =>
        {
            if (basemapBox.SelectedIndex < 0 || basemapBox.SelectedIndex == index) return;
            index = basemapBox.SelectedIndex;
            engine.SetTileSource(basemaps[index].Make());
            shade.Value = basemaps[index].Shade;
            SetAttribution();
        };
        void SetAttribution()
        {
            var text = basemaps[index].Attribution + "  |  Elevation: AWS Terrain Tiles";
            // Required whenever the streamed buildings are on screen: the footprints are
            // OpenStreetMap's, under ODbL, served by OpenFreeMap.
            if (engine.BuildingTiles.HasSource)
                text += "  |  " + MapGl.Tiles.BuildingSources.OpenFreeMapAttribution;
            attribution.Text = text;
        }

        refreshAttribution = SetAttribution;

        // The map is a separate canvas outside Avalonia, so there is no map control to focus.
        // Taking focus off the list is still worth it: left on it, the arrow keys would keep
        // stepping the basemap. A StackPanel is not focusable by default, so Focus() would
        // return false and change nothing — hence Focusable here.
        panel.Focusable = true;
        basemapBox.DropDownClosed += (_, _) => panel.Focus();
        panel.Children.Add(basemapBox);
        panel.Children.Add(attribution);

        Content = new ScrollViewer { Content = panel };
    }

    private static TextBlock Header(string text) => new()
    {
        Text = text, Foreground = Brushes.White, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 10, 0, 2)
    };

    private static TextBlock Note(string text) => new()
    {
        Text = text, Foreground = Brushes.Gainsboro, FontSize = 11, TextWrapping = TextWrapping.Wrap
    };
}
