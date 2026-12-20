using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MapGl.Avalonia;
using System.IO;
using MapGl.Camera;
using MapGl.Scene;
using MapGl.Interop;
using MapGl.Terrain;
using MapGl.Tiles;

namespace MapGl.Samples;

/// <summary>
/// The sample's whole control panel, built against <see cref="IMapGlView"/> so that the OpenGL
/// and Vulkan samples share one copy of it.
///
/// A second copy would drift. It already has once in this project: the WPF sample's basemap
/// switch lost the roads overlay because the two copies were edited separately, and nothing
/// noticed until someone looked at the map.
/// </summary>
public sealed class MapSamplePanel
{
    private readonly IMapGlView _map;
    private bool _loggedDepth;
    private readonly TextBlock _stats = new() { Foreground = Brushes.White, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
    private readonly TextBlock _attribution = new() { Foreground = Brushes.LightGray, FontSize = 10, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _glInfo = new() { Foreground = Brushes.LightGreen, FontFamily = new FontFamily("Consolas"), FontSize = 11, TextWrapping = TextWrapping.Wrap };

    /// <summary>
    /// The disk caches this sample created, kept so the status line can show whether caching is
    /// actually doing anything. A cache that silently does nothing looks exactly like one that
    /// works, which is the failure mode worth making visible.
    /// </summary>
    private readonly List<DiskTileCache> _caches = new();

    /// <summary>
    /// Wraps a source so its tiles survive between runs.
    ///
    /// Not every source may be cached. OpenStreetMap's tile usage policy asks clients to cache,
    /// and the AWS Terrain Tiles are open data. Esri's ArcGIS Online terms run the other way:
    /// they allow only temporary caching while connected and bar harvesting basemap tiles outside
    /// Esri's own content packages, so the Esri sources here are deliberately left uncached.
    /// </summary>
    /// <remarks>
    /// Lifetimes differ by source. OpenStreetMap is edited continuously, so its tiles are given 30
    /// days rather than kept forever; the elevation set is revised every few years and is left
    /// indefinite. BruTile does not surface the response headers, so the server's own Expires and
    /// Cache-Control cannot be honoured directly and a conservative fixed lifetime stands in.
    /// </remarks>
    private readonly Dictionary<string, DiskTileCache> _cacheByName = new(StringComparer.Ordinal);

    private ITileByteSource Cached(ITileByteSource source, TimeSpan? expiry = null)
    {
        // One cache object per source, reused across basemap swaps. Making a fresh one each swap
        // would work, but its counters would restart at zero while the status line kept reporting
        // the first one, so caching would silently appear to stop.
        if (_cacheByName.TryGetValue(source.Name, out var existing))
            return new CachingTileByteSource(source, existing);

        var wrapped = source.WithDiskCache(expiry: expiry);
        if (wrapped is not CachingTileByteSource c) return wrapped;   // in a browser: unchanged
        _cacheByName[source.Name] = c.Cache;
        _caches.Add(c.Cache);
        return c;
    }

    private string CacheStatus()
    {
        if (_caches.Count == 0) return "cache off";
        if (_caches.TrueForAll(c => !c.IsUsable)) return "cache unusable";
        long h = 0, m = 0, w = 0, e = 0;
        foreach (var c in _caches) { h += c.Hits; m += c.Misses; w += c.Writes; e += c.Errors; }
        return e > 0 ? $"cache {h}h {m}m {w}w {e}!" : $"cache {h}h {m}m {w}w";
    }

    public MapSamplePanel(IMapGlView map) => _map = map;

    /// <summary>
    /// Builds the panel and lays it over the map. The host supplies the window around it, and
    /// anything only one backend has.
    /// </summary>
    /// <param name="start">Optional "x,y,resolution[,pitch]" in EPSG:3857, from the command line.</param>
    /// <param name="basemap">Optional basemap index, so a start state can be chosen without clicking.</param>
    /// <param name="shade">Optional relief shading strength, overriding the basemap's own default.</param>
    /// <param name="extraSections">Sections only one host has, added before the readouts.</param>
    public Control Build(string? start = null, string? basemap = null, string? shade = null,
                         IEnumerable<Control>? extraSections = null)
    {
        // Made first because the detach button and the key handler both need it, long before
        // its children exist.
        var root = new Grid();

        // Mount Rainier, where the 3D ground is actually visible. "Amsterdam" is one click away.
        _map.Camera.CenterX = -13554253;
        _map.Camera.CenterY = 5912730;
        _map.Camera.Resolution = 24;
        _map.Camera.Pitch = 55;
        _map.Camera.MaxPitch = 65;
        if (start is not null)
        {
            var f = start.Split(',');
            if (f.Length >= 3
                && double.TryParse(f[0], System.Globalization.CultureInfo.InvariantCulture, out var sx)
                && double.TryParse(f[1], System.Globalization.CultureInfo.InvariantCulture, out var sy)
                && double.TryParse(f[2], System.Globalization.CultureInfo.InvariantCulture, out var sr))
            {
                _map.Camera.CenterX = sx;
                _map.Camera.CenterY = sy;
                _map.Camera.Resolution = sr;
                if (f.Length >= 4 && double.TryParse(f[3], System.Globalization.CultureInfo.InvariantCulture, out var sp))
                    _map.Camera.Pitch = Math.Clamp(sp, 0, _map.Camera.MaxPitch);
            }
        }
        const string userAgent = "MapGl-Sample/0.1 (+https://github.com/unknown/mapgl)";
        // Aerial photography by default — it is what makes the 3D ground read as real terrain.
        _map.SetTileSource(Cached(Basemaps.Sentinel2Cloudless(userAgent)));
        // No overlay by default: the startup basemap is free, and the only global labels
// layer available is Esri's. Tick "Roads and labels" to turn one on.
        // Elevation from the public AWS Terrain Tiles set; see the README for attribution.
        _map.Engine.SetTerrainSource(Cached(TerrainSource.AwsTerrarium(userAgent)));

        var pitchSlider = new Slider { Minimum = 0, Maximum = 65, Value = 0, Width = 180 };
        pitchSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty)
                _map.Engine.SetPitch(pitchSlider.Value);
        };

        var bearingSlider = new Slider { Minimum = 0, Maximum = 360, Value = 0, Width = 180 };
        bearingSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty)
                _map.Engine.SetBearing(bearingSlider.Value);
        };

        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 6,
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(190, 20, 24, 30)),
            Width = 300
        };
        panel.Children.Add(Header("Perspective"));

        var buttons = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var (label, p) in new (string, MapPerspective)[]
                 {
                     ("2D", MapPerspective.TopDown2D),
                     ("Persp 0°", MapPerspective.TopDownPerspective),
                     ("30°", MapPerspective.Tilted30),
                     ("45°", MapPerspective.Tilted45),
                     ("60°", MapPerspective.Tilted60),
                 })
        {
            var btn = new Button { Content = label, Margin = new Thickness(0, 0, 6, 6) };
            var perspective = p;
            btn.Click += (_, _) =>
            {
                _map.SetPerspective(perspective);
                pitchSlider.Value = perspective.Settings().Pitch;
                _map.FocusMap();
            };
            buttons.Children.Add(btn);
        }
        panel.Children.Add(buttons);

        panel.Children.Add(Header("Pitch"));
        panel.Children.Add(pitchSlider);
        panel.Children.Add(Header("Bearing"));
        panel.Children.Add(bearingSlider);
        // ---- terrain ----
        panel.Children.Add(Header("Terrain"));

        var terrainCheck = new CheckBox { Content = "3D ground  (T)", IsChecked = true, Foreground = Brushes.White };
        var exagLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "Exaggeration 1.0x" };
        var exagSlider = new Slider { Minimum = 0, Maximum = 3, Value = 1, Width = 180 };

        void ApplyTerrain()
        {
            _map.Engine.SetTerrainEnabled(terrainCheck.IsChecked == true);
            _map.Engine.TerrainOptions.Exaggeration = exagSlider.Value;
            exagLabel.Text = $"Exaggeration {exagSlider.Value:F1}x";
        }
        terrainCheck.IsCheckedChanged += (_, _) => ApplyTerrain();
        exagSlider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplyTerrain(); };

        panel.Children.Add(terrainCheck);
        panel.Children.Add(exagLabel);
        panel.Children.Add(exagSlider);

        var places = new WrapPanel();
        foreach (var place in NotablePlaces.All)
        {
            var btn = new Button { Content = place.Name, Margin = new Thickness(0, 0, 6, 6) };
            var (px, py) = place.Center;
            var pres = place.Resolution;
            btn.Click += (_, _) =>
            {
                _map.Camera.CenterX = px; _map.Camera.CenterY = py; _map.Camera.Resolution = pres;
                // Deliberately NOT ClearCache(): throwing the textures away guarantees a black
                // screen on every jump, and makes coming back to a place as slow as the first
                // visit. The cache is bounded by its own eviction.
                _map.Engine.InvalidateNow();
                _map.FocusMap();
            };
            places.Children.Add(btn);
        }
        panel.Children.Add(Header("Go to"));
        panel.Children.Add(places);

        // These two exercise paths that are easy to get wrong: swapping the source touches the GL
        // texture cache from the UI thread, and detaching used to dispose the engine for good.
        // Declared before the basemap swapper, which reads them when it switches basemap.
        // The baked district of buildings and streets. It ships beside the executable, and the
        // sample works perfectly well without it: everything city-related simply stays hidden.
        var cityFile = Path.Combine(AppContext.BaseDirectory, "cities", "amsterdam.json");
        _map.Engine.Scene = CityScene.TryLoad(cityFile);
        var city = _map.Engine.Scene;

        var trafficCheck = new CheckBox
        {
            Content = "Traffic and people  (C)",
            IsChecked = true,
            Foreground = Brushes.White,
            IsEnabled = city is not null,
        };
        trafficCheck.IsCheckedChanged += (_, _) =>
        {
            _map.Engine.ShowMovers = trafficCheck.IsChecked == true;
            _map.Engine.InvalidateNow();
        };
        if (city is not null)
        {
            panel.Children.Add(Header("City"));
            panel.Children.Add(new TextBlock
            {
                Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(0, 0, 0, 4),
                Text = $"{city.Name}: {city.BuildingCount} buildings, " +
                       $"{city.CarCount} cars, {city.WalkerCount} on foot\n" +
                       "Press \"Amsterdam 3D\" above to fly there.",
            });
            panel.Children.Add(trafficCheck);
        }

        // ---- streamed 3D buildings -----------------------------------------
        // The attribution builder is declared further down, with the basemap table it reads;
        // this is a forward handle so turning the buildings on can refresh the credit line.
        Action? refreshAttribution = null;
        var worldBuildingsLabel = new TextBlock
        {
            Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(0, 0, 0, 4),
            TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
            Text = "Off. Footprints from OpenFreeMap, anywhere in the world.",
        };
        var worldBuildings = new CheckBox { Content = "World buildings  (B)", IsChecked = false, Foreground = Brushes.White };
        var buildingSourceLoading = false;

        async Task ApplyWorldBuildings()
        {
            var engine = _map.Engine;
            if (worldBuildings.IsChecked != true)
            {
                engine.SetBuildingSource(null);
                worldBuildingsLabel.Text = "Off. Footprints from OpenFreeMap, anywhere in the world.";
                refreshAttribution?.Invoke();
                return;
            }
            if (buildingSourceLoading) return;
            buildingSourceLoading = true;
            worldBuildingsLabel.Text = "Resolving the tile URL\u2026";
            try
            {
                // The URL carries a planet-build stamp and has to be read from the TileJSON; see
                // BuildingSources.OpenFreeMapAsync for why it cannot be written down.
                var source = await BuildingSources.OpenFreeMapAsync();
                if (source is null)
                {
                    worldBuildingsLabel.Text = "OpenFreeMap would not answer; try again later.";
                    worldBuildings.IsChecked = false;
                    return;
                }
                engine.SetBuildingSource(source);
                worldBuildingsLabel.Text = "On. Zoom in to a city to see them.";
                refreshAttribution?.Invoke();
            }
            finally { buildingSourceLoading = false; }
        }

        worldBuildings.IsCheckedChanged += async (_, _) => await ApplyWorldBuildings();

        panel.Children.Add(Header("World buildings"));
        panel.Children.Add(worldBuildings);
        panel.Children.Add(worldBuildingsLabel);

        // ---- markers -------------------------------------------------------
        var markerLabel = new TextBlock
        {
            Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(0, 0, 0, 4),
            TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
            Text = "Off. Pins stand on the terrain; click one.",
        };
        var markerCheck = new CheckBox { Content = "Markers  (M)", IsChecked = false, Foreground = Brushes.White };

        void ApplyMarkers()
        {
            var engine = _map.Engine;
            engine.Markers.Clear();
            if (markerCheck.IsChecked == true)
            {
                engine.Markers.AddRange(MapGl.Samples.DemoMarkers.For(engine.Camera));
                markerLabel.Text = $"{engine.Markers.Count} pins. Click one.";
            }
            else markerLabel.Text = "Off. Pins stand on the terrain; click one.";
            engine.InvalidateNow();
        }

        markerCheck.IsCheckedChanged += (_, _) => ApplyMarkers();
        _map.Engine.MarkerClicked += marker =>
            markerLabel.Text = $"Clicked: {marker.Id ?? "(unnamed)"}"
                             + (marker.GroundMetres is { } gm ? $"  at {gm:F0} m" : "");

        panel.Children.Add(Header("Markers"));
        panel.Children.Add(markerCheck);
        panel.Children.Add(markerLabel);

        // ---- optional graphics-card features ----------------------------------
        //
        // Grouped and labelled with what actually happened, because this context may not be able
        // to honour a request: Avalonia reaches the card through ANGLE and Direct3D 11, which
        // offers a different set from the desktop driver WPF gets.
        var msaaBox = new ComboBox { Width = 180 };
        foreach (var label in new[] { "No antialiasing", "2x", "4x", "8x", "16x" }) msaaBox.Items.Add(label);
        msaaBox.SelectedIndex = 0;   // after the items: set before them, it does not take

        var anisoSlider = new Slider { Minimum = 1, Maximum = 16, Value = 8, Width = 180 };
        var anisoLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "Anisotropy 8x" };
        var gpuTimeCheck = new CheckBox { Content = "Measure GPU time  (G)", IsChecked = false, Foreground = Brushes.White };
        var vramCheck = new CheckBox { Content = "Size caches from VRAM", IsChecked = false, Foreground = Brushes.White };
        var gpuStatus = new TextBlock
        {
            Foreground = Brushes.LightGreen, FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Text = "", Margin = new Thickness(0, 2, 0, 0),
        };

        void ApplyGpu()
        {
            _map.Engine.Gpu.Multisampling = msaaBox.SelectedIndex switch { 1 => 2, 2 => 4, 3 => 8, 4 => 16, _ => 0 };
            _map.Engine.Gpu.Anisotropy = (float)anisoSlider.Value;
            _map.Engine.Gpu.GpuTiming = gpuTimeCheck.IsChecked == true;
            _map.Engine.Gpu.SizeCachesFromVideoMemory = vramCheck.IsChecked == true;
            anisoLabel.Text = $"Anisotropy {anisoSlider.Value:F0}x";
        }
        msaaBox.SelectionChanged += (_, _) => ApplyGpu();
        anisoSlider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplyGpu(); };
        gpuTimeCheck.IsCheckedChanged += (_, _) => ApplyGpu();
        vramCheck.IsCheckedChanged += (_, _) => ApplyGpu();

        panel.Children.Add(Header("Graphics card"));
        panel.Children.Add(msaaBox);
        panel.Children.Add(anisoLabel);
        panel.Children.Add(anisoSlider);
        panel.Children.Add(gpuTimeCheck);
        panel.Children.Add(vramCheck);
        panel.Children.Add(gpuStatus);

        var shadeCheck = new CheckBox { Content = "Hillshade  (H)", IsChecked = true, Foreground = Brushes.White };
        var shadeSlider = new Slider { Minimum = 0, Maximum = 1, Value = 0, Width = 180 };
        var shadeLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "Strength 0%" };
        var lightSlider = new Slider { Minimum = 0, Maximum = 360, Value = 315, Width = 180 };
        var lightLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "Light from 315° (NW)" };
        var roadsCheck = new CheckBox { Content = "Roads and labels  (O)", IsChecked = false, Foreground = Brushes.White };

        // Factories, not instances: see SwapSource.
        // Shading strength travels with the basemap: aerial photography already carries the
        // sun's own shadows, so shading it again double-darkens every slope. The flat-coloured
        // basemaps carry no lighting at all, and gain the most.
        var basemaps = new (string Label, Func<ITileByteSource> Make, string Attribution, double Shade,
            Func<ITileByteSource>? Overlay, string OverlayAttribution, bool OverlayIsFree)[]
        {
            // Free sources first, and the default. Each carries its own labels overlay where a
            // free one exists: NRCan ships Canadian lettering as a separate service on the same
            // quadtree, which is exactly what the overlay slot wants. Esri stays selectable, but
            // nothing reaches it unless you pick it.
            ("Sentinel-2 aerial · world · free",
                () => Cached(Basemaps.Sentinel2Cloudless(userAgent)),
                Basemaps.Sentinel2CloudlessAttribution, 0.0,
                (Func<ITileByteSource>?)(() => Basemaps.EsriWorldTransportation(userAgent)),
                Basemaps.EsriWorldTransportationAttribution, false),
            ("OpenStreetMap · world · free",
                () => Cached(MapsuiInterop.OpenStreetMapSource(userAgent), TimeSpan.FromDays(30)),
                "(c) OpenStreetMap contributors", 0.7, null, "", false),
            ("Canada NRCan · Canada · free",
                () => Cached(Basemaps.CanadaBaseMap(userAgent), TimeSpan.FromDays(30)),
                Basemaps.CanadaBaseMapAttribution, 0.5,
                () => Cached(Basemaps.CanadaBaseMapLabels(userAgent), TimeSpan.FromDays(30)),
                Basemaps.CanadaBaseMapAttribution, true),
            ("USGS Topo · US, z12 world · free",
                () => Cached(Basemaps.UsgsTopo(userAgent)),
                Basemaps.UsgsTopoAttribution, 0.6, null, "", false),
            ("USGS Imagery · US only · free",
                () => Cached(Basemaps.UsgsImagery(userAgent)),
                Basemaps.UsgsImageryAttribution, 0.0,
                () => Basemaps.EsriWorldTransportation(userAgent),
                Basemaps.EsriWorldTransportationAttribution, false),
            ("Esri aerial · world · Esri terms", () => Basemaps.EsriWorldImagery(userAgent), Basemaps.EsriWorldImageryAttribution, 0.0,
                () => Basemaps.EsriWorldTransportation(userAgent),
                Basemaps.EsriWorldTransportationAttribution, false),
            ("Esri topo · world · Esri terms",
                () => BruTile.Predefined.KnownTileSources.Create(BruTile.Predefined.KnownTileSource.EsriWorldTopo).ToByteSource(userAgent: userAgent),
                "Esri, and the GIS User Community", 0.6, null, "", false),
        };
        var basemapIndex = 0;
        double? shadeOverride = null;
        if (shade is not null
            && double.TryParse(shade, System.Globalization.CultureInfo.InvariantCulture, out var sv0))
            shadeOverride = Math.Clamp(sv0, 0, 1);

        panel.Children.Add(Header("Basemap  (S)"));
        var basemapNames = new string[basemaps.Length];
        for (int i = 0; i < basemaps.Length; i++) basemapNames[i] = basemaps[i].Label;
        var basemapBox = new ComboBox
        {
            ItemsSource = basemapNames,
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 4, 0, 0),
        };

        // Two guards, because both of these fire handlers that would otherwise do the work twice.
        // A second ApplyBasemap is not merely wasted: each one builds a fresh loader, so the first
        // is orphaned mid-fetch and every tile is requested again.
        bool settingSelection = false;   // we are writing SelectedIndex ourselves
        bool applyingBasemap = false;    // we are writing roadsCheck.IsChecked ourselves

        void ApplyBasemap()
        {
            // A fresh source each time: swapping disposes the old loader, and the loader owns
            // its source, so a cached instance would come back disposed.
            _map.SetTileSource(basemaps[basemapIndex].Make());
            ApplyBasemapShading();
            // The overlay belongs to the basemap — it shares its quadtree, and for Canada it is a
            // different service — so re-apply it rather than only the attribution, or a stale one
            // keeps drawing Esri's labels over a free basemap. Turn it on by default only where
            // it is free: NRCan's lettering costs nothing, Esri's carries its terms.
            applyingBasemap = true;
            try { roadsCheck.IsChecked = basemaps[basemapIndex].OverlayIsFree; }
            finally { applyingBasemap = false; }
            ApplyRoads();
        }

        void SelectBasemap(int index)
        {
            basemapIndex = ((index % basemaps.Length) + basemaps.Length) % basemaps.Length;
            if (basemapBox.SelectedIndex != basemapIndex)
            {
                settingSelection = true;
                try { basemapBox.SelectedIndex = basemapIndex; }
                finally { settingSelection = false; }
            }
            ApplyBasemap();
        }

        basemapBox.SelectionChanged += (_, _) =>
        {
            if (settingSelection || basemapBox.SelectedIndex < 0) return;
            basemapIndex = basemapBox.SelectedIndex;
            ApplyBasemap();
            // Hand focus back, or the arrow keys walk the basemap list instead of turning the
            // camera, and the list keeps the keyboard for its own type-ahead.
            _map.FocusMap();
        };
        // SelectionChanged is not the last word: closing the drop-down can take focus back
        // afterwards, so hand it over again once the popup has gone.
        basemapBox.DropDownClosed += (_, _) => _map.FocusMap();
        panel.Children.Add(basemapBox);

        void SwapSource() => SelectBasemap(basemapIndex + 1);

        panel.Children.Add(Header("Spin"));
        var spinCheck = new CheckBox { Content = "Rotate the view  (Space)", Foreground = Brushes.White };
        var spinLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "12 deg/s" };
        var spinSlider = new Slider { Minimum = 2, Maximum = 60, Value = 12, Width = 180 };
        void ApplySpin()
        {
            // Driven by the engine from the frame delta, so it turns at the same rate whatever
            // the frame rate happens to be.
            _map.Engine.SpinDegreesPerSecond = spinCheck.IsChecked == true ? spinSlider.Value : 0;
            spinLabel.Text = $"{spinSlider.Value:F0} deg/s";
            _map.Engine.InvalidateNow();
        }
        spinCheck.IsCheckedChanged += (_, _) => ApplySpin();
        spinSlider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplySpin(); };
        panel.Children.Add(spinCheck);
        panel.Children.Add(spinLabel);
        panel.Children.Add(spinSlider);

        // ---- the sun -------------------------------------------------------
        //
        // In the shared panel because it works on every backend: it only moves the light that
        // all three already use. The ray-traced shadows below need Vulkan, and say so there
        // rather than being hidden.
        panel.Children.Add(Header("Sun"));
        var sunCheck = new CheckBox { Content = "Follow the real sun", Foreground = Brushes.White };
        var sunTimeLabel = Note("");
        var speedLabel = Note("Speed 1x");
        var speeds = new[] { 1.0, 4.0, 16.0, 64.0, 256.0 };
        var speedBox = new ComboBox { Width = 180 };
        foreach (var sp in speeds) speedBox.Items.Add($"{sp:0}x");
        speedBox.SelectedIndex = 0;
        var sunNote = Note("Drives the light from the time of day and where on the earth the view "
                         + "is. On aerial imagery with relief shading off, nothing changes by day "
                         + "— the difference shows at dawn and dusk, and with shadows on.");

        void ApplySun()
        {
            _map.Engine.Sun.TimeScale = speeds[Math.Clamp(speedBox.SelectedIndex, 0, speeds.Length - 1)];
            _map.Engine.Sun.Enabled = sunCheck.IsChecked == true;
            speedLabel.Text = $"Speed {_map.Engine.Sun.TimeScale:0}x";
            // The manual sliders would fight the sun for the same two values.
            lightSlider.IsEnabled = sunCheck.IsChecked != true;
        }
        sunCheck.IsCheckedChanged += (_, _) => ApplySun();
        speedBox.SelectionChanged += (_, _) => ApplySun();

        var sunNow = new Button { Content = "Set to now", Margin = new Thickness(0, 4, 0, 0) };
        sunNow.Click += (_, _) => _map.Engine.Sun.SetTime(DateTimeOffset.UtcNow);
        var sunDawn = new Button { Content = "Jump to dawn", Margin = new Thickness(4, 4, 0, 0) };
        sunDawn.Click += (_, _) =>
        {
            // The actual sunrise where the view is, searched for rather than assumed to be six
            // in the morning: at Rainier in December the sun does not clear the horizon until a
            // quarter to eight, and jumping to six landed in the dark.
            var (lat, lon) = _map.Engine.ViewCentreLatLon;
            var dawn = MapGl.Sun.SolarPosition.NextCrossing(DateTimeOffset.UtcNow, lat, lon, -0.833, rising: true);
            if (dawn is { } t)
            {
                // A few minutes before, so the light is visibly on the move.
                _map.Engine.Sun.SetTime(t.AddMinutes(-20));
                sunCheck.IsChecked = true;
            }
            else
            {
                // Inside the polar circles there is no sunrise to jump to, and saying so beats
                // moving the clock to a time that is no lighter than now.
                // Held against the readout timer, which would otherwise wipe it within half a
                // second and leave the button looking as though it had done nothing.
                _noSunriseUntil = DateTime.UtcNow.AddSeconds(6);
                sunTimeLabel.Text = "the sun does not rise here at this time of year";
            }
        };
        panel.Children.Add(sunCheck);
        panel.Children.Add(sunNote);
        panel.Children.Add(speedLabel);
        panel.Children.Add(speedBox);
        // The same six-hour nudges WPF and both web heads have, so every head can reach night
        // without waiting for one.
        var sunBack = new Button { Content = "-6h", Margin = new Thickness(0, 4, 0, 0) };
        var sunForward = new Button { Content = "+6h", Margin = new Thickness(4, 4, 0, 0) };
        sunBack.Click += (_, _) => { sunCheck.IsChecked = true; _map.Engine.Sun.SetTime(_map.Engine.Sun.Now.AddHours(-6)); };
        sunForward.Click += (_, _) => { sunCheck.IsChecked = true; _map.Engine.Sun.SetTime(_map.Engine.Sun.Now.AddHours(6)); };
        panel.Children.Add(new WrapPanel { Children = { sunNow, sunDawn, sunBack, sunForward } });
        panel.Children.Add(sunTimeLabel);
        _sunTimeLabel = sunTimeLabel;

        // ---- ray-traced shadows --------------------------------------------
        panel.Children.Add(Header("Ray-traced shadows"));
        panel.Children.Add(Note("Vulkan only. Relief shading asks which way the ground faces; "
                              + "this asks what stands between it and the sun, so a mountain can "
                              + "shade the valley beyond it. Lower the sun to see it."));
        var shadowLabel = Note("Off");
        var shadowSlider = new Slider { Minimum = 0, Maximum = 1, Value = 0, Width = 180 };
        shadowSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            _map.Engine.Gpu.RayTracedShadows = (float)shadowSlider.Value;
            shadowLabel.Text = shadowSlider.Value <= 0.001 ? "Off" : $"Strength {shadowSlider.Value:F2}";
        };
        panel.Children.Add(shadowLabel);
        panel.Children.Add(shadowSlider);

        // ---- building facades ----------------------------------------------
        panel.Children.Add(Header("Building facades"));
        panel.Children.Add(Note("Windows, mullions, floor bands and a little grain, worked out "
                              + "in the shader from where each pixel sits on the wall — no "
                              + "texture files. Some windows light up after dark. Vulkan only "
                              + "so far; the other backends say so rather than doing nothing."));
        var facadeLabel = Note("Off");
        var facadeSlider = new Slider { Minimum = 0, Maximum = 1, Value = 0, Width = 180 };
        facadeSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            _map.Engine.Gpu.BuildingFacades = (float)facadeSlider.Value;
            facadeLabel.Text = facadeSlider.Value <= 0.001 ? "Off" : $"Strength {facadeSlider.Value:F2}";
        };
        panel.Children.Add(facadeLabel);
        panel.Children.Add(facadeSlider);

        panel.Children.Add(Header("Relief shading"));

        void ApplyShading()
        {
            // Strength and light direction are draw-time uniforms, so these move freely: no tile
            // is refetched and no terrain mesh is rebuilt.
            _map.Engine.HillshadeStrength = shadeCheck.IsChecked == true ? shadeSlider.Value : 0;
            shadeLabel.Text = $"Strength {shadeSlider.Value * 100:F0}%";
            _map.Engine.SetLight(lightSlider.Value, 45);
            var compass = ((int)Math.Round(lightSlider.Value / 45.0) % 8) switch
            {
                0 => "N", 1 => "NE", 2 => "E", 3 => "SE", 4 => "S", 5 => "SW", 6 => "W", _ => "NW"
            };
            lightLabel.Text = $"Light from {lightSlider.Value:F0}° ({compass})";
        }

        void ApplyBasemapShading()
        {
            shadeSlider.Value = shadeOverride ?? basemaps[basemapIndex].Shade;
            ApplyShading();
        }

        shadeCheck.IsCheckedChanged += (_, _) => ApplyShading();
        shadeSlider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplyShading(); };
        lightSlider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplyShading(); };
        panel.Children.Add(shadeCheck);
        panel.Children.Add(shadeLabel);
        panel.Children.Add(shadeSlider);
        panel.Children.Add(lightLabel);
        panel.Children.Add(lightSlider);

        panel.Children.Add(Header("Overlay"));
        var roadsOpacity = new Slider { Minimum = 0, Maximum = 1, Value = 1, Width = 180 };
        var roadsLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "Road opacity 100%" };
        void ApplyOpacity()
        {
            _map.Engine.OverlayOpacity = (float)roadsOpacity.Value;
            roadsLabel.Text = $"Road opacity {roadsOpacity.Value * 100:F0}%";
        }

        void ApplyRoads()
        {
            var overlay = basemaps[basemapIndex].Overlay;
            if (roadsCheck.IsChecked == true && overlay is not null)
                _map.Engine.SetOverlaySource(overlay());
            else
                _map.Engine.ClearOverlaySource();
            roadsCheck.IsEnabled = overlay is not null;
            UpdateAttribution();
        }
        roadsCheck.IsCheckedChanged += (_, _) => { if (!applyingBasemap) ApplyRoads(); };
        roadsOpacity.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplyOpacity(); };
        panel.Children.Add(roadsCheck);
        panel.Children.Add(roadsLabel);
        panel.Children.Add(roadsOpacity);

        var detachButton = new Button { Content = "Detach / re-attach  (R)", Margin = new Thickness(0, 4, 0, 0) };
        async Task DetachReattach()
        {
            root.Children.Remove(_map.AsControl);
            await Task.Delay(400);
            root.Children.Insert(0, _map.AsControl);   // must come back showing the map, not a blank surface
            _map.FocusMap();
        }
        detachButton.Click += async (_, _) => await DetachReattach();
        panel.Children.Add(detachButton);

        // Same actions from the keyboard, which also makes them scriptable.
        root.AddHandler(InputElement.KeyDownEvent, async (object? _, KeyEventArgs e) =>
        {
            if (e.Key == Key.T) { terrainCheck.IsChecked = terrainCheck.IsChecked != true; e.Handled = true; }
            else if (e.Key == Key.S) { SwapSource(); e.Handled = true; }
            else if (e.Key == Key.O) { roadsCheck.IsChecked = roadsCheck.IsChecked != true; e.Handled = true; }
            else if (e.Key == Key.H) { shadeCheck.IsChecked = shadeCheck.IsChecked != true; e.Handled = true; }
            else if (e.Key == Key.C) { trafficCheck.IsChecked = trafficCheck.IsChecked != true; e.Handled = true; }
            else if (e.Key == Key.M) { markerCheck.IsChecked = markerCheck.IsChecked != true; e.Handled = true; }
            else if (e.Key == Key.B) { worldBuildings.IsChecked = worldBuildings.IsChecked != true; e.Handled = true; }
            else if (e.Key == Key.G) { gpuTimeCheck.IsChecked = gpuTimeCheck.IsChecked != true; e.Handled = true; }
            else if (e.Key == Key.Space) { spinCheck.IsChecked = spinCheck.IsChecked != true; e.Handled = true; }
            else if (e.Key == Key.R) { await DetachReattach(); e.Handled = true; }
        }, RoutingStrategies.Tunnel);

        void UpdateAttribution()
        {
            var choice = basemaps[basemapIndex];
            var parts = new List<string> { choice.Attribution };
            if (roadsCheck.IsChecked == true && choice.Overlay is not null
                && choice.OverlayAttribution.Length > 0
                && choice.OverlayAttribution != choice.Attribution)
                parts.Add(choice.OverlayAttribution);
            parts.Add("Elevation: AWS Terrain Tiles");
            // Required whenever the streamed buildings are on screen: the footprints are
            // OpenStreetMap's, under ODbL, served by OpenFreeMap.
            if (_map.Engine.BuildingTiles.HasSource) parts.Add(BuildingSources.OpenFreeMapAttribution);
            _attribution.Text = string.Join("  |  ", parts);
        }
        refreshAttribution = UpdateAttribution;
        UpdateAttribution();
        if (basemap is not null && int.TryParse(basemap, out var bi) && bi > 0)
            SelectBasemap(bi);
        ApplyBasemapShading();

        if (extraSections is not null)
            foreach (var section in extraSections) panel.Children.Add(section);

        panel.Children.Add(Header("Frame"));
        panel.Children.Add(_stats);
        panel.Children.Add(Header("Context"));
        panel.Children.Add(_glInfo);
        panel.Children.Add(new TextBlock
        {
            Foreground = Brushes.Gray,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
            Text = "Drag to pan · wheel to zoom · right-drag to tilt and rotate · keys 2 / 3, PgUp / PgDn, arrows"
        });
        panel.Children.Add(Header("Attribution"));
        panel.Children.Add(_attribution);

        // The panel outgrew the window once terrain controls arrived.
        var panelScroll = new ScrollViewer
        {
            Content = panel,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 760,
            Width = 330
        };
        root.Children.Add(_map.AsControl);
        root.Children.Add(panelScroll);

        // Refresh the readout on a timer rather than per frame, so it never drives rendering.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            if (!_loggedDepth && _map.Engine.DepthBits >= 0 && _map.Engine.IsInitialized)
            {
                _loggedDepth = true;
                // Terrain depends on depth testing; 0 bits would mean it silently does nothing.
                Console.WriteLine($"[MapGl] framebuffer depth: {_map.Engine.DepthBits} bits");
                foreach (var c in _caches)
                    Console.WriteLine($"[MapGl] tile cache: {c}");
            }

            var s = _map.Engine.LastFrame;
            var groundM = _map.Camera.GroundHeight <= 0 ? 0
                : _map.Camera.GroundHeight / Math.Max(MercatorElevation.UnitsPerMetre(_map.Camera.CenterY) * Math.Max(_map.Engine.TerrainOptions.Exaggeration, 1e-6), 1e-6);
            gpuStatus.Text = GpuStatusText();
            if (_sunTimeLabel is not null && DateTime.UtcNow >= _noSunriseUntil)
                _sunTimeLabel.Text = _map.Engine.Sun.Enabled
                    ? $"{_map.Engine.Sun.Now:yyyy-MM-dd HH:mm} UTC   daylight {_map.Engine.Daylight:F2}"
                    : "";
            _stats.Text = $"{s}\npitch {_map.Camera.Pitch:F1}°  bearing {_map.Camera.Bearing:F0}°\nres {_map.Camera.Resolution:F2} m/px  {_map.Camera.Projection}\nground {groundM:F0} m  dem {_map.Engine.Terrain.CachedTiles} tiles  depth {_map.Engine.DepthBits}b\n{BuildingStatus()}{CacheStatus()}";
            // Keys and right-drag also change the camera, so follow it rather than only driving it.
            if (Math.Abs(pitchSlider.Value - _map.Camera.Pitch) > 0.5) pitchSlider.Value = _map.Camera.Pitch;
            var bearing = ((_map.Camera.Bearing % 360) + 360) % 360;
            if (Math.Abs(bearingSlider.Value - bearing) > 0.5) bearingSlider.Value = bearing;
        };
        timer.Start();

        return root;
    }

    /// <summary>The line showing what the graphics context is, for the host to fill in.</summary>
    public TextBlock ContextInfo => _glInfo;

    private TextBlock? _sunTimeLabel;
    private DateTime _noSunriseUntil = DateTime.MinValue;

    private static TextBlock Note(string text) => new()
    {
        Text = text, Foreground = Brushes.Gainsboro, FontSize = 11, TextWrapping = TextWrapping.Wrap,
    };

    /// <summary>
    /// What the card is actually doing, which is not always what was asked for.
    ///
    /// Shows the features that are on, then anything that was requested and could not be given,
    /// with the reason. Worth the space: these switches are per-context, and a request that this
    /// context cannot honour would otherwise look like a switch that does nothing.
    /// </summary>
    private string GpuStatusText()
    {
        var report = _map.Engine.GpuFeatures;
        if (report.Features.Count == 0) return "";
        var lines = new List<string> { report.Summary };
        foreach (var f in report.Unavailable)
            lines.Add($"! {f.Name}: asked {f.Requested}, got {f.Active}" + (f.Reason.Length > 0 ? $" — {f.Reason}" : ""));
        return string.Join("\n", lines);
    }

    /// <summary>What the streamed building layer is doing, when it is doing anything.</summary>
    private string BuildingStatus()
    {
        var b = _map.Engine.BuildingTiles;
        if (!b.HasSource) return "";
        return $"buildings {b.BuildingCount} in {b.ResidentTiles} tiles"
             + $"  fly {b.InFlight}  asked {b.RequestCount}  absent {b.NotFoundCount}\n";
    }

    private static TextBlock Header(string text) => new()
    {
        Text = text,
        Foreground = Brushes.White,
        FontWeight = FontWeight.SemiBold,
        Margin = new Thickness(0, 6, 0, 0)
    };
}
