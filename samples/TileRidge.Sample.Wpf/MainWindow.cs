using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.IO;
using TileRidge.Camera;
using TileRidge.Scene;
using TileRidge.Interop;
using TileRidge.Terrain;
using TileRidge.Tiles;
using TileRidge.Wpf;

using TileRidge.Samples;

namespace TileRidge.Sample.Wpf;

public class MainWindow : Window
{
    private readonly TileRidgeControl _map = new();
    private bool _loggedDepth;
    private readonly TextBlock _stats = new() { Foreground = Brushes.White, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
    private readonly TextBlock _attribution = new() { Foreground = Brushes.LightGray, FontSize = 10, TextWrapping = TextWrapping.Wrap };
    /// <summary>Where the pointer is on the ground: latitude, longitude and elevation.</summary>
    private readonly TextBlock _pointerReadout = new()
    {
        Foreground = Brushes.Aqua, FontFamily = new FontFamily("Consolas"), FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Text = "move the pointer over the map",
    };

    /// <summary>
    /// The searchable place list, loaded the first time something looks for one. Lazy because the
    /// file is three quarters of a megabyte and most people never type in the box.
    /// </summary>
    private TileRidge.Places.PlaceIndex? _places;
    private bool _placeLoadTried;
    private string? _placeLoadError;

    /// <summary>How many entries at the front of the list are curated landmarks.</summary>
    private static int LandmarkCount => NotablePlaces.All.Count();

    private readonly Dictionary<string, double> _landmarkResolutions = new(StringComparer.Ordinal);

    private TileRidge.Places.PlaceIndex? PlaceList()
    {
        if (_places is not null || _placeLoadTried) return _places;
        _placeLoadTried = true;

        // The landmarks exist whether or not the baked list does, and none of them is a
        // settlement, so none of them is in GeoNames.
        var landmarks = new List<TileRidge.Places.Place>();
        foreach (var l in NotablePlaces.All)
        {
            landmarks.Add(new TileRidge.Places.Place(l.Name, l.Name, "", l.Latitude, l.Longitude, 0));
            _landmarkResolutions[l.Name] = l.Resolution;
        }

        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "places", "places.bin.gz");
            if (!File.Exists(path))
            {
                _placeLoadError = "Only the landmarks: no place list shipped with this build.";
                _places = new TileRidge.Places.PlaceIndex(landmarks);
                return _places;
            }
            using var file = File.OpenRead(path);
            _places = TileRidge.Places.PlaceIndex.Load(file).With(landmarks);
        }
        catch (Exception ex)
        {
            _placeLoadError = $"Only the landmarks: {ex.Message}";
            _places = new TileRidge.Places.PlaceIndex(landmarks);
        }
        return _places;
    }

    /// <summary>Writes everything on the map to a file the user picks.</summary>
    private void SaveShapes(string extension, TextBlock result)
    {
        try
        {
            var shapes = _map.Engine.Shapes.Shapes.ToList();
            if (shapes.Count == 0) { result.Text = "Nothing drawn to save."; return; }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Save the drawn shapes",
                FileName = $"path.{extension}",
                DefaultExt = extension,
                Filter = extension == "gpx" ? "GPX|*.gpx|All files|*.*" : "GeoJSON|*.geojson;*.json|All files|*.*",
            };
            if (dialog.ShowDialog(this) != true) { result.Text = "Save cancelled."; return; }

            var format = extension == "gpx" ? TileRidge.Geo.ShapeFormat.Gpx : TileRidge.Geo.ShapeFormat.GeoJson;
            var text = TileRidge.Geo.ShapeFile.Write(shapes, format);
            File.WriteAllText(dialog.FileName, text);
            result.Text = $"Saved {shapes.Count} shape{(shapes.Count == 1 ? "" : "s")}"
                        + $" to {Path.GetFileName(dialog.FileName)} ({text.Length:N0} characters).";
        }
        catch (Exception ex) { result.Text = $"Could not save: {ex.Message}"; }
    }

    /// <summary>
    /// Reads a GeoJSON or GPX file and draws everything in it. The format is sniffed from the
    /// content rather than the extension, and the reader covers the whole of each format rather
    /// than only the parts this panel writes.
    /// </summary>
    private void LoadShapes(TextBlock result, List<Mapsui.MPoint> pathPoints, Action redraw)
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Open a GeoJSON or GPX file",
                Filter = "Map files|*.geojson;*.json;*.gpx|All files|*.*",
            };
            if (dialog.ShowDialog(this) != true) { result.Text = "Load cancelled."; return; }

            var shapes = TileRidge.Geo.ShapeFile.Read(File.ReadAllText(dialog.FileName));
            pathPoints.Clear();
            _map.Engine.Shapes.Clear();
            redraw();
            _map.Engine.Shapes.AddRange(shapes);

            var extent = _map.Engine.Shapes.Extent();
            if (extent is not null)
            {
                _map.Camera.CenterX = extent.Centroid.X;
                _map.Camera.CenterY = extent.Centroid.Y;
                var span = Math.Max(extent.Width, extent.Height);
                if (span > 0)
                    _map.Camera.Resolution = Math.Max(span / Math.Max(_map.Camera.Width, 1) * 1.4, 0.25);
            }
            _map.Engine.InvalidateNow();

            var kinds = shapes.GroupBy(s => s.Kind)
                              .Select(g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}")
                              .ToList();
            result.Text = shapes.Count == 0
                ? $"{Path.GetFileName(dialog.FileName)} held nothing this map can draw."
                : $"Loaded {Path.GetFileName(dialog.FileName)}: {string.Join(", ", kinds)}.";
        }
        catch (Exception ex) { result.Text = $"Could not load: {ex.Message}"; }
    }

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

    /// <param name="at">Optional opening view as x,y,resolution[,pitch] in EPSG:3857.</param>
    /// <param name="basemap">Optional basemap index: 0 aerial, 1 OpenStreetMap, 2 topographic.</param>
    /// <param name="shade">Optional relief shading strength, 0..1, overriding the basemap default.</param>
    public MainWindow(string? at = null, string? basemap = null, string? shade = null)
    {
        Title = "TileRidge — WPF (OpenGL over Mapsui/BruTile)";
        Width = 1100;
        Height = 740;
        Background = Brushes.Black;

        // Mount Rainier, where the 3D ground is actually visible. "Amsterdam" is one click away.
        _map.Camera.CenterX = -13554253;
        _map.Camera.CenterY = 5912730;
        _map.Camera.Resolution = 24;
        _map.Camera.Pitch = 55;
        _map.Camera.MaxPitch = MapCamera.PitchCeiling;
        if (at is not null)
        {
            var f = at.Split(',');
            if (f.Length >= 3
                && double.TryParse(f[0], System.Globalization.CultureInfo.InvariantCulture, out var ax)
                && double.TryParse(f[1], System.Globalization.CultureInfo.InvariantCulture, out var ay)
                && double.TryParse(f[2], System.Globalization.CultureInfo.InvariantCulture, out var ar))
            {
                _map.Camera.CenterX = ax;
                _map.Camera.CenterY = ay;
                _map.Camera.Resolution = ar;
                if (f.Length >= 4 && double.TryParse(f[3], System.Globalization.CultureInfo.InvariantCulture, out var ap))
                    _map.Camera.Pitch = Math.Clamp(ap, 0, _map.Camera.MaxPitch);
            }
        }
        const string userAgent = "TileRidge-Sample/0.1 (+https://github.com/steven-powell/tileridge)";
        // Aerial photography by default — it is what makes the 3D ground read as real terrain.
        _map.SetTileSource(Cached(Basemaps.Sentinel2Cloudless(userAgent)));
        // No overlay by default: the startup basemap is free, and the only global labels
        // layer available is Esri's. Tick "Roads and labels" to turn one on.
        // Elevation from the public AWS Terrain Tiles set; see the README for attribution.
        _map.Engine.SetTerrainSource(Cached(TerrainSource.AwsTerrarium(userAgent)));

        _map.Engine.Initialized += caps =>
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _glInfo.Text = caps.ToString();
                Console.WriteLine($"[TileRidge] {caps}");
                Console.WriteLine($"[TileRidge] optional features: {caps.FeatureSummary}");
            }));

        var pitchSlider = new Slider { Minimum = 0, Maximum = MapCamera.PitchCeiling, Value = 0, Width = 180 };
        pitchSlider.ToolTip = UiText.PitchTip;
        pitchSlider.ValueChanged += (_, e) => _map.Engine.SetPitch(e.NewValue);

        var bearingSlider = new Slider { Minimum = 0, Maximum = 360, Value = 0, Width = 180 };
        bearingSlider.ToolTip = UiText.BearingTip;
        bearingSlider.ValueChanged += (_, e) => _map.Engine.SetBearing(e.NewValue);

        var panel = new WpfSectionStack(width: 292);

        // ---- the presets ------------------------------------------------------------
        //
        // The Avalonia twin of this is in MapSamplePanel, and the reasoning is there: one box
        // that sets most of the panel, a guard so that applying one does not read as a person
        // moving each switch in turn, and the sun deliberately left out of it.
        var presetBox = new ComboBox { Width = 180, ToolTip = UiText.PresetTip };
        foreach (var label in new[] { "Low", "Medium", "High", "Custom" }) presetBox.Items.Add(label);

        var applyingPreset = false;
        var presetSetters = new List<Action<int>>();

        void MarkCustom()
        {
            if (!applyingPreset) presetBox.SelectedIndex = 3;
        }

        /// <summary>
        /// Runs something that writes the panel's own controls without a person having touched
        /// them -- the card's auto-configure, or a launcher flag -- so the preset box does not
        /// read it as a person changing a setting. The Avalonia twin carries the reasoning.
        /// </summary>
        void PanelIsWriting(Action write)
        {
            var was = applyingPreset;
            applyingPreset = true;
            try { write(); }
            finally { applyingPreset = was; }
        }

        void Own(CheckBox box, bool low, bool medium, bool high)
        {
            presetSetters.Add(level => box.IsChecked = level switch { 0 => low, 1 => medium, _ => high });
            box.Checked += (_, _) => MarkCustom();
            box.Unchecked += (_, _) => MarkCustom();
        }

        void OwnSlider(Slider slider, double low, double medium, double high)
        {
            presetSetters.Add(level => slider.Value = level switch { 0 => low, 1 => medium, _ => high });
            slider.ValueChanged += (_, _) => MarkCustom();
        }

        presetBox.DropDownClosed += (_, _) => _map.Focus();
        presetBox.SelectionChanged += (_, _) =>
        {
            var level = presetBox.SelectedIndex;
            if (level < 0 || level > 2) return;   // Custom describes what is on; it sets nothing
            applyingPreset = true;
            try { foreach (var set in presetSetters) set(level); }
            finally { applyingPreset = false; }
        };
        panel.Group(UiText.ViewTitle, UiText.ViewTip);

        var buttons = new WrapPanel();
        foreach (var (label, p) in new (string, MapPerspective)[]
                 {
                     ("2D", MapPerspective.TopDown2D),
                     ("Persp 0°", MapPerspective.TopDownPerspective),
                     ("30°", MapPerspective.Tilted30),
                     ("45°", MapPerspective.Tilted45),
                     ("60°", MapPerspective.Tilted60),
                 })
        {
            var btn = new Button { Content = label, Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(7, 2, 7, 2) };
            btn.ToolTip = UiText.PerspectiveTip;
            var perspective = p;
            btn.Click += (_, _) =>
            {
                _map.SetPerspective(perspective);
                pitchSlider.Value = perspective.Settings().Pitch;
                _map.Focus();
            };
            buttons.Children.Add(btn);
        }
        panel.Add(buttons);

        panel.Add(Header("Pitch"));
        panel.Add(pitchSlider);
        panel.Add(Header("Bearing"));
        panel.Add(bearingSlider);
        // ---- terrain ----
        panel.Group(UiText.TerrainTitle, UiText.TerrainTip);

        var terrainCheck = new CheckBox { Content = "3D ground", IsChecked = true, Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 2) };
        terrainCheck.ToolTip = UiText.TerrainOnTip;
        var exagLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "Exaggeration 1.0x" };
        var exagSlider = new Slider { Minimum = 0, Maximum = 3, Value = 1, Width = 180 };
        exagSlider.ToolTip = UiText.ExaggerationTip;

        void ApplyTerrain()
        {
            _map.Engine.SetTerrainEnabled(terrainCheck.IsChecked == true);
            _map.Engine.TerrainOptions.Exaggeration = exagSlider.Value;
            exagLabel.Text = $"Exaggeration {exagSlider.Value:F1}x";
        }
        terrainCheck.Checked += (_, _) => ApplyTerrain();
        terrainCheck.Unchecked += (_, _) => ApplyTerrain();
        exagSlider.ValueChanged += (_, _) => ApplyTerrain();

        panel.Add(terrainCheck);
        Own(terrainCheck, low: false, medium: true, high: true);
        panel.Add(exagLabel);
        panel.Add(exagSlider);

        // Searching by name, the same as the Avalonia demos. The landmark buttons below are a
        // handful of views chosen for how they look; this is for everywhere else.
        var searchBox = new TextBox { FontSize = 12, Margin = new Thickness(0, 0, 0, 2), ToolTip = UiText.SearchTip };
        var searchResults = new ListBox
        {
            MaxHeight = 150, FontSize = 11, Visibility = Visibility.Collapsed,
            Background = Brushes.Transparent, Foreground = Brushes.White,
            ToolTip = UiText.SearchTip,
        };
        var searchNote = new TextBlock
        {
            Foreground = Brushes.Gray, FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Text = "Type a town or city, two letters or more.",
        };
        IReadOnlyList<TileRidge.Places.Place>? searchHits = null;

        // The list starts with the landmarks, so an empty box offers the views this sample was
        // built around rather than nothing at all.
        void ShowLandmarks()
        {
            var index = PlaceList();
            if (index is null) return;
            searchHits = index.All.Take(LandmarkCount).ToList();
            searchResults.ItemsSource = searchHits.Select(h => h.Describe()).ToList();
            searchResults.Visibility = Visibility.Visible;
            searchNote.Text = index.Count > LandmarkCount
                ? $"{index.Count - LandmarkCount:N0} more places. Start typing."
                : (_placeLoadError ?? "");
        }

        searchBox.TextChanged += (_, _) =>
        {
            var index = PlaceList();
            if (index is null) { searchNote.Text = _placeLoadError ?? "Loading the place list…"; return; }
            if (searchBox.Text.Trim().Length < 2) { ShowLandmarks(); return; }
            searchHits = index.Search(searchBox.Text, 10);
            searchResults.ItemsSource = searchHits
                .Select(h => $"{h.Describe()}{(h.Population > 0 ? $"   {h.Population:N0}" : "")}")
                .ToList();
            searchResults.Visibility = searchHits.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            searchNote.Text = searchHits.Count == 0 ? "Nothing of that name." : index.Attribution;
        };
        searchResults.SelectionChanged += (_, _) =>
        {
            var i = searchResults.SelectedIndex;
            if (searchHits is null || i < 0 || i >= searchHits.Count) return;
            var hit = searchHits[i];
            var p = TileRidge.Geo.GeoJson.ToMercator(hit.Longitude, hit.Latitude);
            _map.Camera.CenterX = p.X;
            _map.Camera.CenterY = p.Y;
            // A landmark carries the zoom it was chosen for; a town gets a street-level view.
            _map.Camera.Resolution = _landmarkResolutions.GetValueOrDefault(hit.Name, 4);
            // Deliberately NOT ClearCache(): throwing the textures away guarantees a black
            // screen on every jump, and makes coming back to a place as slow as the first visit.
            _map.Engine.InvalidateNow();
            _map.Focus();
        };

        // ---- the globe, and the lights on its night side ----
        //
        // This head had no globe switch at all, so the one feature the other three demos lead
        // with was unreachable here.
        panel.Into(UiText.ViewTitle);
        panel.Add(Header("Globe"));
        var globeCheck = new CheckBox
        {
            Content = "Curve the ground when zoomed out", Foreground = Brushes.White,
            Margin = new Thickness(0, 2, 0, 2), ToolTip = UiText.GlobeTip,
        };
        globeCheck.Checked += (_, _) => { _map.Engine.Globe.Enabled = true; _map.Engine.InvalidateNow(); };
        globeCheck.Unchecked += (_, _) => { _map.Engine.Globe.Enabled = false; _map.Engine.InvalidateNow(); };
        panel.Add(globeCheck);
        Own(globeCheck, low: false, medium: true, high: true);

        var globeFit = new Button
        {
            Content = "Show the whole planet", Margin = new Thickness(0, 2, 0, 2),
            Padding = new Thickness(8, 3, 8, 3), ToolTip = UiText.GlobeFitTip,
        };
        globeFit.Click += (_, _) =>
        {
            globeCheck.IsChecked = true;
            var cam = _map.Camera;
            cam.Resolution = 2 * 6378137.0 * MercatorElevation.UnitsPerMetre(cam.CenterY)
                           / (Math.Max(cam.Height, 1) * 0.8);
            // Tilt left alone: the globe levels the view itself and gives the tilt back on the way in.
            _map.Engine.InvalidateNow();
        };
        panel.Add(globeFit);

        Action? turnTheSunOn = null;    // assigned where the sun's own switch is built
        Action? refreshCredits = null;  // likewise, where the credit line is built
        var cityLights = new CheckBox
        {
            Content = "City lights at night", Foreground = Brushes.White,
            Margin = new Thickness(0, 2, 0, 2), ToolTip = UiText.NightLightsTip,
        };
        void ApplyCityLights()
        {
            if (cityLights.IsChecked == true)
            {
                _map.Engine.SetNightLightsSource(Cached(Basemaps.NasaBlackMarble(userAgent)));
                _map.Engine.NightLightsOpacity = 1f;
                // Drawn only where the sun has set, so with a fixed light there is no night
                // anywhere and the box would appear to do nothing. Not while a preset is being
                // applied, though: a preset must not reach the sun.
                if (!applyingPreset) turnTheSunOn?.Invoke();
            }
            else
            {
                _map.Engine.NightLightsOpacity = 0f;
                _map.Engine.SetNightLightsSource(null);
            }
            refreshCredits?.Invoke();
            _map.Engine.InvalidateNow();
        }
        cityLights.Checked += (_, _) => ApplyCityLights();
        cityLights.Unchecked += (_, _) => ApplyCityLights();
        panel.Add(cityLights);
        Own(cityLights, low: false, medium: false, high: true);

        // ---- sky ----
        panel.Group(UiText.SkyTitle, UiText.SkyTip);

        var skyCheck = new CheckBox
        {
            Content = "Atmosphere", Foreground = Brushes.White,
            Margin = new Thickness(0, 2, 0, 2), ToolTip = UiText.SkyTip,
        };
        var skyHazeLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "Haze 1.0" };
        var skyHaze = new Slider { Minimum = 0.2, Maximum = 4, Value = 1, Width = 180, ToolTip = UiText.SkyHazeTip };
        var skyReflectLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "In reflections 100%" };
        var skyReflect = new Slider { Minimum = 0, Maximum = 1, Value = 1, Width = 180, ToolTip = UiText.SkyReflectionTip };
        var skyNote = new TextBlock
        {
            Foreground = Brushes.Gray, FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Text = UiText.SkyTiltTip,
        };

        void ApplySky()
        {
            _map.Engine.Sky.Enabled = skyCheck.IsChecked == true;
            // Tilt into it, or turning the sky on shows nothing: below about 67 degrees the whole
            // frame is ground and the atmosphere is drawn entirely behind it.
            // Not while a preset is being applied: a quality choice should not move the camera,
            // let alone over a pitch the launcher asked for. The Avalonia twin carries the note.
            if (!applyingPreset && _map.Engine.Sky.Enabled && _map.Camera.Pitch < 72)
                _map.Engine.SetPitch(72);
            _map.Engine.Sky.Haze = skyHaze.Value;
            _map.Engine.Sky.ReflectionStrength = skyReflect.Value;
            skyHazeLabel.Text = $"Haze {skyHaze.Value:F1}";
            skyReflectLabel.Text = $"In reflections {skyReflect.Value:P0}";
        }
        skyCheck.Checked += (_, _) => ApplySky();
        skyCheck.Unchecked += (_, _) => ApplySky();
        skyHaze.ValueChanged += (_, _) => ApplySky();
        skyReflect.ValueChanged += (_, _) => ApplySky();
        panel.Add(skyCheck);
        Own(skyCheck, low: false, medium: true, high: true);
        panel.Add(skyHazeLabel);
        panel.Add(skyHaze);
        panel.Add(skyReflectLabel);
        panel.Add(skyReflect);
        panel.Add(skyNote);

        panel.Group(UiText.GoToTitle, UiText.GoToTip);
        panel.Add(searchBox);
        panel.Add(searchResults);
        panel.Add(searchNote);
        ShowLandmarks();

        // Declared before the basemap swapper, which reads them when it switches basemap.
        // The baked district of buildings and streets. It ships beside the executable, and the
        // sample works perfectly well without it: everything city-related simply stays hidden.
        var cityFile = Path.Combine(AppContext.BaseDirectory, "cities", "amsterdam.json");
        _map.Engine.Scene = CityScene.TryLoad(cityFile);
        var city = _map.Engine.Scene;

        var trafficCheck = new CheckBox
        {
            Content = "Traffic and people",
            IsChecked = true,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 2, 0, 2),
            IsEnabled = city is not null,
        };
        trafficCheck.ToolTip = UiText.CityBakedTip;
        void ApplyTraffic()
        {
            _map.Engine.ShowMovers = trafficCheck.IsChecked == true;
            _map.Engine.InvalidateNow();
        }
        trafficCheck.Checked += (_, _) => ApplyTraffic();
        trafficCheck.Unchecked += (_, _) => ApplyTraffic();
        if (city is not null)
        {
            panel.Group(UiText.CityTitle, UiText.CityTip);
            panel.Add(new TextBlock
            {
                Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(0, 0, 0, 4),
                Text = $"{city.Name}: {city.BuildingCount} buildings, " +
                       $"{city.CarCount} cars, {city.WalkerCount} on foot",
            });
            panel.Add(trafficCheck);
            Own(trafficCheck, low: false, medium: false, high: true);
        }

        // ---- streamed 3D buildings -----------------------------------------
        // The attribution builder is declared further down, with the basemap table it reads;
        // this is a forward handle so turning the buildings on can refresh the credit line.
        Action? refreshAttribution = null;
        var worldBuildingsLabel = new TextBlock
        {
            Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(0, 0, 0, 4),
            TextWrapping = TextWrapping.Wrap,
            Text = "Off. Footprints from OpenFreeMap, anywhere in the world.",
        };
        var worldBuildings = new CheckBox
        {
            Content = "World buildings", IsChecked = false, Foreground = Brushes.White,
            Margin = new Thickness(0, 2, 0, 2),
        };
        worldBuildings.ToolTip = UiText.WorldBuildingsTip;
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
                // The URL carries a planet-build stamp; see BuildingSources.OpenFreeMapAsync.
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

        worldBuildings.Checked += async (_, _) => await ApplyWorldBuildings();
        worldBuildings.Unchecked += async (_, _) => await ApplyWorldBuildings();

        panel.Add(Header("World buildings"));
        panel.Add(worldBuildings);
        Own(worldBuildings, low: false, medium: true, high: true);
        panel.Add(worldBuildingsLabel);

        // ---- markers -------------------------------------------------------
        var markerLabel = new TextBlock
        {
            Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(0, 0, 0, 4),
            TextWrapping = TextWrapping.Wrap,
            Text = "Off. Pins stand on the terrain; click one.",
        };
        var markerCheck = new CheckBox
        {
            Content = "Markers", IsChecked = false, Foreground = Brushes.White,
            Margin = new Thickness(0, 2, 0, 2),
        };
        markerCheck.ToolTip = UiText.MarkersTip;

        void ApplyMarkers()
        {
            var engine = _map.Engine;
            engine.Markers.Clear();
            if (markerCheck.IsChecked == true)
            {
                engine.Markers.AddRange(TileRidge.Samples.DemoMarkers.For(engine.Camera));
                markerLabel.Text = $"{engine.Markers.Count} pins. Click one.";
            }
            else markerLabel.Text = "Off. Pins stand on the terrain; click one.";
            engine.InvalidateNow();
        }

        markerCheck.Checked += (_, _) => ApplyMarkers();
        markerCheck.Unchecked += (_, _) => ApplyMarkers();
        _map.Engine.MarkerClicked += marker =>
            markerLabel.Text = $"Clicked: {marker.Id ?? "(unnamed)"}"
                             + (marker.GroundMetres is { } gm ? $"  at {gm:F0} m" : "");

        // ---- traffic on the streamed roads ----
        var streamedTraffic = new CheckBox
        {
            Content = "Traffic on streamed roads", IsChecked = false, Foreground = Brushes.White,
            Margin = new Thickness(0, 2, 0, 2), ToolTip = UiText.TrafficTip,
        };
        var streamedTrafficLabel = new TextBlock
        {
            Foreground = Brushes.Gray, FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Text = "Off. Needs the streamed buildings; zoom in to a city.",
        };
        void ApplyStreamedTraffic()
        {
            var on = streamedTraffic.IsChecked == true;
            if (on && !_map.Engine.BuildingTiles.HasSource)
            {
                streamedTrafficLabel.Text = "Turn the streamed buildings on first: the roads come "
                                          + "out of the same tiles.";
                streamedTraffic.IsChecked = false;
                return;
            }
            _map.Engine.Traffic.Enabled = on;
            streamedTrafficLabel.Text = on
                ? "On. The tiles are being read again for their roads."
                : "Off. Needs the streamed buildings; zoom in to a city.";
            _map.Engine.InvalidateNow();
            _map.Focus();
        }
        streamedTraffic.Checked += (_, _) => ApplyStreamedTraffic();
        streamedTraffic.Unchecked += (_, _) => ApplyStreamedTraffic();
        panel.Add(streamedTraffic);
        Own(streamedTraffic, low: false, medium: false, high: true);
        panel.Add(streamedTrafficLabel);

        panel.Add(Header("Markers"));
        panel.Add(markerCheck);
        panel.Add(markerLabel);

        // ---- optional graphics-card features ----------------------------------
        //
        // The same switches as the Avalonia sample, deliberately: WPF reaches the desktop driver
        // through WGL and Avalonia goes through ANGLE, so having both show what they actually got
        // is how the difference between the two becomes visible rather than theoretical.
        var msaaBox = new ComboBox
        {
            ItemsSource = new[] { "No antialiasing", "2x", "4x", "8x", "16x" },
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 4, 0, 0),
        };
        msaaBox.ToolTip = "Smooths the hard edges of buildings and terrain. Costs fill rate.";
        var anisoSlider = new Slider { Minimum = 1, Maximum = 16, Value = 8, Width = 180 };
        anisoSlider.ToolTip = "Sharpens tiles seen at a glancing angle, which is most of them at a tilt.";
        var anisoLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "Anisotropy 8x" };
        var gpuTimeCheck = new CheckBox { Content = "Measure GPU time", IsChecked = false, Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 2) };
        gpuTimeCheck.ToolTip = "Asks the card how long the frame took on it, rather than how long the CPU waited.";
        var vramCheck = new CheckBox { Content = "Size caches from VRAM", IsChecked = false, Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 2) };
        vramCheck.ToolTip = "Sizes the texture and mesh caches from the video memory this card reports free.";
        var gpuStatus = new TextBlock
        {
            Foreground = Brushes.LightGreen, FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Text = "", Margin = new Thickness(0, 2, 0, 0),
        };

        var autoBox = new ComboBox
        {
            ItemsSource = new[] { "Settings: mine", "Settings: balanced", "Settings: quality" },
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 4, 0, 0),
        };
        autoBox.ToolTip = UiText.AutoGpuTip;

        // Set while the controls are being written from the engine, so that showing what the
        // preset chose does not read as the user choosing it and send it straight back.
        var writingBack = false;

        void ApplyGpu()
        {
            if (writingBack) return;
            _map.Engine.Gpu.Multisampling = msaaBox.SelectedIndex switch { 1 => 2, 2 => 4, 3 => 8, 4 => 16, _ => 0 };
            _map.Engine.Gpu.Anisotropy = (float)anisoSlider.Value;
            _map.Engine.Gpu.GpuTiming = gpuTimeCheck.IsChecked == true;
            _map.Engine.Gpu.SizeCachesFromVideoMemory = vramCheck.IsChecked == true;
            anisoLabel.Text = $"Anisotropy {anisoSlider.Value:F0}x";
        }
        msaaBox.SelectionChanged += (_, _) => ApplyGpu();
        anisoSlider.ValueChanged += (_, _) => ApplyGpu();
        gpuTimeCheck.Checked += (_, _) => ApplyGpu();
        gpuTimeCheck.Unchecked += (_, _) => ApplyGpu();
        vramCheck.Checked += (_, _) => ApplyGpu();
        vramCheck.Unchecked += (_, _) => ApplyGpu();
        autoBox.SelectionChanged += (_, _) =>
            _map.Engine.AutoConfigureGpu = autoBox.SelectedIndex switch
            {
                1 => TileRidge.Gl.GpuPreset.Balanced,
                2 => TileRidge.Gl.GpuPreset.Quality,
                _ => TileRidge.Gl.GpuPreset.Off,
            };
        // The preset writes over the settings without touching a control, so the controls have
        // to be told, or they would show stale numbers and undo it on the next slider move.
        _map.Engine.GpuPresetApplied += _ => Dispatcher.BeginInvoke(() => PanelIsWriting(() =>
        {
            writingBack = true;
            try
            {
                var gpu = _map.Engine.Gpu;
                msaaBox.SelectedIndex = gpu.Multisampling switch { 2 => 1, 4 => 2, 8 => 3, 16 => 4, _ => 0 };
                anisoSlider.Value = gpu.Anisotropy;
                gpuTimeCheck.IsChecked = gpu.GpuTiming;
                vramCheck.IsChecked = gpu.SizeCachesFromVideoMemory;
                anisoLabel.Text = $"Anisotropy {gpu.Anisotropy:F0}x";
                gpuStatus.Text = _map.Engine.GpuFeatures.Summary;
            }
            finally { writingBack = false; }
        }));

        var colourByUse = new CheckBox { Content = "Colour buildings by use", Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 2) };
        colourByUse.ToolTip = UiText.BuildingColoursTip;
        colourByUse.Checked += (_, _) => _map.Engine.BuildingColours.Enabled = true;
        colourByUse.Unchecked += (_, _) => _map.Engine.BuildingColours.Enabled = false;
        var pitchedRoofs = new CheckBox { Content = "Pitched roofs", Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 2) };
        pitchedRoofs.ToolTip = UiText.RoofsTip;
        pitchedRoofs.Checked += (_, _) => _map.Engine.Roofs.Enabled = true;
        pitchedRoofs.Unchecked += (_, _) => _map.Engine.Roofs.Enabled = false;

        var plantTrees = new CheckBox { Content = "Plant trees", Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 2) };
        plantTrees.ToolTip = UiText.TreesTip;
        plantTrees.Checked += (_, _) => _map.Engine.Trees.Enabled = true;
        plantTrees.Unchecked += (_, _) => _map.Engine.Trees.Enabled = false;

        // Built-in shapes unless --tree-models or TILERIDGE_TREE_MODELS names a folder.
        if (TreeModelFolder.Load(Environment.GetCommandLineArgs(), m => Debug.WriteLine(m)) is { } treeModels)
        {
            _map.Engine.Trees.Models = treeModels;
            plantTrees.Content = $"Plant trees ({treeModels.Variants.Count} models)";
        }

        // Roads as geometry rather than as the raster overlay in the basemap group. Off until
        // asked for, and only drawn close in, so from a city-wide view the box looks inert.
        var drawRoads = new CheckBox
        {
            Content = "Roads and pavements",
            Foreground = Brushes.White,
            Margin = new Thickness(0, 2, 0, 2),
            ToolTip = UiText.RoadsTip,
        };
        drawRoads.Checked += (_, _) => _map.Engine.Roads.Enabled = true;
        drawRoads.Unchecked += (_, _) => _map.Engine.Roads.Enabled = false;

        panel.Group("Buildings", "What the buildings are for, and what shape their tops are.");
        panel.Add(colourByUse);
        Own(colourByUse, low: false, medium: false, high: true);
        panel.Add(pitchedRoofs);
        Own(pitchedRoofs, low: false, medium: false, high: true);
        panel.Add(plantTrees);
        Own(plantTrees, low: false, medium: false, high: true);
        panel.Add(drawRoads);
        Own(drawRoads, low: false, medium: true, high: true);

        panel.Group(UiText.GpuTitle, UiText.GpuTip);
        panel.Add(autoBox);
        panel.Add(msaaBox);
        panel.Add(anisoLabel);
        panel.Add(anisoSlider);
        OwnSlider(anisoSlider, low: 1, medium: 4, high: 8);
        panel.Add(gpuTimeCheck);
        panel.Add(vramCheck);
        panel.Add(gpuStatus);

        var shadeCheck = new CheckBox { Content = "Hillshade", IsChecked = true, Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 2) };
        shadeCheck.ToolTip = UiText.ShadingTip;
        var shadeSlider = new Slider { Minimum = 0, Maximum = 1, Value = 0, Width = 180 };
        shadeSlider.ToolTip = UiText.ShadingTip;
        var shadeLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "Strength 0%" };
        var lightSlider = new Slider { Minimum = 0, Maximum = 360, Value = 315, Width = 180 };
        lightSlider.ToolTip = "Which way the light comes from, as a compass bearing. Ignored while the sun follows the clock.";
        var lightLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "Light from 315° (NW)" };
        var roadsCheck = new CheckBox { Content = "Roads and labels", IsChecked = false, Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 2) };
        roadsCheck.ToolTip = UiText.OverlayTip;

        // Factories, not instances: see SwapSource.
        // One list, in TileRidge.Core, shared by this window, the Avalonia panel, both web heads
        // and the video renderer. It used to be written out separately in each of them: the
        // shading strength travels with the basemap, so five copies meant the same view came
        // out of the renderer shaded differently from the window it was composed in.
        var basemaps = BasemapCatalog.All.Select(c =>
        (
            c.Label,
            Make: (Func<ITileByteSource>)(() =>
                c.DiskCacheAllowed ? Cached(c.Make(userAgent), c.CacheExpiry) : c.Make(userAgent)),
            c.Attribution,
            c.Shade,
            // The overlay's own licence, not the basemap's: Sentinel-2 may be cached and the
            // only lettering available over it is Esri's, which may not.
            Overlay: c.MakeOverlay is null ? null : (Func<ITileByteSource>)(() =>
                c.OverlayIsFree ? Cached(c.MakeOverlay(userAgent), c.CacheExpiry)
                                : c.MakeOverlay(userAgent)),
            c.OverlayAttribution,
            c.OverlayIsFree
        )).ToArray();

        var basemapIndex = 0;

        // The same group as the terrain one -- UiText.BasemapTitle is defined as
        // TerrainTitle -- so this reopens it rather than making a second group under a name
        // that is already taken. Declared as a second Group, it was stranded at the bottom of
        // the column, because Reorder and Into both find the first match for a title.
        panel.Into(UiText.TerrainTitle);
        var basemapNames = new string[basemaps.Length];
        for (int i = 0; i < basemaps.Length; i++) basemapNames[i] = basemaps[i].Label;
        var basemapBox = new ComboBox
        {
            ItemsSource = basemapNames,
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 4, 0, 0),
        };
        basemapBox.ToolTip = UiText.BasemapListTip;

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
            _map.Focus();
        };
        // SelectionChanged is not the last word: closing the drop-down can take focus back
        // afterwards, so hand it over again once the popup has gone.
        basemapBox.DropDownClosed += (_, _) => _map.Focus();
        panel.Add(basemapBox);

        // ---- the sun -------------------------------------------------------
        panel.Group(UiText.LightTitle, UiText.LightTip);
        var sunCheck = new CheckBox { Content = "Follow the real sun", Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 2) };
        turnTheSunOn = () => { if (_map.Engine.Sun.Enabled == false) sunCheck.IsChecked = true; };
        sunCheck.ToolTip = UiText.SunTip;
        var sunNote = new TextBlock
        {
            Foreground = Brushes.Gainsboro, FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Text = "Drives the light from the time of day and where on the earth the view is. On "
                 + "aerial imagery with relief shading off, nothing changes by day — the "
                 + "difference shows at dawn and dusk.",
        };
        var sunState = new TextBlock { Foreground = Brushes.Gainsboro, FontSize = 11, TextWrapping = TextWrapping.Wrap };
        var sunSpeeds = new[] { 1.0, 4.0, 16.0, 64.0, 256.0 };
        var sunSpeed = new ComboBox { Width = 180 };
        sunSpeed.ToolTip = UiText.SunSpeedTip;
        foreach (var sp in sunSpeeds) sunSpeed.Items.Add($"{sp:0}x");
        sunSpeed.SelectedIndex = 0;   // after the items: on an empty box this does nothing
        void ApplySun()
        {
            _map.Engine.Sun.TimeScale = sunSpeeds[Math.Clamp(sunSpeed.SelectedIndex, 0, sunSpeeds.Length - 1)];
            _map.Engine.Sun.Enabled = sunCheck.IsChecked == true;
            _map.Engine.InvalidateNow();
        }
        sunCheck.Checked += (_, _) => ApplySun();
        sunCheck.Unchecked += (_, _) => ApplySun();
        sunSpeed.SelectionChanged += (_, _) => ApplySun();
        var sunBack = new Button { Content = "-6h", Width = 50 };
        sunBack.ToolTip = "Wind the clock back six hours.";
        var sunForward = new Button { Content = "+6h", Width = 50, Margin = new Thickness(4, 0, 0, 0) };
        sunForward.ToolTip = "Wind the clock on six hours.";
        sunBack.Click += (_, _) => _map.Engine.Sun.SetTime(_map.Engine.Sun.Now.AddHours(-6));
        sunForward.Click += (_, _) => _map.Engine.Sun.SetTime(_map.Engine.Sun.Now.AddHours(6));
        var sunButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        sunButtons.Children.Add(sunBack);
        sunButtons.Children.Add(sunForward);
        panel.Add(sunCheck);
        panel.Add(sunNote);
        panel.Add(sunSpeed);
        panel.Add(sunButtons);
        panel.Add(sunState);

        // The clock advances on its own, so the readout has to pull rather than be pushed.
        var sunTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        sunTimer.Tick += (_, _) => sunState.Text = _map.Engine.Sun.Enabled
            ? $"{_map.Engine.Sun.Now:yyyy-MM-dd HH:mm} UTC   daylight {_map.Engine.Daylight:F2}"
            : "";
        sunTimer.Start();

        // Back into View: spin is declared here because the basemap switch above reads it.
        panel.Into(UiText.ViewTitle);
        panel.Add(Header("Spin"));
        var spinCheck = new CheckBox { Content = "Rotate the view", Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 2) };
        spinCheck.ToolTip = UiText.SpinTip;
        var spinLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "12 deg/s" };
        var spinSlider = new Slider { Minimum = 2, Maximum = 60, Value = 12, Width = 180 };
        spinSlider.ToolTip = UiText.SpinRateTip;
        void ApplySpin()
        {
            // Driven by the engine from the frame delta, so it turns at the same rate whatever
            // the frame rate happens to be.
            _map.Engine.SpinDegreesPerSecond = spinCheck.IsChecked == true ? spinSlider.Value : 0;
            spinLabel.Text = $"{spinSlider.Value:F0} deg/s";
            _map.Engine.InvalidateNow();
        }
        spinCheck.Checked += (_, _) => ApplySpin();
        spinCheck.Unchecked += (_, _) => ApplySpin();
        spinSlider.ValueChanged += (_, _) => ApplySpin();
        panel.Add(spinCheck);
        panel.Add(spinLabel);
        panel.Add(spinSlider);

        panel.Into(UiText.LightTitle);
        panel.Add(Header("Relief shading"));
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
            shadeSlider.Value = basemaps[basemapIndex].Shade;
            ApplyShading();
        }

        shadeCheck.Checked += (_, _) => ApplyShading();
        shadeCheck.Unchecked += (_, _) => ApplyShading();
        shadeSlider.ValueChanged += (_, _) => ApplyShading();
        lightSlider.ValueChanged += (_, _) => ApplyShading();
        panel.Add(shadeCheck);
        Own(shadeCheck, low: false, medium: true, high: true);
        panel.Add(shadeLabel);
        panel.Add(shadeSlider);
        panel.Add(lightLabel);
        panel.Add(lightSlider);

        // The overlay is drawn over the basemap and belongs with it, not with the light.
        panel.Into(UiText.BasemapTitle);
        panel.Add(Header("Overlay"));
        var roadsOpacity = new Slider { Minimum = 0, Maximum = 1, Value = 1, Width = 180 };
        roadsOpacity.ToolTip = "How strongly the overlay is drawn over the basemap.";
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
        roadsCheck.Checked += (_, _) => { if (!applyingBasemap) ApplyRoads(); };
        roadsCheck.Unchecked += (_, _) => { if (!applyingBasemap) ApplyRoads(); };
        roadsOpacity.ValueChanged += (_, _) => ApplyOpacity();
        panel.Add(roadsCheck);
        panel.Add(roadsLabel);
        panel.Add(roadsOpacity);

        void UpdateAttribution()
        {
            var choice = basemaps[basemapIndex];
            var parts = new List<string> { choice.Attribution };
            if (roadsCheck.IsChecked == true && choice.Overlay is not null
                && choice.OverlayAttribution.Length > 0
                && choice.OverlayAttribution != choice.Attribution)
                parts.Add(choice.OverlayAttribution);
            parts.Add("Elevation: AWS Terrain Tiles");
            // NASA asks for these words whenever its imagery is shown.
            if (_map.Engine.HasNightLights) parts.Add(Basemaps.NasaBlackMarbleAttribution);
            // Required whenever the streamed buildings are on screen: the footprints are
            // OpenStreetMap's, under ODbL, served by OpenFreeMap.
            if (_map.Engine.BuildingTiles.HasSource) parts.Add(BuildingSources.OpenFreeMapAttribution);
            // A baked or fetched district is OpenStreetMap's too, under the same licence.
            else if (_map.Engine.Scene is not null) parts.Add(TileRidge.Scene.OverpassCity.Attribution);
            _attribution.Text = string.Join("  |  ", parts);
        }
        refreshCredits = UpdateAttribution;
        UpdateAttribution();
        ApplyBasemapShading();

        // Command-line overrides, applied after the basemap has set its own defaults.
        if (basemap is not null && int.TryParse(basemap, out var bi) && bi > 0)
            SelectBasemap(bi);
        if (shade is not null
            && double.TryParse(shade, System.Globalization.CultureInfo.InvariantCulture, out var sv))
        {
            shadeSlider.Value = Math.Clamp(sv, 0, 1);
            PanelIsWriting(() => shadeCheck.IsChecked = sv > 0);
            ApplyShading();
        }

        var detachButton = new Button { Content = "Detach / re-attach", Margin = new Thickness(0, 4, 0, 0), Padding = new Thickness(8, 3, 8, 3) };
        detachButton.ToolTip = UiText.DetachTip;
        async Task DetachReattach()
        {
            if (Content is not Grid g) return;
            g.Children.Remove(_map);
            await Task.Delay(400);
            g.Children.Insert(0, _map);
            _map.Focus();
        }
        detachButton.Click += async (_, _) => await DetachReattach();
        // Not a heading of its own any more -- one button is not a topic -- but the feature
        // stays: detaching is the only thing in either demo that makes the GL context go away
        // and come back, which is worth being able to do by hand.
        panel.Into(UiText.ViewTitle);
        panel.Add(detachButton);

        // No keyboard shortcuts: see the note in MapSamplePanel. PreviewKeyDown ran ahead of
        // the focused control, so every letter typed into the search box worked the map instead.

        // ---- drawing a path ----
        var drawCheck = new CheckBox
        {
            Content = "Draw a path", Foreground = Brushes.White,
            Margin = new Thickness(0, 2, 0, 2), ToolTip = UiText.DrawModeTip,
        };
        var drawNote = new TextBlock
        {
            Foreground = Brushes.Gray, FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Text = "Off. Dragging pans the map.",
        };
        var drawResult = new TextBlock
        {
            Foreground = Brushes.LightGray, FontSize = 10, TextWrapping = TextWrapping.Wrap,
        };
        var pathPoints = new List<Mapsui.MPoint>();
        MapShape? pathShape = null;

        void RedrawPath()
        {
            if (pathShape is not null) _map.Engine.Shapes.Remove(pathShape);
            pathShape = null;
            if (pathPoints.Count >= 1)
            {
                pathShape = new MapShape
                {
                    Id = "drawn path",
                    Kind = pathPoints.Count >= 2 ? ShapeKind.Polyline : ShapeKind.Point,
                    Points = pathPoints.ToArray(),
                    Stroke = new ShapeColour(1f, 0.35f, 0.15f),
                    StrokeWidthPixels = pathPoints.Count >= 2 ? 5 : 6,
                };
                _map.Engine.Shapes.Add(pathShape);
            }
            drawNote.Text = drawCheck.IsChecked == true
                ? $"On. {pathPoints.Count} point{(pathPoints.Count == 1 ? "" : "s")}; click the map to add another."
                : $"Off. {pathPoints.Count} point{(pathPoints.Count == 1 ? "" : "s")} drawn.";
            _map.Engine.InvalidateNow();
        }

        drawCheck.Checked += (_, _) => { _map.DrawMode = true; RedrawPath(); _map.Focus(); };
        drawCheck.Unchecked += (_, _) => { _map.DrawMode = false; RedrawPath(); _map.Focus(); };
        _map.GroundClicked += p => { pathPoints.Add(p); RedrawPath(); };

        var drawButtons = new WrapPanel();
        void DrawButton(string text, string tip, Action action)
        {
            var b = new Button
            {
                Content = text, Margin = new Thickness(0, 0, 4, 4),
                Padding = new Thickness(7, 2, 7, 2), FontSize = 11, ToolTip = tip,
            };
            b.Click += (_, _) => action();
            drawButtons.Children.Add(b);
        }

        DrawButton("Undo", "Remove the last point of the path.", () =>
        {
            if (pathPoints.Count > 0) pathPoints.RemoveAt(pathPoints.Count - 1);
            RedrawPath();
        });
        DrawButton("Clear", UiText.ClearTip, () =>
        {
            pathPoints.Clear();
            pathShape = null;
            _map.Engine.Shapes.Clear();
            RedrawPath();
            drawResult.Text = "";
        });
        DrawButton("Save GeoJSON", UiText.SaveTip, () => SaveShapes("geojson", drawResult));
        DrawButton("Save GPX", UiText.SaveTip, () => SaveShapes("gpx", drawResult));
        DrawButton("Load…", UiText.LoadTip, () => LoadShapes(drawResult, pathPoints, () =>
        {
            pathShape = null;
            RedrawPath();
        }));

        panel.Group(UiText.DrawTitle, UiText.DrawTip);
        panel.Add(drawCheck);
        panel.Add(drawNote);
        panel.Add(drawButtons);
        panel.Add(drawResult);

        panel.Group(UiText.ReadoutTitle, UiText.ReadoutTip);
        panel.Add(_pointerReadout);
        panel.Add(_stats);
        panel.Add(Header("Context"));
        panel.Add(_glInfo);
        panel.Add(new TextBlock
        {
            Foreground = Brushes.Gray,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
            Text = "Drag to pan · wheel to zoom · right-drag to tilt and rotate"
        });
        panel.Group(UiText.AboutTitle, UiText.AboutTip);
        panel.Add(_attribution);

        // ---- the presets, last ---------------------------------------------------------
        //
        // Last, because every switch they own has to exist before one can be applied.
        panel.Group(UiText.PresetTitle, UiText.PresetTip);
        panel.Add(presetBox);
        panel.Add(new TextBlock
        {
            Foreground = Brushes.Gray, FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Text = "Sets everything below except the sun. Changing any one of them puts this "
                 + "back to Custom.",
        });
        // Medium, so the box is telling the truth about what is on -- but applied once the
        // window is up rather than here.
        //
        // WPF installs its DispatcherSynchronizationContext when the dispatcher starts running,
        // not when the window is constructed, so inside this constructor
        // SynchronizationContext.Current is still null. The world-buildings switch is an async
        // handler that awaits OpenFreeMap's tile URL, and with no context to come back to its
        // continuation resumed on the thread pool and set a WPF property from there: "the
        // calling thread cannot access this object", before the first frame. Ticking that box
        // by hand was always fine, because by then the dispatcher is running.
        Loaded += (_, _) => presetBox.SelectedIndex = 1;

        // And then the column is put in the order it should be read in, which is not the order
        // six hundred lines of construction happen to build it in.
        panel.Reorder(UiText.PresetTitle, UiText.GoToTitle, UiText.LightTitle, UiText.ViewTitle,
                      UiText.TerrainTitle, UiText.CityTitle, "Buildings", UiText.SkyTitle,
                      UiText.GpuTitle, UiText.DrawTitle, UiText.ReadoutTitle, UiText.AboutTitle);

        var panelScroll = new ScrollViewer
        {
            Content = panel.Root,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 720,
            Width = 330
        };
        // ---- hiding the panel ----
        var showButton = new Button
        {
            Content = "› Controls", FontSize = 11, Visibility = Visibility.Collapsed,
            Margin = new Thickness(8), Padding = new Thickness(8, 3, 8, 3),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            ToolTip = UiText.HideTip,
        };
        var hideButton = new Button
        {
            Content = "‹ Hide", FontSize = 11, Margin = new Thickness(0, 0, 0, 4),
            Padding = new Thickness(6, 1, 6, 1),
            HorizontalAlignment = HorizontalAlignment.Right, ToolTip = UiText.HideTip,
        };
        panel.Root.Children.Insert(0, hideButton);

        void SetPanelVisible(bool visible)
        {
            panelScroll.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            showButton.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
            // Focus goes back to the map, so the hidden panel keeps none of it.
            _map.Focus();
        }
        hideButton.Click += (_, _) => SetPanelVisible(false);
        showButton.Click += (_, _) => SetPanelVisible(true);

        // Where the pointer is on the ground. The engine ray-marches the terrain for this, so it
        // is the elevation actually drawn rather than a plane through the view centre.
        _map.PointerOverGround += (_, ground) =>
        {
            if (ground is null) { _pointerReadout.Text = "past the horizon"; return; }
            var (lon, lat) = TileRidge.Geo.GeoJson.ToLonLat(ground.X, ground.Y);
            var metres = _map.Engine.GroundMetresAt(ground.X, ground.Y);
            _pointerReadout.Text = $"{Math.Abs(lat):F5}°{(lat >= 0 ? 'N' : 'S')}"
                                 + $"  {Math.Abs(lon):F5}°{(lon >= 0 ? 'E' : 'W')}"
                                 + (metres is { } m ? $"   {m:F0} m" : "   elevation loading");
        };

        var grid = new Grid();
        grid.Children.Add(_map);
        grid.Children.Add(panelScroll);
        grid.Children.Add(showButton);
        Content = grid;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            if (!_loggedDepth && _map.Engine.DepthBits >= 0 && _map.Engine.IsInitialized)
            {
                _loggedDepth = true;
                // Terrain depends on depth testing; 0 bits would mean it silently does nothing.
                Console.WriteLine($"[TileRidge] framebuffer depth: {_map.Engine.DepthBits} bits");
                foreach (var c in _caches)
                    Console.WriteLine($"[TileRidge] tile cache: {c}");
            }

            var s = _map.Engine.LastFrame;
            var groundM = _map.Camera.GroundHeight <= 0 ? 0
                : _map.Camera.GroundHeight / Math.Max(MercatorElevation.UnitsPerMetre(_map.Camera.CenterY) * Math.Max(_map.Engine.TerrainOptions.Exaggeration, 1e-6), 1e-6);
            gpuStatus.Text = GpuStatusText();
            _stats.Text = $"{s}\npitch {_map.Camera.Pitch:F1}°  bearing {_map.Camera.Bearing:F0}°\nres {_map.Camera.Resolution:F2} m/px  {_map.Camera.Projection}\nground {groundM:F0} m  dem {_map.Engine.Terrain.CachedTiles} tiles  depth {_map.Engine.DepthBits}b\n{BuildingStatus()}{CacheStatus()}";
            // Keys and right-drag also change the camera, so follow it rather than only driving it.
            if (Math.Abs(pitchSlider.Value - _map.Camera.Pitch) > 0.5) pitchSlider.Value = _map.Camera.Pitch;
            var bearing = ((_map.Camera.Bearing % 360) + 360) % 360;
            if (Math.Abs(bearingSlider.Value - bearing) > 0.5) bearingSlider.Value = bearing;
        };
        timer.Start();

        Loaded += (_, _) => _map.Focus();
    }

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
            lines.Add($"! {f.Name}: asked {f.Requested}, got {f.Active}" + (f.Reason.Length > 0 ? $" \u2014 {f.Reason}" : ""));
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
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 6, 0, 0)
    };
}
