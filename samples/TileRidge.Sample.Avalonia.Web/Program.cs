using Avalonia.Threading;
using Avalonia;
using Avalonia.Browser;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using TileRidge.Camera;
using TileRidge.Terrain;
using TileRidge.Tiles;
using TileRidge.Samples;
using TileRidge.Web;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        // The map first: it owns its own canvas, because Avalonia's browser backend does not give
        // a custom control a WebGL context (docs/web-spikes.md). Avalonia then renders its UI
        // beside it, in the same page, from the same WebAssembly module.
        var view = await TileRidgeView.CreateAsync("tileridge");
        if (view is null)
        {
            Console.Error.WriteLine("TileRidge: this browser has no WebGL2.");
            return;
        }
        view.UseDefaultSources();
        view.GoTo(centerX: -13554253, centerY: 5912730, resolution: 24, pitch: 55);
        view.Camera.MaxPitch = MapCamera.PitchCeiling;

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
    internal static TileRidgeView? View;

    public ControlPanel()
    {
        Background = new SolidColorBrush(Color.Parse("#1b1e24"));
        var map = View!;
        var engine = map.Engine;

        var panel = new StackPanel { Margin = new Thickness(14), Spacing = 6, Width = 360 };

        panel.Children.Add(Header("TileRidge"));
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

        // ---- the globe, and the lights on its night side ----
        panel.Children.Add(Header("Globe"));
        var globeCheck = new CheckBox { Content = "Curve the ground when zoomed out", Foreground = Brushes.White };
        ToolTip.SetTip(globeCheck, UiText.GlobeTip);
        var globeFit = new Button { Content = "Show the whole planet" };
        ToolTip.SetTip(globeFit, UiText.GlobeFitTip);
        globeCheck.IsCheckedChanged += (_, _) =>
        {
            engine.Globe.Enabled = globeCheck.IsChecked == true;
            engine.InvalidateNow();
        };
        globeFit.Click += (_, _) =>
        {
            globeCheck.IsChecked = true;
            var cam = engine.Camera;
            cam.Resolution = 2 * 6378137.0 * TileRidge.Terrain.MercatorElevation.UnitsPerMetre(cam.CenterY)
                           / (Math.Max(cam.Height, 1) * 0.8);
            // Tilt left alone: the globe levels the view itself and gives the tilt back on the way in.
            engine.InvalidateNow();
        };
        panel.Children.Add(globeCheck);
        panel.Children.Add(globeFit);

        var cityLights = new CheckBox { Content = "City lights at night", Foreground = Brushes.White };
        ToolTip.SetTip(cityLights, UiText.NightLightsTip);
        cityLights.IsCheckedChanged += (_, _) =>
        {
            if (cityLights.IsChecked == true)
            {
                engine.SetNightLightsSource(TileRidge.Tiles.Basemaps.NasaBlackMarble(Basemaps.DefaultUserAgent));
                engine.NightLightsOpacity = 1f;
                // No night anywhere with a fixed light, so the lights would never show.
                sunCheck.IsChecked = true;
            }
            else
            {
                engine.NightLightsOpacity = 0f;
                engine.SetNightLightsSource(null);
            }
            engine.InvalidateNow();
        };
        panel.Children.Add(cityLights);
        panel.Children.Add(Note("NASA's Black Marble, over the dark side of the world. "
                              + TileRidge.Tiles.Basemaps.NasaBlackMarbleAttribution));

        panel.Children.Add(Header("Sky"));
        var skyCheck = new CheckBox { Content = "Atmosphere", Foreground = Brushes.White };
        var skyNote = Note("Off. Tilts the view up to show it: the horizon only comes into frame past about 67 degrees.");
        var skyHazeNote = Note("Haze 1.0");
        var skyHaze = new Slider { Minimum = 0.2, Maximum = 4, Value = 1 };
        skyCheck.IsCheckedChanged += (_, _) =>
        {
            engine.Sky.Enabled = skyCheck.IsChecked == true;
            if (engine.Sky.Enabled && engine.Camera.Pitch < 72) engine.SetPitch(72);
            skyNote.Text = engine.Sky.Enabled
                ? "On \u2014 Rayleigh and Mie scattering, reflected in glass too."
                : "Off. Tilts the view up to show it: the horizon only comes into frame past about 67 degrees.";
            engine.InvalidateNow();
        };
        skyHaze.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            engine.Sky.Haze = skyHaze.Value;
            skyHazeNote.Text = $"Haze {skyHaze.Value:F1}";
        };
        panel.Children.Add(skyCheck);
        panel.Children.Add(skyNote);
        panel.Children.Add(skyHazeNote);
        panel.Children.Add(skyHaze);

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
                var source = await TileRidge.Tiles.BuildingSources.OpenFreeMapAsync();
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

        // Trees come out of the same tiles the buildings do, so they belong with them.
        var plantTrees = new CheckBox { Content = "Plant trees", Foreground = Brushes.White };
        plantTrees.IsCheckedChanged += (_, _) => engine.Trees.Enabled = plantTrees.IsChecked == true;
        panel.Children.Add(plantTrees);

        panel.Children.Add(Header("Markers"));
        var markerNote = Note("Markers off");
        var markers = new CheckBox { Content = "Show pins", Foreground = Brushes.White };
        markers.IsCheckedChanged += (_, _) =>
        {
            engine.Markers.Clear();
            if (markers.IsChecked == true)
            {
                engine.Markers.AddRange(TileRidge.Samples.DemoMarkers.For(engine.Camera));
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
        var autoBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var label in new[] { "Settings: mine", "Settings: balanced", "Settings: quality" })
            autoBox.Items.Add(label);
        autoBox.SelectedIndex = 0;

        // Set while the controls are being written from the engine, so that showing what the
        // preset chose does not read as the user choosing it and send it straight back.
        var writingBack = false;

        void ApplyGpu()
        {
            if (writingBack) return;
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
        autoBox.SelectionChanged += (_, _) =>
            engine.AutoConfigureGpu = autoBox.SelectedIndex switch
            {
                1 => TileRidge.Gl.GpuPreset.Balanced,
                2 => TileRidge.Gl.GpuPreset.Quality,
                _ => TileRidge.Gl.GpuPreset.Off,
            };
        // The preset writes over the settings without touching a control, so the controls have
        // to be told, or they would show stale numbers and undo it on the next slider move.
        engine.GpuPresetApplied += _ => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            writingBack = true;
            try
            {
                msaaBox.SelectedIndex = engine.Gpu.Multisampling switch { 2 => 1, 4 => 2, 8 => 3, 16 => 4, _ => 0 };
                anisoSlider.Value = engine.Gpu.Anisotropy;
                gpuTiming.IsChecked = engine.Gpu.GpuTiming;
                anisoLabel.Text = $"Anisotropy {engine.Gpu.Anisotropy:F0}x";
                gpuNote.Text = engine.GpuFeatures.ToString();
            }
            finally { writingBack = false; }
        });

        panel.Children.Add(autoBox);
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

        // The basemaps, from the one list every head shares. No disk to cache to in a browser,
        // so each source is used as the catalogue builds it; what comes from the catalogue is
        // which basemaps there are, what they are called, what has to be credited and how hard
        // to shade the ground under each one.
        var basemaps = BasemapCatalog.All
            .Select(c => (c.Label, Make: (Func<ITileByteSource>)(() => c.Make(Basemaps.DefaultUserAgent)),
                          c.Shade, c.Attribution))
            .ToArray();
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
                text += "  |  " + TileRidge.Tiles.BuildingSources.OpenFreeMapAttribution;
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

        // Explicit rather than left to the default: the column is longer than the browser
        // window, and a scroll bar that only appears when the layout happens to ask for one is
        // how the bottom of a panel goes missing.
        Content = new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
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
