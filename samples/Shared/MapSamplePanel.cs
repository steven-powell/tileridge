using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TileRidge.Avalonia;
using TileRidge.Data;
using TileRidge.Gl;
using TileRidge.Weather;
using System.IO;
using TileRidge.Camera;
using TileRidge.Scene;
using TileRidge.Interop;
using TileRidge.Terrain;
using TileRidge.Tiles;
using TileRidge.Geo;
using global::Avalonia.Platform.Storage;

namespace TileRidge.Samples;

/// <summary>
/// The sample's whole control panel, built against <see cref="ITileRidgeView"/> so that the OpenGL
/// and Vulkan samples share one copy of it.
///
/// A second copy would drift. It already has once in this project: the WPF sample's basemap
/// switch lost the roads overlay because the two copies were edited separately, and nothing
/// noticed until someone looked at the map.
/// </summary>
public sealed class MapSamplePanel
{
    private readonly ITileRidgeView _map;
    private WeatherOverlay? _realWeather;
    private bool _loggedDepth;
    private readonly TextBlock _stats = new() { Foreground = Brushes.White, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
    private readonly TextBlock _attribution = new() { Foreground = Brushes.LightGray, FontSize = 10, TextWrapping = TextWrapping.Wrap };
    /// <summary>Where the pointer is on the ground: latitude, longitude and elevation.</summary>
    private readonly TextBlock _buildingReadout = new()
    {
        Foreground = Brushes.Gainsboro, FontFamily = new FontFamily("Consolas"), FontSize = 11,
    };

    private readonly TextBlock _pointerReadout = new()
    {
        Foreground = Brushes.Aqua, FontFamily = new FontFamily("Consolas"), FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Text = "move the pointer over the map",
    };

    private readonly TextBlock _glInfo = new() { Foreground = Brushes.LightGreen, FontFamily = new FontFamily("Consolas"), FontSize = 11, TextWrapping = TextWrapping.Wrap };

    /// <summary>
    /// The disk caches this sample created, kept so the status line can show whether caching is
    /// actually doing anything. A cache that silently does nothing looks exactly like one that
    /// works, which is the failure mode worth making visible.
    /// </summary>
    private readonly List<DiskTileCache> _caches = new();

    /// <summary>
    /// The searchable place list, loaded the first time something looks for one.
    ///
    /// Lazy on purpose. The file is three quarters of a megabyte and on the web it is fetched
    /// over the network, so loading it at start-up would delay the first frame of the map for a
    /// box most people never type in.
    /// </summary>
    private TileRidge.Places.PlaceIndex? _places;
    private bool _placeLoadTried;
    private string? _placeLoadError;
    private IReadOnlyList<TileRidge.Places.Place>? _searchHits;

    /// <summary>
    /// Writes everything on the map to a file the user picks.
    ///
    /// Everything, not only the drawn path: a file loaded earlier is still on the map, so saving
    /// after loading gives back what came in. GeoJSON is the format this demo defaults to; GPX
    /// is offered because a path is what GPX is for, and it carries the elevation and the time
    /// that GeoJSON has no place for.
    /// </summary>
    private async void SaveShapes(string extension, TextBlock result)
    {
        try
        {
            var shapes = _map.Engine.Shapes.Shapes.ToList();
            if (shapes.Count == 0) { result.Text = "Nothing drawn to save."; return; }

            var top = TopLevel.GetTopLevel(_map.AsControl);
            if (top is null) { result.Text = "No window to open a file dialog from."; return; }

            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save the drawn shapes",
                SuggestedFileName = $"path.{extension}",
                DefaultExtension = extension,
            });
            if (file is null) { result.Text = "Save cancelled."; return; }

            var format = extension == "gpx" ? ShapeFormat.Gpx : ShapeFormat.GeoJson;
            var text = ShapeFile.Write(shapes, format);
            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(text);
            result.Text = $"Saved {shapes.Count} shape{(shapes.Count == 1 ? "" : "s")}"
                        + $" to {file.Name} ({text.Length:N0} characters).";
        }
        catch (Exception ex)
        {
            result.Text = $"Could not save: {ex.Message}";
        }
    }

    /// <summary>
    /// Reads a GeoJSON or GPX file and draws everything in it.
    ///
    /// The format is sniffed from the content rather than the extension, and the reader covers
    /// the whole of each format rather than only the parts this panel writes — a polygon with
    /// holes, a nested GeometryCollection, a GPX file of several track segments.
    /// </summary>
    private async void LoadShapes(TextBlock result, List<Mapsui.MPoint> pathPoints, Action redraw)
    {
        try
        {
            var top = TopLevel.GetTopLevel(_map.AsControl);
            if (top is null) { result.Text = "No window to open a file dialog from."; return; }

            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open a GeoJSON or GPX file",
                AllowMultiple = false,
            });
            if (files.Count == 0) { result.Text = "Load cancelled."; return; }

            await using var stream = await files[0].OpenReadAsync();
            using var reader = new StreamReader(stream);
            var text = await reader.ReadToEndAsync();
            var shapes = ShapeFile.Read(text);

            // The drawn path and a loaded file are two different things, so loading does not
            // silently take over the path being drawn.
            pathPoints.Clear();
            _map.Engine.Shapes.Clear();
            redraw();
            _map.Engine.Shapes.AddRange(shapes);

            var extent = _map.Engine.Shapes.Extent();
            if (extent is not null)
            {
                _map.Camera.CenterX = extent.Centroid.X;
                _map.Camera.CenterY = extent.Centroid.Y;
                // Fit it, with a margin, and never closer than a quarter of a metre a pixel.
                var span = Math.Max(extent.Width, extent.Height);
                if (span > 0)
                    _map.Camera.Resolution = Math.Max(span / Math.Max(_map.Camera.Width, 1) * 1.4, 0.25);
            }
            _map.Engine.InvalidateNow();

            var kinds = shapes.GroupBy(s => s.Kind)
                              .Select(g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}")
                              .ToList();
            result.Text = shapes.Count == 0
                ? $"{files[0].Name} held nothing this map can draw."
                : $"Loaded {files[0].Name}: {string.Join(", ", kinds)}.";
        }
        catch (Exception ex)
        {
            result.Text = $"Could not load: {ex.Message}";
        }
    }

    /// <summary>How many entries at the front of the list are curated landmarks.</summary>
    private static int LandmarkCount => NotablePlaces.All.Count();

    private readonly Dictionary<string, double> _landmarkResolutions = new(StringComparer.Ordinal);

    private TileRidge.Places.PlaceIndex? Places()
    {
        if (_places is not null || _placeLoadTried) return _places;
        _placeLoadTried = true;

        // The landmarks exist whether or not the baked list does, so they are built first and
        // the file merely adds to them. A build shipped without places.bin.gz still has a
        // working "Go to" — and none of these is a settlement, so none of them is in GeoNames.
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

    public MapSamplePanel(ITileRidgeView map) => _map = map;

    /// <summary>
    /// Whether <see cref="Build"/> applies the Medium preset as it finishes. True in the demos,
    /// so the box at the top of the panel is telling the truth about what is on.
    ///
    /// Tests turn it off. Medium ticks World buildings, which goes to OpenFreeMap for its tile
    /// URL, and a headless test has no business making a network call -- nor any business
    /// failing when that call does.
    /// </summary>
    public bool ApplyStartupPreset { get; set; } = true;

    /// <summary>Says when the city is rebuilding, which both building switches cause.</summary>
    private TextBlock? _buildingStatus;

    /// <summary>
    /// The drawing controls, which live in a flyout behind the pen. A flyout's content is not
    /// in the tree until it is opened, so this is how anything else reaches them.
    /// </summary>
    public StackPanel? DrawPalette { get; private set; }

    /// <summary>
    /// The row of icon buttons over the bottom-right corner of the map: the pen, and whatever
    /// else a host adds. A sample that can read its own frames back puts a disk button here.
    /// </summary>
    public StackPanel CornerBar { get; } = new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 6,
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(0, 0, 14, 14),
    };

    /// <summary>
    /// Builds the panel and lays it over the map. The host supplies the window around it, and
    /// anything only one backend has.
    /// </summary>
    /// <param name="start">Optional "x,y,resolution[,pitch]" in EPSG:3857, from the command line.</param>
    /// <param name="basemap">Optional basemap index, so a start state can be chosen without clicking.</param>
    /// <param name="shade">Optional relief shading strength, overriding the basemap's own default.</param>
    /// <param name="extraSections">Sections only one host has, added before the readouts.</param>
    public Control Build(string? start = null, string? basemap = null, string? shade = null,
                         IEnumerable<Control>? extraSections = null, string? bounds = null)
    {
        // --bounds lon,lat,km holds the map to a square around a place, or
        // --bounds west,south,east,north to give the rectangle outright.
        if (bounds is not null)
        {
            var b = bounds.Split(',');
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            if (b.Length == 3
                && double.TryParse(b[0], ci, out var blon) && double.TryParse(b[1], ci, out var blat)
                && double.TryParse(b[2], ci, out var bkm))
            {
                _map.Engine.Camera.Bounds = MapBounds.Around(blon, blat, bkm);
            }
            else if (b.Length == 4
                && double.TryParse(b[0], ci, out var w) && double.TryParse(b[1], ci, out var so)
                && double.TryParse(b[2], ci, out var e) && double.TryParse(b[3], ci, out var no))
            {
                _map.Engine.Camera.Bounds = new MapBounds(w, so, e, no);
            }
            // Open in the middle of it, or the opening view is clamped to a corner.
            if (_map.Engine.Camera.Bounds is { } set)
            {
                var (x0, y0, x1, y1) = set.ToProjected();
                _map.Camera.CenterX = (x0 + x1) / 2;
                _map.Camera.CenterY = (y0 + y1) / 2;
                _map.Camera.Resolution = Math.Max((x1 - x0) / Math.Max(_map.Camera.Width, 1), 1);
            }
        }
        // Made first because the detach button and the key handler both need it, long before
        // its children exist.
        var root = new Grid();

        // Mount Rainier, where the 3D ground is actually visible. "Amsterdam" is one click away.
        _map.Camera.CenterX = -13554253;
        _map.Camera.CenterY = 5912730;
        _map.Camera.Resolution = 24;
        _map.Camera.Pitch = 55;
        _map.Camera.MaxPitch = MapCamera.PitchCeiling;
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
        const string userAgent = "TileRidge-Sample/0.1 (+https://github.com/steven-powell/tileridge)";
        // Aerial photography by default — it is what makes the 3D ground read as real terrain.
        _map.SetTileSource(Cached(Basemaps.Sentinel2Cloudless(userAgent)));
        // No overlay by default: the startup basemap is free, and the only global labels
// layer available is Esri's. Tick "Roads and labels" to turn one on.
        // Elevation from the public AWS Terrain Tiles set; see the README for attribution.
        _map.Engine.SetTerrainSource(Cached(TerrainSource.AwsTerrarium(userAgent)));

        var pitchSlider = new Slider { Minimum = 0, Maximum = MapCamera.PitchCeiling, Value = 0, Width = 180 };
        ToolTip.SetTip(pitchSlider, UiText.PitchTip);
        pitchSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty)
                _map.Engine.SetPitch(pitchSlider.Value);
        };

        var bearingSlider = new Slider { Minimum = 0, Maximum = 360, Value = 0, Width = 180 };
        ToolTip.SetTip(bearingSlider, UiText.BearingTip);
        bearingSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty)
                _map.Engine.SetBearing(bearingSlider.Value);
        };

        var panel = new SectionStack(width: 288);

        // ---- the groups, declared in the order they are shown --------------------------
        //
        // All of them up front, because the order this method builds controls in has nothing to
        // do with where they belong: the spin slider is made next to the basemap list, the
        // facade switch next to the sun. Everything below routes into a group by name.
        //
        // The presets first, because one choice there sets most of what follows. Then the
        // search box. Then the sun, which the presets deliberately do not touch -- the time of
        // day is something you are choosing to look at, not a quality setting -- and then
        // everything else.
        panel.Group(UiText.PresetTitle, UiText.PresetTip);
        panel.Group(UiText.GoToTitle, UiText.GoToTip);
        panel.Group(UiText.LightTitle, UiText.LightTip);
        panel.Group(UiText.ViewTitle, UiText.ViewTip);
        panel.Group(UiText.TerrainTitle, UiText.TerrainTip);
        panel.Group(UiText.CityTitle, UiText.CityTip);
        panel.Group("Trees", UiText.TreesTip);
        panel.Group(UiText.WeatherTitle, UiText.WeatherTip);
        panel.Group(UiText.RealWeatherTitle, UiText.RealWeatherTip);
        panel.Group(UiText.SkyTitle, UiText.SkyTip);
        panel.Group("Markers & vector layers", UiText.MarkersTip);
        panel.Group(UiText.GpuTitle, UiText.GpuTip);
        panel.Group(UiText.ReadoutTitle, UiText.ReadoutTip);
        panel.Group(UiText.AboutTitle, UiText.AboutTip);

        // ---- the presets ------------------------------------------------------------
        //
        // One box that sets most of the panel, because most of the panel is quality: nobody
        // wants to tick nine things to see what the renderer can do, and nobody wants to untick
        // nine to get a frame rate back on a laptop.
        //
        // Built here, at the top, and filled in from the bottom: every switch a preset owns
        // registers itself where it is created, further down this method, which is the only way
        // to keep the table beside the controls it names. The table IS the three values passed
        // to Own -- low, medium, high -- so adding a feature is one more Own call rather than an
        // edit in three places that have to agree.
        //
        // The sun is deliberately not in it. What time it is is something a person is choosing
        // to look at, not a quality setting, and a preset that reset it would throw away the
        // thing they had just set up.
        var presetBox = new ComboBox { Width = 180 };
        ToolTip.SetTip(presetBox, UiText.PresetTip);
        foreach (var label in new[] { "Low", "Medium", "High", "Custom" }) presetBox.Items.Add(label);

        // Raised while a preset is writing itself into the controls, so their own handlers can
        // tell the preset's work from a person's. Without it, picking High would set the first
        // switch, that switch would report a change, the box would drop to Custom, and the
        // remaining switches would be set under a label reading Custom.
        var applyingPreset = false;
        var presetSetters = new List<Action<int>>();

        void MarkCustom()
        {
            if (!applyingPreset) presetBox.SelectedIndex = 3;
        }

        /// <summary>
        /// Runs something that writes the panel's own controls without a person having touched
        /// them, so the preset box does not read it as one.
        ///
        /// The card's auto-configure does this -- it sets four widgets at once and the panel has
        /// to show what it chose -- and so does the tree loader when it reports back whether the
        /// models actually arrived. Neither is the user changing a setting, and before this both
        /// dropped the box to Custom on their own.
        /// </summary>
        void PanelIsWriting(Action write)
        {
            var was = applyingPreset;
            applyingPreset = true;
            try { write(); }
            finally { applyingPreset = was; }
        }

        // A switch the presets own. The three values are its Low, Medium and High settings.
        void Own(CheckBox box, bool low, bool medium, bool high)
        {
            presetSetters.Add(level => box.IsChecked = level switch { 0 => low, 1 => medium, _ => high });
            box.IsCheckedChanged += (_, _) => MarkCustom();
        }

        void OwnSlider(Slider slider, double low, double medium, double high)
        {
            presetSetters.Add(level => slider.Value = level switch { 0 => low, 1 => medium, _ => high });
            slider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) MarkCustom(); };
        }

        void OwnChoice(ComboBox box, int low, int medium, int high)
        {
            presetSetters.Add(level => box.SelectedIndex = level switch { 0 => low, 1 => medium, _ => high });
            box.SelectionChanged += (_, _) => MarkCustom();
        }

        // Focus goes back to the map when the list closes. A focused ComboBox takes the wheel,
        // so scrolling the column with the pointer over this box would step through the presets
        // instead of scrolling.
        presetBox.DropDownClosed += (_, _) => _map.FocusMap();
        presetBox.SelectionChanged += (_, _) =>
        {
            // Custom is a label for "none of the three", not a fourth setting: picking it
            // changes nothing on purpose, because what it describes is whatever is already on.
            var level = presetBox.SelectedIndex;
            if (level < 0 || level > 2) return;
            applyingPreset = true;
            try { foreach (var set in presetSetters) set(level); }
            finally { applyingPreset = false; }
        };
        panel.Into(UiText.ViewTitle);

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
            var btn = new Button { Content = label, Margin = new Thickness(0, 0, 4, 4), FontSize = 11 };
            ToolTip.SetTip(btn, UiText.PerspectiveTip);
            var perspective = p;
            btn.Click += (_, _) =>
            {
                _map.SetPerspective(perspective);
                pitchSlider.Value = perspective.Settings().Pitch;
                _map.FocusMap();
            };
            buttons.Children.Add(btn);
        }
        panel.Add(buttons);

        panel.Add(Header("Pitch"));
        panel.Add(pitchSlider);
        panel.Add(Header("Bearing"));
        panel.Add(bearingSlider);
        // ---- terrain ----
        panel.Into(UiText.TerrainTitle);

        var terrainCheck = new CheckBox { Content = "3D ground", IsChecked = true, Foreground = Brushes.White };
        ToolTip.SetTip(terrainCheck, UiText.TerrainOnTip);
        var exagLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "Exaggeration 1.0x" };
        var exagSlider = new Slider { Minimum = 0, Maximum = 3, Value = 1, Width = 180 };
        ToolTip.SetTip(exagSlider, UiText.ExaggerationTip);

        void ApplyTerrain()
        {
            _map.Engine.SetTerrainEnabled(terrainCheck.IsChecked == true);
            _map.Engine.TerrainOptions.Exaggeration = exagSlider.Value;
            exagLabel.Text = $"Exaggeration {exagSlider.Value:F1}x";
        }
        terrainCheck.IsCheckedChanged += (_, _) => ApplyTerrain();
        exagSlider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplyTerrain(); };

        panel.Add(terrainCheck);
        Own(terrainCheck, low: false, medium: true, high: true);
        panel.Add(exagLabel);
        panel.Add(exagSlider);

        // ---- searching for a place by name ----
        // The landmark buttons below are a handful of views chosen for how they look. This is the
        // other thing a map needs: somewhere to type "whitehorse" and be taken there.
        var searchBox = new TextBox
        {
            PlaceholderText = "Search a town or city…",
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 2),
        };
        ToolTip.SetTip(searchBox, UiText.SearchTip);
        var searchResults = new ListBox
        {
            MaxHeight = 150,
            FontSize = 11,
            Background = Brushes.Transparent,
            Foreground = Brushes.White,
            IsVisible = false,
        };
        ToolTip.SetTip(searchResults, UiText.SearchTip);
        var searchNote = new TextBlock
        {
            Foreground = Brushes.Gray, FontSize = 10, TextWrapping = TextWrapping.Wrap,
        };

        void GoTo(double lat, double lon, double resolution)
        {
            var p = TileRidge.Geo.GeoJson.ToMercator(lon, lat);
            _map.Camera.CenterX = p.X;
            _map.Camera.CenterY = p.Y;
            _map.Camera.Resolution = resolution;
            // Deliberately NOT ClearCache(): throwing the textures away guarantees a black
            // screen on every jump, and makes coming back to a place as slow as the first visit.
            // The cache is bounded by its own eviction.
            _map.Engine.InvalidateNow();
            _map.FocusMap();
        }

        // The list starts with the landmarks, so an empty box offers the views this sample was
        // built around rather than nothing at all.
        // Nothing is listed until something is typed. The standing list of landmarks was a
        // third of the panel showing places nobody had asked for; the results that appear while
        // you type are a different thing and they stay.
        void ClearResults()
        {
            var index = Places();
            _searchHits = [];
            searchResults.ItemsSource = null;
            searchResults.IsVisible = false;
            searchNote.Text = index is null
                ? (_placeLoadError ?? "")
                : $"{index.Count:N0} places. Start typing.";
        }

        // On the property rather than on TextChanged. TextChanged does not reach a control that
        // has never been shown, which is exactly the case a headless test is, and the point of
        // the test is to catch a search box that has quietly stopped searching.
        searchBox.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty) return;
            var index = Places();
            if (index is null)
            {
                searchNote.Text = _placeLoadError ?? "Loading the place list…";
                return;
            }
            var typed = searchBox.Text ?? "";
            if (typed.Trim().Length < 2) { ClearResults(); return; }
            var hits = index.Search(typed, 10);
            searchResults.ItemsSource = hits
                .Select(h => $"{h.Describe()}{(h.Population > 0 ? $"   {h.Population:N0}" : "")}")
                .ToList();
            searchResults.IsVisible = hits.Count > 0;
            searchNote.Text = hits.Count == 0 ? "Nothing of that name." : index.Attribution;
            _searchHits = hits;
        };
        searchResults.SelectionChanged += (_, _) =>
        {
            var i = searchResults.SelectedIndex;
            if (_searchHits is null || i < 0 || i >= _searchHits.Count) return;
            var hit = _searchHits[i];
            // A landmark carries the zoom it was chosen for; a town gets a street-level view,
            // which is what someone who typed its name wants.
            GoTo(hit.Latitude, hit.Longitude, _landmarkResolutions.GetValueOrDefault(hit.Name, 4));
        };

        panel.Into(UiText.GoToTitle);
        panel.Add(searchBox);
        panel.Add(searchResults);
        panel.Add(searchNote);
        ClearResults();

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
            Content = "Traffic and people",
            IsChecked = true,
            Foreground = Brushes.White,
            IsEnabled = city is not null,
        };
        ToolTip.SetTip(trafficCheck, UiText.CityBakedTip);
        trafficCheck.IsCheckedChanged += (_, _) =>
        {
            _map.Engine.ShowMovers = trafficCheck.IsChecked == true;
            _map.Engine.InvalidateNow();
        };
        if (city is not null)
        {
            panel.Into(UiText.CityTitle);
            panel.Add(new TextBlock
            {
                Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(0, 0, 0, 4),
                Text = $"{city.Name}: {city.BuildingCount} buildings, " +
                       $"{city.CarCount} cars, {city.WalkerCount} on foot\n" +
                       "Press \"Amsterdam 3D\" above to fly there.",
            });
            panel.Add(trafficCheck);
            Own(trafficCheck, low: false, medium: false, high: true);
        }

        // ---- streamed 3D buildings -----------------------------------------
        // The attribution builder is declared further down, with the basemap table it reads;
        // this is a forward handle so turning the buildings on can refresh the credit line.
        Action? refreshAttribution = null;
        // Assigned where the weather group is built, which is far below the compass switch that
        // also needs it. There is one vector slot and two things that want to draw into it.
        Action? updateVectorSource = null;
        var worldBuildingsLabel = new TextBlock
        {
            Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(0, 0, 0, 4),
            TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
            Text = "Off. Footprints from OpenFreeMap, anywhere in the world.",
        };
        var worldBuildings = new CheckBox { Content = "World buildings", IsChecked = false, Foreground = Brushes.White };
        ToolTip.SetTip(worldBuildings, UiText.WorldBuildingsTip);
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

        panel.Into(UiText.CityTitle);
        panel.Add(Header("World buildings"));
        panel.Add(worldBuildings);
        Own(worldBuildings, low: false, medium: true, high: true);
        panel.Add(worldBuildingsLabel);

        // ---- roads drawn as geometry ---------------------------------------
        //
        // Off until asked for, and only drawn close in, so the checkbox on its own looks like it
        // does nothing from a city-wide view. The label says where to go and what to expect.
        var roadGeometry = new CheckBox
        {
            Content = "Roads and pavements",
            IsChecked = false,
            Foreground = Brushes.White,
        };
        ToolTip.SetTip(roadGeometry, UiText.RoadsTip);
        var roadGeometryNote = new TextBlock
        {
            Foreground = Brushes.Gray, FontSize = 10, Margin = new Thickness(0, 0, 0, 4),
            TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
            Text = "Needs world buildings on, and a close view \u2014 under 0.8 m a pixel.",
        };
        var markingsCheck = new CheckBox
        {
            Content = "Lane markings",
            IsChecked = true,
            Foreground = Brushes.White,
            IsEnabled = false,
        };
        ToolTip.SetTip(markingsCheck, UiText.RoadMarkingsTip);
        var pavementsCheck = new CheckBox
        {
            Content = "Pavements",
            IsChecked = true,
            Foreground = Brushes.White,
            IsEnabled = false,
        };
        ToolTip.SetTip(pavementsCheck, UiText.PavementsTip);
        var stopLinesCheck = new CheckBox
        {
            Content = "Stop lines at junctions",
            IsChecked = true,
            Foreground = Brushes.White,
            IsEnabled = false,
        };
        ToolTip.SetTip(stopLinesCheck, UiText.StopLinesTip);

        roadGeometry.IsCheckedChanged += (_, _) =>
        {
            var on = roadGeometry.IsChecked == true;
            _map.Engine.Roads.Enabled = on;
            markingsCheck.IsEnabled = on;
            pavementsCheck.IsEnabled = on;
            stopLinesCheck.IsEnabled = on;
            _map.FocusMap();
        };
        markingsCheck.IsCheckedChanged += (_, _) =>
        {
            _map.Engine.Roads.Markings = markingsCheck.IsChecked == true;
            _map.FocusMap();
        };
        pavementsCheck.IsCheckedChanged += (_, _) =>
        {
            _map.Engine.Roads.Pavements = pavementsCheck.IsChecked == true;
            _map.FocusMap();
        };
        stopLinesCheck.IsCheckedChanged += (_, _) =>
        {
            _map.Engine.Roads.StopLines = stopLinesCheck.IsChecked == true;
            _map.FocusMap();
        };

        panel.Add(Header("Roads on the ground"));
        panel.Add(roadGeometry);
        Own(roadGeometry, low: false, medium: true, high: true);
        panel.Add(roadGeometryNote);
        panel.Add(markingsCheck);
        panel.Add(pavementsCheck);
        panel.Add(stopLinesCheck);

        // ---- water ---------------------------------------------------------
        var waterCheck = new CheckBox
        {
            Content = "Water surface",
            IsChecked = false,
            Foreground = Brushes.White,
        };
        ToolTip.SetTip(waterCheck, UiText.WaterTip);
        var waterNote = new TextBlock
        {
            Foreground = Brushes.Gray, FontSize = 10, Margin = new Thickness(0, 0, 0, 4),
            TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
            Text = "Needs world buildings on. Tilt towards the horizon to see it reflect — "
                 + "looked straight down into, water is only two per cent a mirror.",
        };
        var poolsCheck = new CheckBox
        {
            Content = "Swimming pools",
            IsChecked = false,
            Foreground = Brushes.White,
            IsEnabled = false,
        };
        ToolTip.SetTip(poolsCheck, UiText.WaterPoolsTip);
        waterCheck.IsCheckedChanged += (_, _) =>
        {
            var on = waterCheck.IsChecked == true;
            _map.Engine.Water.Enabled = on;
            poolsCheck.IsEnabled = on;
            _map.FocusMap();
        };
        poolsCheck.IsCheckedChanged += (_, _) =>
        {
            _map.Engine.Water.SwimmingPools = poolsCheck.IsChecked == true;
            _map.FocusMap();
        };

        panel.Add(Header("Water"));
        panel.Add(waterCheck);
        Own(waterCheck, low: false, medium: true, high: true);
        panel.Add(waterNote);
        panel.Add(poolsCheck);

        // ---- fetch this view from OpenStreetMap ----------------------------
        //
        // Worth a slow query because of what it brings that the streamed tiles cannot: the tiles
        // carry a height and a colour and no building type at all, so "what is this building for"
        // has to be inferred there from whatever polygon happens to lie over the footprint --
        // which works in a suburb and poorly in a dense centre. Overpass returns OpenStreetMap's
        // own `building` tag, which says outright, and its `roof:shape` with it.
        var fetchLabel = new TextBlock
        {
            Foreground = Brushes.Gray, FontSize = 10, Margin = new Thickness(0, 0, 0, 4),
            TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
            Text = "Asks OpenStreetMap for this view. Takes about a minute.",
        };
        var fetchButton = new Button { Content = "Fetch this view", FontSize = 11 };
        ToolTip.SetTip(fetchButton, UiText.FetchCityTip);
        var fetchCancel = new Button { Content = "Stop", FontSize = 11, IsVisible = false };
        ToolTip.SetTip(fetchCancel, "Gives up on the fetch. The map is left as it is.");
        CancellationTokenSource? fetching = null;

        fetchButton.Click += async (_, _) =>
        {
            if (fetching is not null) return;
            var engine = _map.Engine;
            // Around the view centre, not around the bounding box of what is visible. On a
            // tilted view that box runs to the horizon and its centre sits far up the screen,
            // so a district fetched from it would arrive somewhere ahead of where the map is
            // pointed. Half a span each way from the centre, which Clamp then holds to its own
            // maximum whatever is asked for.
            var half = engine.Camera.Resolution
                     * Math.Min(engine.Camera.Width, engine.Camera.Height) * 0.5;
            var (west, south) = TileRidge.Geo.GeoJson.ToLonLat(
                engine.Camera.CenterX - half, engine.Camera.CenterY - half);
            var (east, north) = TileRidge.Geo.GeoJson.ToLonLat(
                engine.Camera.CenterX + half, engine.Camera.CenterY + half);
            var box = OverpassCity.Clamp(south, west, north, east);

            fetching = new CancellationTokenSource();
            fetchButton.IsEnabled = false;
            fetchCancel.IsVisible = true;
            fetchLabel.Text = $"Asking OpenStreetMap for {box.South:F4},{box.West:F4} to "
                            + $"{box.North:F4},{box.East:F4}...";
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd(
                    "TileRidge-Sample/0.1 (+https://github.com/steven-powell/tileridge)");

                var token = fetching.Token;
                // Off the UI thread, and the progress lines come back onto it.
                var result = await Task.Run(() => OverpassCity.FetchAsync(
                    http, "Fetched view", box.South, box.West, box.North, box.East,
                    progress: line => global::Avalonia.Threading.Dispatcher.UIThread.Post(
                        () => fetchLabel.Text = line),
                    cancellationToken: token), token);

                if (result.Json.Length == 0)
                {
                    fetchLabel.Text = "OpenStreetMap would not answer. Try again in a minute.";
                }
                else if (result.Buildings == 0)
                {
                    fetchLabel.Text = "Nothing built here. Try a town.";
                }
                else
                {
                    using var stream = OverpassCity.ToStream(result.Json);
                    var fetched = CityScene.Load(stream);
                    engine.Scene = fetched;
                    engine.ShowMovers = trafficCheck.IsChecked == true;

                    // The streamed world buildings cover the same ground, from the same survey,
                    // so leaving both on draws every footprint twice in the same place and the
                    // two copies fight in the depth buffer. Switched off rather than quietly
                    // overlapped, and the label says so.
                    var wasOn = worldBuildings.IsChecked == true;
                    if (wasOn) worldBuildings.IsChecked = false;

                    // Roofs are only mentioned when they are switched on. "0 with a pitched
                    // roof" on a map that was never going to draw one reads as a fault.
                    var roofNote = engine.Roofs.Enabled
                        ? $"{fetched.RoofedCount} with a pitched roof, "
                        : "";
                    fetchLabel.Text =
                        $"{fetched.BuildingCount} buildings, {fetched.ClassifiedCount} identified "
                        + $"by their own tags, {roofNote}{fetched.StreetCount} streets. "
                        + $"{result.Elapsed.TotalSeconds:F0}s."
                        + (wasOn ? "\nWorld buildings switched off: these are the same footprints."
                                 : "");
                    refreshAttribution?.Invoke();
                    engine.InvalidateNow();
                }
            }
            catch (OperationCanceledException)
            {
                fetchLabel.Text = "Stopped.";
            }
            catch (Exception ex)
            {
                fetchLabel.Text = $"Could not fetch: {ex.GetType().Name}.";
            }
            finally
            {
                fetching.Dispose();
                fetching = null;
                fetchButton.IsEnabled = true;
                fetchCancel.IsVisible = false;
            }
        };
        fetchCancel.Click += (_, _) => fetching?.Cancel();

        panel.Add(Header("From OpenStreetMap"));
        panel.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { fetchButton, fetchCancel },
        });
        panel.Add(fetchLabel);

        // ---- markers -------------------------------------------------------
        var markerLabel = new TextBlock
        {
            Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(0, 0, 0, 4),
            TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
            Text = "Off. Pins stand on the terrain; click one.",
        };
        var markerCheck = new CheckBox { Content = "Markers", IsChecked = false, Foreground = Brushes.White };
        ToolTip.SetTip(markerCheck, UiText.MarkersTip);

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

        markerCheck.IsCheckedChanged += (_, _) => ApplyMarkers();
        _map.Engine.MarkerClicked += marker =>
            markerLabel.Text = $"Clicked: {marker.Id ?? "(unnamed)"}"
                             + (marker.GroundMetres is { } gm ? $"  at {gm:F0} m" : "");

        // ---- Mapsui's own vector layers ---------------------------------------
        var vectorLabel = new TextBlock
        {
            Foreground = Brushes.Gray, FontSize = 10, Margin = new Thickness(0, 0, 0, 4),
            TextWrapping = TextWrapping.Wrap,
            Text = "Off. Mapsui styles these; this engine composites them.",
        };
        var vectorCheck = new CheckBox
        {
            Content = "Mapsui vector layers", IsChecked = false, Foreground = Brushes.White,
        };
        ToolTip.SetTip(vectorCheck, UiText.VectorLayersTip);
        vectorCheck.IsCheckedChanged += (_, _) =>
        {
            var engine = _map.Engine;
            if (vectorCheck.IsChecked != true)
            {
                engine.ClearVectorSource();
                if (_compass is not null && _realWeather is { } weather)
                    foreach (var roseLayer in _compass.Map.Layers.ToList())
                        weather.Map.Layers.Remove(roseLayer);
                _compass?.Dispose();
                _compass = null;
                updateVectorSource?.Invoke();
                vectorLabel.Text = "Off. Mapsui styles these; this engine composites them.";
            }
            else
            {
                // The layer rather than the bare features: Mapsui walks a Features sequence once,
                // when it is set, so a rose handed over directly would stay where the camera was
                // when it was switched on.
                _compass?.Dispose();
                _compass = new TileRidge.Overlays.CompassRoseLayer(engine);
                // Into the panel's one Mapsui map rather than a map of its own. There is a
                // single vector slot, so a rose that replaced the source would take the
                // weather's icons and arrows off the screen with it.
                if (_realWeather is { } weather)
                    foreach (var roseLayer in _compass.Map.Layers.ToList())
                        weather.Map.Layers.Add(roseLayer);
                updateVectorSource?.Invoke();
                vectorLabel.Text =
                    $"On. {_compass.Map.UnsupportedLayers().Count} Mapsui layer(s) drawn by Mapsui.";
            }
            engine.InvalidateNow();
            _map.FocusMap();
        };

        // ---- traffic on the streamed roads ------------------------------------
        // The baked district has its own streets. This reads the roads out of the very vector
        // tiles the buildings arrive in, so there is traffic wherever the source has data.
        var streamedTraffic = new CheckBox
        {
            Content = "Traffic on streamed roads", IsChecked = false, Foreground = Brushes.White,
        };
        ToolTip.SetTip(streamedTraffic, UiText.TrafficTip);
        var streamedTrafficLabel = new TextBlock
        {
            Foreground = Brushes.Gray, FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Text = "Off. Needs the streamed buildings; zoom in to a city.",
        };
        streamedTraffic.IsCheckedChanged += (_, _) =>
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
            // Reading the roads means fetching every building tile again, because a tile decoded
            // without them cannot grow them later. They come from the disk cache, so this costs
            // decoding rather than downloads.
            streamedTrafficLabel.Text = on
                ? "On. The tiles are being read again for their roads."
                : "Off. Needs the streamed buildings; zoom in to a city.";
            _map.Engine.InvalidateNow();
            _map.FocusMap();
        };
        panel.Add(streamedTraffic);
        panel.Add(streamedTrafficLabel);

        panel.Into("Markers & vector layers");
        panel.Add(Header("Markers"));
        panel.Add(markerCheck);
        panel.Add(markerLabel);

        panel.Add(Header("Mapsui vector layers"));
        panel.Add(vectorCheck);
        panel.Add(vectorLabel);

        // ---- optional graphics-card features ----------------------------------
        //
        // Grouped and labelled with what actually happened, because this context may not be able
        // to honour a request: Avalonia reaches the card through ANGLE and Direct3D 11, which
        // offers a different set from the desktop driver WPF gets.
        var msaaBox = new ComboBox { Width = 180 };
        ToolTip.SetTip(msaaBox, "Smooths the hard edges of buildings and terrain. Costs fill rate.");
        foreach (var label in new[] { "No antialiasing", "2x", "4x", "8x", "16x" }) msaaBox.Items.Add(label);
        msaaBox.SelectedIndex = 0;   // after the items: set before them, it does not take

        var anisoSlider = new Slider { Minimum = 1, Maximum = 16, Value = 8, Width = 180 };
        ToolTip.SetTip(anisoSlider, "Sharpens tiles seen at a glancing angle, which is most of them at a tilt.");
        var anisoLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "Anisotropy 8x" };
        var gpuTimeCheck = new CheckBox { Content = "Measure GPU time", IsChecked = false, Foreground = Brushes.White };
        ToolTip.SetTip(gpuTimeCheck, "Asks the card how long the frame took on it, rather than how long the CPU waited.");
        var vramCheck = new CheckBox { Content = "Size caches from VRAM", IsChecked = false, Foreground = Brushes.White };
        ToolTip.SetTip(vramCheck, "Sizes the texture and mesh caches from the video memory this card reports free.");
        var gpuStatus = new TextBlock
        {
            Foreground = Brushes.LightGreen, FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Text = "", Margin = new Thickness(0, 2, 0, 0),
        };

        var autoBox = new ComboBox { Width = 180 };
        ToolTip.SetTip(autoBox, UiText.AutoGpuTip);
        foreach (var label in new[] { "Settings: mine", "Settings: balanced", "Settings: quality" })
            autoBox.Items.Add(label);
        autoBox.SelectedIndex = 0;

        // Set while the widgets are being written from the engine, so that putting the preset's
        // choices on screen does not read as the user moving them and send them straight back.
        var writingBack = false;
        // The shadow and facade sliders belong to sections built further down, and the preset
        // sets those two as well. They add themselves here rather than being read back from a
        // place that cannot see them.
        var alsoReadBack = new List<Action>();

        void ApplyGpu()
        {
            if (writingBack) return;
            _map.Engine.Gpu.Multisampling = msaaBox.SelectedIndex switch { 1 => 2, 2 => 4, 3 => 8, 4 => 16, _ => 0 };
            _map.Engine.Gpu.Anisotropy = (float)anisoSlider.Value;
            _map.Engine.Gpu.GpuTiming = gpuTimeCheck.IsChecked == true;
            _map.Engine.Gpu.SizeCachesFromVideoMemory = vramCheck.IsChecked == true;
            anisoLabel.Text = $"Anisotropy {anisoSlider.Value:F0}x";
        }

        // The preset writes over Gpu without touching a widget, so the widgets have to be told.
        // Without this the panel would both show the wrong numbers and undo the preset the
        // moment anyone moved any one slider, because ApplyGpu sets all four at once.
        void ReadBackGpu() => PanelIsWriting(() =>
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
                foreach (var more in alsoReadBack) more();
            }
            finally { writingBack = false; }
        });

        msaaBox.SelectionChanged += (_, _) => ApplyGpu();
        anisoSlider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplyGpu(); };
        gpuTimeCheck.IsCheckedChanged += (_, _) => ApplyGpu();
        vramCheck.IsCheckedChanged += (_, _) => ApplyGpu();
        autoBox.SelectionChanged += (_, _) =>
            _map.Engine.AutoConfigureGpu = autoBox.SelectedIndex switch
            {
                1 => GpuPreset.Balanced,
                2 => GpuPreset.Quality,
                _ => GpuPreset.Off,
            };
        _map.Engine.GpuPresetApplied += _ => Dispatcher.UIThread.Post(ReadBackGpu);

        panel.Into(UiText.GpuTitle);
        panel.Add(autoBox);
        panel.Add(msaaBox);
        // 4x, not the 16x at the top of the list: past about four samples an edge is already
        // as smooth as the pixel grid can show, and the fill rate goes on being spent. Same
        // reasoning for anisotropy below.
        OwnChoice(msaaBox, low: 0, medium: 1, high: 2);
        panel.Add(anisoLabel);
        panel.Add(anisoSlider);
        OwnSlider(anisoSlider, low: 1, medium: 4, high: 8);
        panel.Add(gpuTimeCheck);
        panel.Add(vramCheck);
        panel.Add(gpuStatus);

        var shadeCheck = new CheckBox { Content = "Hillshade", IsChecked = true, Foreground = Brushes.White };
        ToolTip.SetTip(shadeCheck, UiText.ShadingTip);
        var shadeSlider = new Slider { Minimum = 0, Maximum = 1, Value = 0, Width = 180 };
        ToolTip.SetTip(shadeSlider, UiText.ShadingTip);
        var shadeLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "Strength 0%" };
        var lightSlider = new Slider { Minimum = 0, Maximum = 360, Value = 315, Width = 180 };
        ToolTip.SetTip(lightSlider, "Which way the light comes from, as a compass bearing. Ignored while the sun follows the clock.");
        var lightLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "Light from 315° (NW)" };
        var roadsCheck = new CheckBox { Content = "Roads and labels", IsChecked = false, Foreground = Brushes.White };
        ToolTip.SetTip(roadsCheck, UiText.OverlayTip);

        // Factories, not instances: see SwapSource.
        // One list, in TileRidge.Core, shared by this panel, the WPF window, both web heads and the
        // video renderer. It used to be written out separately in each of them: the shading
        // strength travels with the basemap, so five copies meant the same view came out of the
        // renderer shaded differently from the window it was composed in.
        //
        // What each host still decides for itself is how to wrap a source. This one reuses one
        // disk cache per source so the counters keep counting across a swap; a browser has no
        // disk to cache to at all.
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
        double? shadeOverride = null;
        if (shade is not null
            && double.TryParse(shade, System.Globalization.CultureInfo.InvariantCulture, out var sv0))
            shadeOverride = Math.Clamp(sv0, 0, 1);

        panel.Into(UiText.BasemapTitle);
        var basemapNames = new string[basemaps.Length];
        for (int i = 0; i < basemaps.Length; i++) basemapNames[i] = basemaps[i].Label;
        var basemapBox = new ComboBox
        {
            ItemsSource = basemapNames,
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 4, 0, 0),
        };
        ToolTip.SetTip(basemapBox, UiText.BasemapListTip);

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
        panel.Add(basemapBox);

        // Back into View. Spin is declared here because the basemap switch above reads it, which
        // is an accident of the order this method builds things in, not a reason to file turning
        // the camera under which imagery is underneath it.
        panel.Into(UiText.ViewTitle);
        panel.Add(Header("Globe"));
        var globeCheck = new CheckBox { Content = "Curve the ground when zoomed out", Foreground = Brushes.White };
        ToolTip.SetTip(globeCheck, UiText.GlobeTip);
        var globeFit = new Button { Content = "Show the whole planet", Margin = new Thickness(0, 2, 0, 0) };
        ToolTip.SetTip(globeFit, UiText.GlobeFitTip);
        globeCheck.IsCheckedChanged += (_, _) =>
        {
            _map.Engine.Globe.Enabled = globeCheck.IsChecked == true;
            _map.Engine.InvalidateNow();
        };
        globeFit.Click += (_, _) =>
        {
            globeCheck.IsChecked = true;
            var cam = _map.Engine.Camera;
            // The radius in map units at this latitude, which is what the warp uses: Mercator
            // inflates by sec(latitude), so a resolution that frames the planet at the equator
            // frames a patch of it near the pole.
            var radius = 6378137.0 * MercatorElevation.UnitsPerMetre(cam.CenterY);
            cam.Resolution = 2 * radius / (Math.Max(cam.Height, 1) * 0.8);
            // The tilt is left alone: the camera levels itself as the ground rolls up and puts
            // the tilt back on the way in, and zeroing it here would throw away what it returns to.
            // No level cap. Selection is already driven by the error a tile would show, and
            // measured over London it picks the same 48 tiles capped at 4, capped at 5 and
            // uncapped - so a cap buys nothing and would have to be put back afterwards.
            _map.Engine.InvalidateNow();
        };
        panel.Add(globeCheck);
        Own(globeCheck, low: false, medium: true, high: true);
        panel.Add(globeFit);

        // City lights. They work on the flat map too -- anywhere the sun has set -- but a globe
        // is where they earn their keep, so they sit beside it.
        Action? turnTheSunOn = null;   // assigned where the sun's own switch is built
        var cityLights = new CheckBox { Content = "City lights at night", Foreground = Brushes.White };
        ToolTip.SetTip(cityLights, UiText.NightLightsTip);
        cityLights.IsCheckedChanged += (_, _) =>
        {
            if (cityLights.IsChecked == true)
            {
                _map.Engine.SetNightLightsSource(Cached(Basemaps.NasaBlackMarble(userAgent)));
                _map.Engine.NightLightsOpacity = 1f;
                // The lights are drawn where the sun has set, so with nothing following the sun
                // there is no night anywhere and they would never appear. Turning the clock on
                // rather than silently doing nothing is the lesser surprise.
                // Not while a preset is running. High owns this switch, and the sun is
                // explicitly not something a preset may touch; turning it on as a side effect
                // would do exactly that.
                if (!applyingPreset) turnTheSunOn?.Invoke();
            }
            else
            {
                _map.Engine.NightLightsOpacity = 0f;
                _map.Engine.SetNightLightsSource(null);
            }
            UpdateAttribution();
            _map.Engine.InvalidateNow();
        };
        panel.Add(cityLights);
        Own(cityLights, low: false, medium: false, high: true);

        panel.Add(Header("Spin"));
        var spinCheck = new CheckBox { Content = "Rotate the view", Foreground = Brushes.White };
        ToolTip.SetTip(spinCheck, UiText.SpinTip);
        var spinLabel = new TextBlock { Foreground = Brushes.White, FontSize = 11, Text = "12 deg/s" };
        var spinSlider = new Slider { Minimum = 2, Maximum = 60, Value = 12, Width = 180 };
        ToolTip.SetTip(spinSlider, UiText.SpinRateTip);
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
        panel.Add(spinCheck);
        panel.Add(spinLabel);
        panel.Add(spinSlider);

        // ---- the sun -------------------------------------------------------
        //
        // In the shared panel because it works on every backend: it only moves the light that
        // all three already use. The ray-traced shadows below need Vulkan, and say so there
        // rather than being hidden.
        panel.Into(UiText.LightTitle);

        // ---- how light the whole map is ------------------------------------
        var levelLabel = Note("Full daylight. Drag down for dusk and night.");
        var levelSlider = new Slider { Minimum = 0, Maximum = 1, Value = 1, Width = 180 };
        ToolTip.SetTip(levelSlider, UiText.LightLevelTip);
        levelSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            var v = levelSlider.Value;
            // 1 hands the map back to whatever the sun is doing, rather than pinning it at noon.
            _map.Engine.LightLevel = v >= 0.999 ? null : (float)v;
            levelLabel.Text = v >= 0.999
                ? "Full daylight. Drag down for dusk and night."
                : $"Light level {v:P0}. The sun is overridden until this is back at the top.";
        };
        panel.Add(Header("Light level"));
        panel.Add(levelSlider);
        panel.Add(levelLabel);

        // ---- a lamp standing on the map ------------------------------------
        // One, pointed from the view centre, because the point of the demo is that a light is
        // placed and aimed in the world rather than being a direction for the whole map.
        var lampLabel = Note("Off. A floodlight on the view centre; turn the light level down "
                           + "first or it is lost in daylight.");
        var lampCheck = new CheckBox { Content = "Floodlight", Foreground = Brushes.White };
        ToolTip.SetTip(lampCheck, UiText.FloodlightTip);
        var lampBearing = new Slider { Minimum = 0, Maximum = 360, Value = 90, Width = 180 };
        ToolTip.SetTip(lampBearing, UiText.FloodlightAimTip);

        void ApplyLamp()
        {
            var engine = _map.Engine;
            var on = lampCheck.IsChecked == true;
            engine.Lights.Enabled = on;
            if (on)
            {
                // Range from the view, so it reads as a pool of light whatever the zoom is.
                var range = engine.Camera.Resolution * Math.Min(engine.Camera.Width, engine.Camera.Height) * 0.45
                            / Math.Max(TileRidge.Terrain.MercatorElevation.UnitsPerMetre(engine.Camera.CenterY), 1e-9);
                var lamp = new MapLight(
                    engine.Camera.CenterX, engine.Camera.CenterY,
                    HeightMetres: Math.Max(range * 0.08, 8),
                    BearingDegrees: lampBearing.Value,
                    TiltDegrees: 30,
                    ConeDegrees: 70,
                    RangeMetres: Math.Max(range, 40),
                    Intensity: 1.6,
                    GroundMetres: engine.GroundMetresAt(engine.Camera.CenterX, engine.Camera.CenterY) ?? 0);
                if (engine.Lights.Count == 0) engine.Lights.Add(lamp);
                else engine.Lights.Set(0, lamp);
                lampLabel.Text = $"On, facing {lampBearing.Value:F0}\u00B0, reaching {lamp.RangeMetres:F0} m.";
            }
            else
            {
                lampLabel.Text = "Off. A floodlight on the view centre; turn the light level down "
                               + "first or it is lost in daylight.";
            }
            engine.InvalidateNow();
        }

        lampCheck.IsCheckedChanged += (_, _) => ApplyLamp();
        lampBearing.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && lampCheck.IsChecked == true) ApplyLamp();
        };
        panel.Add(Header("Floodlight"));
        panel.Add(lampCheck);
        panel.Add(lampBearing);
        panel.Add(lampLabel);

        var sunCheck = new CheckBox { Content = "Follow the real sun", Foreground = Brushes.White };
        turnTheSunOn = () => { if (_map.Engine.Sun.Enabled == false) sunCheck.IsChecked = true; };
        ToolTip.SetTip(sunCheck, UiText.SunTip);
        var sunTimeLabel = Note("");
        var speedLabel = Note("Speed 1x");
        var speeds = new[] { 1.0, 4.0, 16.0, 64.0, 256.0 };
        var speedBox = new ComboBox { Width = 180 };
        ToolTip.SetTip(speedBox, UiText.SunSpeedTip);
        foreach (var sp in speeds) speedBox.Items.Add($"{sp:0}x");
        speedBox.SelectedIndex = 0;
        var sunNote = Note("Off. The difference shows at dawn and dusk.");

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
        ToolTip.SetTip(sunNow, "Set the clock back to the real time now.");
        sunNow.Click += (_, _) => _map.Engine.Sun.SetTime(DateTimeOffset.UtcNow);
        var sunDawn = new Button { Content = "Jump to dawn", Margin = new Thickness(4, 4, 0, 0) };
        ToolTip.SetTip(sunDawn, "Jump to the next sunrise here, which is when the shadows are longest.");
        sunDawn.Click += (_, _) =>
        {
            // The actual sunrise where the view is, searched for rather than assumed to be six
            // in the morning: at Rainier in December the sun does not clear the horizon until a
            // quarter to eight, and jumping to six landed in the dark.
            var (lat, lon) = _map.Engine.ViewCentreLatLon;
            var dawn = TileRidge.Sun.SolarPosition.NextCrossing(DateTimeOffset.UtcNow, lat, lon, -0.833, rising: true);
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
        panel.Add(sunCheck);
        panel.Add(sunNote);
        panel.Add(speedLabel);
        panel.Add(speedBox);
        // The same six-hour nudges WPF and both web heads have, so every head can reach night
        // without waiting for one.
        var sunBack = new Button { Content = "-6h", Margin = new Thickness(0, 4, 0, 0) };
        ToolTip.SetTip(sunBack, "Wind the clock back six hours.");
        var sunForward = new Button { Content = "+6h", Margin = new Thickness(4, 4, 0, 0) };
        ToolTip.SetTip(sunForward, "Wind the clock on six hours.");
        sunBack.Click += (_, _) => { sunCheck.IsChecked = true; _map.Engine.Sun.SetTime(_map.Engine.Sun.Now.AddHours(-6)); };
        sunForward.Click += (_, _) => { sunCheck.IsChecked = true; _map.Engine.Sun.SetTime(_map.Engine.Sun.Now.AddHours(6)); };
        panel.Add(new WrapPanel { Children = { sunNow, sunDawn, sunBack, sunForward } });

        // Setting the clock outright, rather than only nudging it six hours at a time.
        var timeEntry = new TextBox { PlaceholderText = "yyyy-MM-dd HH:mm", Width = 180, FontSize = 11 };
        ToolTip.SetTip(timeEntry, "A UTC date and time to put the sun at. Enter to apply.");
        var timeNote = Note("");
        void ApplyTypedTime()
        {
            var typed = (timeEntry.Text ?? "").Trim();
            if (typed.Length == 0) { timeNote.Text = ""; return; }
            if (DateTimeOffset.TryParse(typed, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal
                  | System.Globalization.DateTimeStyles.AdjustToUniversal, out var when))
            {
                sunCheck.IsChecked = true;
                _map.Engine.Sun.SetTime(when);
                timeNote.Text = "";
            }
            else timeNote.Text = "Not a date this understands.";
        }
        timeEntry.KeyDown += (_, e) => { if (e.Key == Key.Enter) { ApplyTypedTime(); e.Handled = true; } };
        var applyTime = new Button { Content = "Set", FontSize = 11, Margin = new Thickness(4, 0, 0, 0) };
        ToolTip.SetTip(applyTime, "Put the sun at the time in the box.");
        applyTime.Click += (_, _) => ApplyTypedTime();
        panel.Add(new WrapPanel { Children = { timeEntry, applyTime } });
        panel.Add(timeNote);
        panel.Add(sunTimeLabel);
        _sunTimeLabel = sunTimeLabel;

        // The same clock over the map itself, because the settings window it is set from is
        // usually shut by the time anyone wants to read it.
        _mapClock = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 13,
            IsVisible = false,
            Margin = new Thickness(0, 14, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(150, 10, 12, 16)),
            Padding = new Thickness(10, 4, 10, 4),
        };

        // ---- ray-traced shadows --------------------------------------------
        panel.Add(Header("Ray-traced shadows"));
        panel.Add(Note("Vulkan only. Lower the sun to see it."));
        var shadowLabel = Note("Off");
        var shadowSlider = new Slider { Minimum = 0, Maximum = 1, Value = 0, Width = 180 };
        ToolTip.SetTip(shadowSlider, UiText.ShadowTip);
        shadowSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty || writingBack) return;
            _map.Engine.Gpu.RayTracedShadows = (float)shadowSlider.Value;
            shadowLabel.Text = shadowSlider.Value <= 0.001 ? "Off" : $"Strength {shadowSlider.Value:F2}";
        };
        alsoReadBack.Add(() =>
        {
            shadowSlider.Value = _map.Engine.Gpu.RayTracedShadows;
            shadowLabel.Text = shadowSlider.Value <= 0.001 ? "Off" : $"Strength {shadowSlider.Value:F2}";
        });
        panel.Add(shadowLabel);
        panel.Add(shadowSlider);

        // ---- what buildings are, and what shape their tops are ---------------
        panel.Into(UiText.CityTitle);
        panel.Add(Header("Buildings"));
        var colourByUse = new CheckBox { Content = "Colour by use", Foreground = Brushes.White };
        ToolTip.SetTip(colourByUse, UiText.BuildingColoursTip);
        var buildingStatus = Note("");
        colourByUse.IsCheckedChanged += (_, _) =>
        {
            _map.Engine.BuildingColours.Enabled = colourByUse.IsChecked == true;
            buildingStatus.Text = "rebuilding the city…";
        };
        var pitchedRoofs = new CheckBox { Content = "Pitched roofs", Foreground = Brushes.White };
        ToolTip.SetTip(pitchedRoofs, UiText.RoofsTip);
        pitchedRoofs.IsCheckedChanged += (_, _) =>
        {
            _map.Engine.Roofs.Enabled = pitchedRoofs.IsChecked == true;
            buildingStatus.Text = "rebuilding the city…";
        };
        panel.Add(colourByUse);
        Own(colourByUse, low: false, medium: false, high: true);
        panel.Add(pitchedRoofs);
        Own(pitchedRoofs, low: false, medium: false, high: true);
        panel.Add(buildingStatus);
        _buildingStatus = buildingStatus;

        // ---- trees -----------------------------------------------------------
        panel.Into("Trees");
        panel.Add(Header("Trees"));
        panel.Add(Note("Scattered over woodland, parks and gardens from the same tiles."));
        var trees = new CheckBox { Content = "Plant trees", Foreground = Brushes.White };
        ToolTip.SetTip(trees, UiText.TreesTip);

        // Nothing is bundled, so the shapes generated in code are what is drawn unless a folder
        // of models was pointed at. Read from the process's own command line rather than
        // threaded through every head's constructor, which is a liberty a sample may take.
        var modelNote = Note("Built-in shapes. Point --tree-models at a folder of models to use those.");
        if (TreeModelFolder.Load(Environment.GetCommandLineArgs(), m => Console.WriteLine(m)) is { } treeModels)
        {
            _map.Engine.Trees.Models = treeModels;
            modelNote.Text = $"{treeModels.Variants.Count} models, {treeModels.Slots} parts."
                           + (treeModels.Attribution is { } credit ? $" {credit}" : "");
        }
        var treeDensityLabel = Note("Spacing as the land says");
        var treeDensity = new Slider { Minimum = 0.25, Maximum = 4, Value = 1, Width = 180 };
        ToolTip.SetTip(treeDensity, UiText.TreeDensityTip);
        trees.IsCheckedChanged += (_, _) =>
        {
            _map.Engine.Trees.Enabled = trees.IsChecked == true;
            buildingStatus.Text = "rebuilding the city…";
        };
        treeDensity.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty || writingBack) return;
            _map.Engine.Trees.Density = treeDensity.Value;
            treeDensityLabel.Text = $"Density {treeDensity.Value:F2}";
            if (trees.IsChecked == true) buildingStatus.Text = "replanting…";
        };
        alsoReadBack.Add(() =>
        {
            PanelIsWriting(() => trees.IsChecked = _map.Engine.Trees.Enabled);
            treeDensity.Value = _map.Engine.Trees.Density;
        });
        var loadModels = new Button { Content = "Load models\u2026", FontSize = 11, Margin = new Thickness(0, 4, 0, 0) };
        ToolTip.SetTip(loadModels, "A folder of .glb, .gltf or .obj files named after what they are: "
                                 + "pine, oak, birch, palm, bush. Nothing ships with TileRidge, and a "
                                 + "pack's own licence and credit are yours to honour.");
        loadModels.Click += async (_, _) =>
        {
            var top = TopLevel.GetTopLevel(_map.AsControl);
            if (top is null) return;
            var picked = await top.StorageProvider.OpenFolderPickerAsync(
                new global::Avalonia.Platform.Storage.FolderPickerOpenOptions
                {
                    Title = "Folder of tree models",
                    AllowMultiple = false,
                });
            if (picked.Count == 0) return;
            var folder = picked[0].TryGetLocalPath();
            if (folder is null) { modelNote.Text = "That folder has no path this can read."; return; }
            try
            {
                var set = TreeModelSet.FromFiles(folder);
                _map.Engine.Trees.Models = set;
                modelNote.Text = $"{set.Variants.Count} models, {set.Slots} parts."
                               + (set.Attribution is { } credit ? $" {credit}" : "");
                if (trees.IsChecked == true) buildingStatus.Text = "replanting\u2026";
            }
            catch (Exception ex)
            {
                modelNote.Text = $"Could not read that folder: {ex.Message}";
            }
        };

        var builtInModels = new Button { Content = "Built-in shapes", FontSize = 11, Margin = new Thickness(4, 4, 0, 0) };
        ToolTip.SetTip(builtInModels, "Go back to the five shapes generated in code, which owe nobody a credit.");
        builtInModels.Click += (_, _) =>
        {
            _map.Engine.Trees.Models = TreeModelSet.BuiltIn;
            modelNote.Text = "Built-in shapes. Load a folder of models to use those instead.";
            if (trees.IsChecked == true) buildingStatus.Text = "replanting\u2026";
        };

        var modelButtons = new WrapPanel();
        modelButtons.Children.Add(loadModels);
        modelButtons.Children.Add(builtInModels);

        panel.Add(trees);
        Own(trees, low: false, medium: false, high: true);
        panel.Add(modelNote);
        panel.Add(modelButtons);
        panel.Add(treeDensityLabel);
        panel.Add(treeDensity);

        // ---- building facades ----------------------------------------------
        panel.Into(UiText.CityTitle);
        panel.Add(Header("Building facades"));
        panel.Add(Note("Windows, mullions and floor bands, worked out in the shader."));
        var facadeLabel = Note("Off");
        var facadeSlider = new Slider { Minimum = 0, Maximum = 1, Value = 0, Width = 180 };
        ToolTip.SetTip(facadeSlider, UiText.FacadeTip);
        facadeSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty || writingBack) return;
            _map.Engine.Gpu.BuildingFacades = (float)facadeSlider.Value;
            facadeLabel.Text = facadeSlider.Value <= 0.001 ? "Off" : $"Strength {facadeSlider.Value:F2}";
        };
        alsoReadBack.Add(() =>
        {
            facadeSlider.Value = _map.Engine.Gpu.BuildingFacades;
            facadeLabel.Text = facadeSlider.Value <= 0.001 ? "Off" : $"Strength {facadeSlider.Value:F2}";
        });
        panel.Add(facadeLabel);
        panel.Add(facadeSlider);
        OwnSlider(facadeSlider, low: 0, medium: 0, high: 1);

        panel.Add(Note("Needs the facade above, since only glass reflects."));
        var reflectLabel = Note("Off");
        var reflectSlider = new Slider { Minimum = 0, Maximum = 1, Value = 0, Width = 180 };
        ToolTip.SetTip(reflectSlider, UiText.ReflectionTip);
        reflectSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty || writingBack) return;
            _map.Engine.Gpu.Reflections = (float)reflectSlider.Value;
            reflectLabel.Text = reflectSlider.Value <= 0.001 ? "Off" : $"Strength {reflectSlider.Value:F2}";
        };
        alsoReadBack.Add(() =>
        {
            reflectSlider.Value = _map.Engine.Gpu.Reflections;
            reflectLabel.Text = reflectSlider.Value <= 0.001 ? "Off" : $"Strength {reflectSlider.Value:F2}";
        });
        panel.Add(reflectLabel);
        panel.Add(reflectSlider);
        OwnSlider(reflectSlider, low: 0, medium: 0, high: 1);

        panel.Into(UiText.TerrainTitle);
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
            shadeSlider.Value = shadeOverride ?? basemaps[basemapIndex].Shade;
            ApplyShading();
        }

        shadeCheck.IsCheckedChanged += (_, _) => ApplyShading();
        shadeSlider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplyShading(); };
        lightSlider.PropertyChanged += (_, e) => { if (e.Property == RangeBase.ValueProperty) ApplyShading(); };
        panel.Add(shadeCheck);
        // Owned, as its WPF twin is. The slider beside it is not: a basemap carries its own
        // shading strength, so switching imagery moves the slider, and a preset box that
        // dropped to Custom every time you changed the map would be useless.
        Own(shadeCheck, low: false, medium: true, high: true);
        panel.Add(shadeLabel);
        panel.Add(shadeSlider);
        panel.Add(lightLabel);
        panel.Add(lightSlider);

        // The overlay is drawn over the basemap and belongs with it, not with the light.
        panel.Into(UiText.TerrainTitle);
        panel.Add(Header("Overlay"));
        var roadsOpacity = new Slider { Minimum = 0, Maximum = 1, Value = 1, Width = 180 };
        ToolTip.SetTip(roadsOpacity, "How strongly the overlay is drawn over the basemap.");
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
        panel.Add(roadsCheck);
        panel.Add(roadsLabel);
        panel.Add(roadsOpacity);

        // The detach/re-attach button is gone from the panel. What it tested — that a control
        // taken out of the tree and put back comes back drawing the map rather than a blank
        // surface — is covered by TileRidge.Avalonia.Tests, which is where it belongs.

        // No keyboard shortcuts. Single letters listened for on the window root, tunnelling
        // ahead of the focused control, acted on every key typed into the search box: "Toronto"
        // toggled the terrain twice, the labels overlay three times, and detached the control on
        // the R; the 'd' in "Amsterdam" switched on draw mode, which takes the left button away
        // from panning, so the map went dead to the mouse with nothing on screen to say why.
        // Every one of them has a visible control, so there is nothing to put back.

        void UpdateAttribution()
        {
            var choice = basemaps[basemapIndex];
            var parts = new List<string> { choice.Attribution };
            if (roadsCheck.IsChecked == true && choice.Overlay is not null
                && choice.OverlayAttribution.Length > 0
                && choice.OverlayAttribution != choice.Attribution)
                parts.Add(choice.OverlayAttribution);
            parts.Add("Elevation: AWS Terrain Tiles");
            if (_map.Engine.HasNightLights) parts.Add(Basemaps.NasaBlackMarbleAttribution);
            // Required whenever the streamed buildings are on screen: the footprints are
            // OpenStreetMap's, under ODbL, served by OpenFreeMap.
            if (_map.Engine.BuildingTiles.HasSource) parts.Add(BuildingSources.OpenFreeMapAttribution);
            // A district, baked or fetched, is OpenStreetMap's too, and under the same licence.
            // Without this the credit disappeared the moment a fetch switched the streamed
            // buildings off, while the fetched footprints stayed on screen.
            else if (_map.Engine.Scene is not null) parts.Add(OverpassCity.Attribution);
            // Whoever the field on screen belongs to. From the engine rather than from the
            // panel's own switches, so a layer an application added itself is credited too.
            if (_map.Engine.DataAttribution is { Length: > 0 } data) parts.Add(data);
            _attribution.Text = string.Join("  |  ", parts);
        }
        refreshAttribution = UpdateAttribution;
        UpdateAttribution();
        if (basemap is not null && int.TryParse(basemap, out var bi) && bi > 0)
            SelectBasemap(bi);
        ApplyBasemapShading();

        if (extraSections is not null)
        {
            // A host's own section gets its own group rather than falling into whichever one the
            // line above happened to leave open.
            panel.Into(UiText.AboutTitle);
        panel.Add(Header("This build"));
            foreach (var section in extraSections) panel.Add(section);
        }

        // ---- drawing a path ----------------------------------------------------------
        // The engine's shape layer draped on the terrain, driven by clicking. Saving writes
        // GeoJSON or GPX; loading reads either, including the parts of those formats this panel
        // never writes — a MultiPolygon with holes in it, a GPX file of several track segments.
        var drawCheck = new CheckBox { Content = "Draw a path", Foreground = Brushes.White };
        ToolTip.SetTip(drawCheck, UiText.DrawModeTip);
        var drawNote = new TextBlock
        {
            Foreground = Brushes.Gray, FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Text = "Off. Dragging pans the map.",
        };
        // ---- the palette ----
        var thickness = new Slider { Minimum = 1, Maximum = 20, Value = 5, Width = 150 };
        var thicknessLabel = new TextBlock { Foreground = Brushes.Gray, FontSize = 10, Text = "Thickness 5 px" };
        ToolTip.SetTip(thickness, "How wide the line is drawn, in pixels.");

        var opacity = new Slider { Minimum = 0.1, Maximum = 1.0, Value = 1.0, Width = 150 };
        var opacityLabel = new TextBlock { Foreground = Brushes.Gray, FontSize = 10, Text = "Opacity 100%" };
        ToolTip.SetTip(opacity, "A translucent shape never hides what is behind it.");

        (string Name, ShapeColour Colour)[] inks =
        [
            ("Orange", new ShapeColour(1f, 0.35f, 0.15f)),
            ("Red", new ShapeColour(0.95f, 0.20f, 0.20f)),
            ("Yellow", new ShapeColour(1f, 0.85f, 0.20f)),
            ("Green", new ShapeColour(0.30f, 0.85f, 0.35f)),
            ("Blue", new ShapeColour(0.30f, 0.60f, 1f)),
            ("White", new ShapeColour(1f, 1f, 1f)),
        ];
        var inkBox = new ComboBox
        {
            ItemsSource = inks.Select(i => i.Name).ToList(),
            SelectedIndex = 0,
            Width = 150,
        };
        ToolTip.SetTip(inkBox, "What colour to draw in.");

        var fillCheck = new CheckBox { Content = "Fill the shape", Foreground = Brushes.White };
        ToolTip.SetTip(fillCheck, "Close the path and fill it, at the opacity above. Needs three points.");

        ShapeColour Ink(float alpha)
        {
            var c = inks[Math.Clamp(inkBox.SelectedIndex, 0, inks.Length - 1)].Colour;
            return new ShapeColour(c.R, c.G, c.B, alpha);
        }

        var pathPoints = new List<Mapsui.MPoint>();
        MapShape? pathShape = null;

        void RedrawPath()
        {
            if (pathShape is not null) _map.Engine.Shapes.Remove(pathShape);
            pathShape = null;
            var alpha = (float)opacity.Value;
            var filled = fillCheck.IsChecked == true && pathPoints.Count >= 3;
            if (pathPoints.Count >= 2)
            {
                pathShape = new MapShape
                {
                    Id = "drawn path",
                    Kind = filled ? ShapeKind.Polygon : ShapeKind.Polyline,
                    Points = pathPoints.ToArray(),
                    // The outline stays solid behind a see-through fill, or a faint shape has
                    // no edge to grab hold of.
                    Stroke = Ink(filled ? 1f : alpha),
                    StrokeWidthPixels = thickness.Value,
                    Fill = filled ? Ink(alpha) : null,
                };
                _map.Engine.Shapes.Add(pathShape);
            }
            else if (pathPoints.Count == 1)
            {
                pathShape = new MapShape
                {
                    Id = "drawn path",
                    Kind = ShapeKind.Point,
                    Points = pathPoints.ToArray(),
                    Stroke = Ink(alpha),
                    StrokeWidthPixels = Math.Max(4, thickness.Value + 1),
                };
                _map.Engine.Shapes.Add(pathShape);
            }
            drawNote.Text = drawCheck.IsChecked == true
                ? $"On. {pathPoints.Count} point{(pathPoints.Count == 1 ? "" : "s")}; click the map to add another."
                : $"Off. {pathPoints.Count} point{(pathPoints.Count == 1 ? "" : "s")} drawn.";
            _map.Engine.InvalidateNow();
        }

        drawCheck.IsCheckedChanged += (_, _) =>
        {
            _map.Input.DrawMode = drawCheck.IsChecked == true;
            RedrawPath();
            _map.FocusMap();
        };
        _map.Input.GroundClicked += p =>
        {
            pathPoints.Add(p);
            RedrawPath();
        };

        var drawButtons = new WrapPanel();
        Button DrawButton(string text, string tip, Action action)
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 4, 4), FontSize = 11 };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => action();
            drawButtons.Children.Add(b);
            return b;
        }

        var drawResult = new TextBlock
        {
            Foreground = Brushes.LightGray, FontSize = 10, TextWrapping = TextWrapping.Wrap,
        };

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
        var recorded = 0;
        DrawButton("Record view", UiText.RecordTip, () =>
        {
            recorded++;
            var name = $"Leg {recorded}";
            var leg = TourRecorder.Leg(name, _map.Engine.Camera, seconds: 6, title: name);
            _map.Engine.Shapes.Add(leg);
            _map.Engine.InvalidateNow();
            var metres = _map.Engine.Camera.Resolution
                       / MercatorElevation.UnitsPerMetre(_map.Engine.Camera.CenterY);
            var (lon, lat) = TileRidge.Geo.GeoJson.ToLonLat(
                _map.Engine.Camera.CenterX, _map.Engine.Camera.CenterY);
            drawResult.Text = $"Recorded {name}: {lat:F4}, {lon:F4}, "
                            + $"bearing {_map.Engine.Camera.Bearing:F0}\u00b0, "
                            + $"pitch {_map.Engine.Camera.Pitch:F0}\u00b0, {metres:F2} m/px. "
                            + "Save as GeoJSON and render it with --all-lines.";
        });
        DrawButton("Save GeoJSON", UiText.SaveTip, () => SaveShapes("geojson", drawResult));
        DrawButton("Save GPX", UiText.SaveTip, () => SaveShapes("gpx", drawResult));
        DrawButton("Load…", UiText.LoadTip, () => LoadShapes(drawResult, pathPoints, () =>
        {
            pathShape = null;
            RedrawPath();
        }));

        // Live, so moving a slider restyles what is already on the map rather than only the
        // next thing drawn.
        thickness.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            thicknessLabel.Text = $"Thickness {thickness.Value:F0} px";
            RedrawPath();
        };
        opacity.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            opacityLabel.Text = $"Opacity {opacity.Value:P0}";
            RedrawPath();
        };
        inkBox.SelectionChanged += (_, _) => RedrawPath();
        fillCheck.IsCheckedChanged += (_, _) => RedrawPath();

        var palette = new StackPanel { Orientation = Orientation.Vertical, Spacing = 4, Width = 170 };
        foreach (var c in new Control[]
                 { drawCheck, drawNote, inkBox, thicknessLabel, thickness,
                   opacityLabel, opacity, fillCheck, drawButtons, drawResult })
            palette.Children.Add(c);

        var penButton = new Button
        {
            Content = "\u270E",
            FontSize = 16,
            Padding = new Thickness(8, 0, 8, 3),
            Background = new SolidColorBrush(Color.FromArgb(205, 18, 22, 28)),
            Foreground = Brushes.White,
        };
        ToolTip.SetTip(penButton, UiText.DrawTip);
        penButton.Flyout = new Flyout { Content = palette, Placement = PlacementMode.TopEdgeAlignedRight };
        DrawPalette = palette;

        CornerBar.Children.Add(penButton);

        // ---- weather ----------------------------------------------------------------
        panel.Into(UiText.WeatherTitle);
        var weatherBox = new ComboBox { Width = 180, SelectedIndex = 0 };
        ToolTip.SetTip(weatherBox, UiText.WeatherTip);
        foreach (var name in new[] { "Clear", "Rain", "Snow" }) weatherBox.Items.Add(name);
        var weatherAmountLabel = Note("Intensity 50%");
        var weatherAmount = new Slider { Minimum = 0.05, Maximum = 1, Value = 0.5, Width = 180 };
        ToolTip.SetTip(weatherAmount, UiText.WeatherIntensityTip);
        var weatherNote = Note("Nothing falling. Costs no draw at all while it is clear.");

        void ApplyWeather()
        {
            _map.Engine.Weather.Kind = weatherBox.SelectedIndex switch
            {
                1 => WeatherKind.Rain,
                2 => WeatherKind.Snow,
                _ => WeatherKind.None,
            };
            _map.Engine.Weather.Intensity = weatherAmount.Value;
            weatherNote.Text = _map.Engine.Weather.Falling
                ? $"{_map.Engine.Weather.ParticleCount:N0} particles."
                : "Nothing falling. Costs no draw at all while it is clear.";
        }
        weatherBox.SelectionChanged += (_, _) => ApplyWeather();
        weatherAmount.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            weatherAmountLabel.Text = $"Intensity {weatherAmount.Value:P0}";
            ApplyWeather();
        };
        panel.Add(weatherBox);
        panel.Add(weatherAmountLabel);
        panel.Add(weatherAmount);
        panel.Add(weatherNote);

        // ---- real weather ----------------------------------------------------------
        //
        // The data-layer framework with real numbers in it. The fields are the engine's; this
        // overlay only fetches for the view and keeps them fed.
        panel.Into(UiText.RealWeatherTitle);
        var realWeather = new WeatherOverlay(_map.Engine);
        _realWeather = realWeather;

        // One Mapsui map for the panel, and the vector slot filled only while something is in
        // it. An empty map still costs a rasterisation for every tile on screen, so leaving it
        // connected would buy nothing and spend a Skia surface per tile per view.
        MapsuiVectorSource? vectorSource = null;
        updateVectorSource = () =>
        {
            var wanted = realWeather.Symbols != WeatherSymbolKind.None || _compass is not null;
            if (wanted) _map.Engine.SetVectorSource(vectorSource ??= new MapsuiVectorSource(realWeather.Map));
            else _map.Engine.SetVectorSource(null);
            _map.Engine.InvalidateNow();
        };

        var fieldBox = new ComboBox { Width = 180, SelectedIndex = 0 };
        ToolTip.SetTip(fieldBox, UiText.RealWeatherFieldTip);
        foreach (var name in new[] { "None", "Cloud", "Temperature", "Precipitation", "Wind", "Radar" })
            fieldBox.Items.Add(name);
        var weatherNoteLive = Note("Nothing fetched yet. Pick a field, or zoom out to a region.");
        var fieldOpacityLabel = Note("Strength 100%");
        var fieldOpacity = new Slider { Minimum = 0.1, Maximum = 1, Value = 1, Width = 180 };
        ToolTip.SetTip(fieldOpacity, UiText.RealWeatherOpacityTip);

        var symbolRain = new CheckBox { Content = "Rain and snow marks", Foreground = Brushes.White };
        var symbolAmounts = new CheckBox { Content = "Amounts", Foreground = Brushes.White };
        var symbolTemp = new CheckBox { Content = "Temperatures", Foreground = Brushes.White };
        var symbolWind = new CheckBox { Content = "Wind arrows", Foreground = Brushes.White };
        var symbolWindSpeed = new CheckBox { Content = "Wind speeds", Foreground = Brushes.White };
        foreach (var box in new[] { symbolRain, symbolAmounts, symbolTemp, symbolWind, symbolWindSpeed })
            ToolTip.SetTip(box, UiText.RealWeatherSymbolTip);

        void ApplyRealWeather()
        {
            realWeather.Show(fieldBox.SelectedIndex switch
            {
                1 => WeatherField.Cloud,
                2 => WeatherField.Temperature,
                3 => WeatherField.Precipitation,
                4 => WeatherField.Wind,
                5 => WeatherField.Radar,
                _ => null,
            });
            foreach (var value in Enum.GetValues<WeatherField>())
                realWeather.Layer(value).Opacity = (float)fieldOpacity.Value;

            var kinds = WeatherSymbolKind.None;
            if (symbolRain.IsChecked == true) kinds |= WeatherSymbolKind.Precipitation;
            if (symbolAmounts.IsChecked == true) kinds |= WeatherSymbolKind.Amounts;
            if (symbolTemp.IsChecked == true) kinds |= WeatherSymbolKind.Temperature;
            if (symbolWind.IsChecked == true) kinds |= WeatherSymbolKind.Wind;
            if (symbolWindSpeed.IsChecked == true) kinds |= WeatherSymbolKind.WindSpeeds;
            realWeather.Symbols = kinds;
            updateVectorSource();

            _map.Engine.DataLayers.Invalidate();
            _map.Engine.InvalidateNow();
            UpdateAttribution();
        }
        // No explicit refresh: Show fetches when what is in hand will not do, and asking
        // outright on every change of the dropdown spent a call per flick through the list.
        fieldBox.SelectionChanged += (_, _) => ApplyRealWeather();
        fieldOpacity.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            fieldOpacityLabel.Text = $"Strength {fieldOpacity.Value:P0}";
            ApplyRealWeather();
        };
        foreach (var box in new[] { symbolRain, symbolAmounts, symbolTemp, symbolWind, symbolWindSpeed })
            box.IsCheckedChanged += (_, _) => ApplyRealWeather();

        realWeather.Updated += snapshot => Dispatcher.UIThread.Post(() =>
        {
            var here = snapshot.Nearest(
                GeoJson.ToLonLat(_map.Camera.CenterX, _map.Camera.CenterY).Lon,
                GeoJson.ToLonLat(_map.Camera.CenterX, _map.Camera.CenterY).Lat);
            weatherNoteLive.Text = $"{snapshot.Readings.Count} readings. Here: {here.TemperatureC:0.#}\u00b0C, "
                                 + $"cloud {here.CloudCoverPercent:0}%, wind {here.WindSpeedKmh:0} km/h"
                                 + (here.IsWet ? $", {(here.IsSnow ? "snow" : "rain")}" : "");
        });

        panel.Add(fieldBox);
        panel.Add(weatherNoteLive);
        panel.Add(fieldOpacityLabel);
        panel.Add(fieldOpacity);
        panel.Add(symbolRain);
        panel.Add(symbolAmounts);
        panel.Add(symbolTemp);
        panel.Add(symbolWind);
        panel.Add(symbolWindSpeed);
        panel.Add(Note("Fields need a regional view: zoom out until the scale is over 400 m/px."));

        // ---- sky -------------------------------------------------------------------
        panel.Into(UiText.SkyTitle);
        var skyBox = new CheckBox { Content = "Atmosphere", IsChecked = false };
        ToolTip.SetTip(skyBox, UiText.SkyTip);
        var skyHazeLabel = Note("Haze 1.0");
        var skyHaze = new Slider { Minimum = 0.2, Maximum = 4, Value = 1, Width = 180 };
        ToolTip.SetTip(skyHaze, UiText.SkyHazeTip);
        var skyDiscLabel = Note("Sun disc 1.0");
        var skyDisc = new Slider { Minimum = 0, Maximum = 3, Value = 1, Width = 180 };
        ToolTip.SetTip(skyDisc, UiText.SkySunDiscTip);
        var skyReflectLabel = Note("In reflections 100%");
        var skyReflect = new Slider { Minimum = 0, Maximum = 1, Value = 1, Width = 180 };
        ToolTip.SetTip(skyReflect, UiText.SkyReflectionTip);
        var skyNote = Note(UiText.SkyTiltTip);

        skyBox.IsCheckedChanged += (_, _) =>
        {
            _map.Engine.Sky.Enabled = skyBox.IsChecked == true;
            // Tilt into it, so turning the sky on actually shows one. Below about 67 degrees the
            // whole frame is ground and a sky would be drawn entirely behind it.
            //
            // Not while a preset is being applied. A preset is a quality choice, and this would
            // make it move the camera as well -- including over the pitch a launcher asked for
            // with --start, at the moment the panel is first built.
            if (!applyingPreset && _map.Engine.Sky.Enabled && _map.Camera.Pitch < 72)
            {
                _map.Engine.SetPitch(72);
                pitchSlider.Value = _map.Camera.Pitch;
            }
        };
        skyHaze.PropertyChanged += (_, ev) =>
        {
            if (ev.Property != RangeBase.ValueProperty) return;
            skyHazeLabel.Text = $"Haze {skyHaze.Value:F1}";
            _map.Engine.Sky.Haze = skyHaze.Value;
        };
        skyDisc.PropertyChanged += (_, ev) =>
        {
            if (ev.Property != RangeBase.ValueProperty) return;
            skyDiscLabel.Text = $"Sun disc {skyDisc.Value:F1}";
            _map.Engine.Sky.SunDisc = skyDisc.Value;
        };
        skyReflect.PropertyChanged += (_, ev) =>
        {
            if (ev.Property != RangeBase.ValueProperty) return;
            skyReflectLabel.Text = $"In reflections {skyReflect.Value:P0}";
            _map.Engine.Sky.ReflectionStrength = skyReflect.Value;
        };
        panel.Add(skyBox);
        Own(skyBox, low: false, medium: true, high: true);
        panel.Add(skyHazeLabel);
        panel.Add(skyHaze);
        panel.Add(skyDiscLabel);
        panel.Add(skyDisc);
        panel.Add(skyReflectLabel);
        panel.Add(skyReflect);
        panel.Add(skyNote);

        panel.Into(UiText.ReadoutTitle);
        panel.Add(_pointerReadout);
        panel.Add(_buildingReadout);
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
        panel.Into(UiText.AboutTitle);
        panel.Add(Header("Credits"));
        panel.Add(_attribution);

        // ---- the presets go in last ---------------------------------------------------
        //
        // Last, because every switch the presets own has to exist before one can be applied,
        // and they are built all the way down this method.
        panel.Into(UiText.PresetTitle);
        panel.Add(presetBox);
        panel.Add(Note("Sets everything below except the sun. Changing any one of them puts "
                     + "this back to Custom."));

        // Medium at the start, so the box is telling the truth about what is on. Showing
        // Custom instead would be honest too, but it would also mean the one control at the top
        // of the panel did nothing until it was touched.
        //
        // The launcher's own flags survive it: --basemap, --shade, --bounds and --start set the
        // imagery, the relief shading and the camera, and no preset owns any of those. That is
        // not free, though: the sky switch tilts the view up when a person ticks it, which would
        // have thrown away --start's pitch here, so that courtesy stands down under the guard.
        if (ApplyStartupPreset) presetBox.SelectedIndex = 1;

        // The panel outgrew the window once terrain controls arrived.
        var panelScroll = new ScrollViewer
        {
            Content = panel.Root,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 760,
            Width = 330
        };
        // ---- hiding the panel --------------------------------------------------------
        // The panel covers a third of a small window. The button puts it away; a small tab
        // stays behind to bring it back.
        var showButton = new Button
        {
            Content = "› Controls",
            FontSize = 11,
            IsVisible = false,
            Margin = new Thickness(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(205, 18, 22, 28)),
            Foreground = Brushes.White,
        };
        ToolTip.SetTip(showButton, UiText.HideTip);

        var hideButton = new Button
        {
            Content = "‹ Hide",
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = Brushes.Transparent,
            Foreground = Brushes.LightGray,
        };
        ToolTip.SetTip(hideButton, UiText.HideTip);

        // There is no settings window and no gear any more. Splitting the panel in two put
        // the thing you wanted behind a button more often than not, and a window that opens
        // over the map to change what the map looks like is its own small joke. Everything is
        // in one scrolling column; the Presets box at the top of it is what the gear was
        // really for.
        var panelHeader = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 2) };
        DockPanel.SetDock(hideButton, Dock.Right);
        hideButton.Margin = new Thickness(0);
        panelHeader.Children.Add(hideButton);
        panel.Root.Children.Insert(0, panelHeader);

        void SetPanelVisible(bool visible)
        {
            panelScroll.IsVisible = visible;
            showButton.IsVisible = !visible;
            // Focus goes back to the map, or the next key press lands on a button nobody can see.
            _map.FocusMap();
        }
        hideButton.Click += (_, _) => SetPanelVisible(false);
        showButton.Click += (_, _) => SetPanelVisible(true);

        // Where the pointer is on the ground. The engine ray-marches the terrain for this, so it
        // is the elevation actually drawn rather than a plane through the view centre.
        _map.Input.PointerOverGround += (at, ground) =>
        {
            if (ground is null)
            {
                _pointerReadout.Text = "past the horizon";
                return;
            }
            var (lon, lat) = TileRidge.Geo.GeoJson.ToLonLat(ground.X, ground.Y);
            var metres = _map.Engine.GroundMetresAt(ground.X, ground.Y);
            _pointerReadout.Text = $"{Math.Abs(lat):F5}°{(lat >= 0 ? 'N' : 'S')}"
                                 + $"  {Math.Abs(lon):F5}°{(lon >= 0 ? 'E' : 'W')}"
                                 + (metres is { } m ? $"   {m:F0} m" : "   elevation loading");

            // What the pointer is actually over, which above a city is a building and not the
            // ground behind it. Reported from the ray rather than from this ground point for
            // exactly that reason: at a tilt the two are streets apart.
            var hit = _map.Engine.BuildingAt(at.X, at.Y);
            _buildingReadout.Text = hit is { } b
                ? $"{(b.OnRoof ? "roof" : "wall")} at {b.RoofMetres - b.GroundMetres:F0} m"
                  + $" ({b.RoofMetres:F0} m above sea), {b.FloorplateMetres:F0} m² footprint"
                : "no building";
        };

        root.Children.Add(_map.AsControl);
        root.Children.Add(panelScroll);
        root.Children.Add(showButton);
        if (_mapClock is not null) root.Children.Add(_mapClock);
        root.Children.Add(CornerBar);

        // Refresh the readout on a timer rather than per frame, so it never drives rendering.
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
            if (_sunTimeLabel is not null && DateTime.UtcNow >= _noSunriseUntil)
                _sunTimeLabel.Text = _map.Engine.Sun.Enabled
                    ? $"{_map.Engine.Sun.Now:yyyy-MM-dd HH:mm} UTC   daylight {_map.Engine.Daylight:F2}"
                    : "";
            if (_mapClock is not null)
            {
                _mapClock.IsVisible = _map.Engine.Sun.Enabled;
                if (_map.Engine.Sun.Enabled)
                {
                    var scale = _map.Engine.Sun.TimeScale;
                    _mapClock.Text = $"{_map.Engine.Sun.Now:yyyy-MM-dd  HH:mm} UTC"
                                   + (scale > 1 ? $"   \u00d7{scale:0}" : "");
                }
            }
            // The tilt the globe is holding back is worth showing, or a levelled frame reading
            // "pitch 55" looks like a bug rather than like a tilt that is being kept.
            var level = _map.Camera.GlobeLevelling;
            var tilt = level > 0.001
                ? $"pitch {_map.Camera.EffectivePitch:F1}° of {_map.Camera.Pitch:F1}° held"
                : $"pitch {_map.Camera.Pitch:F1}°";
            _stats.Text = $"{s}\n{tilt}  bearing {_map.Camera.Bearing:F0}°\nres {_map.Camera.Resolution:F2} m/px  {_map.Camera.Projection}\nground {groundM:F0} m  dem {_map.Engine.Terrain.CachedTiles} tiles  depth {_map.Engine.DepthBits}b\n{BuildingStatus()}{CacheStatus()}";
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

    /// <summary>The clock drawn over the map while the sun is being followed.</summary>
    private TextBlock? _mapClock;
    private DateTime _noSunriseUntil = DateTime.MinValue;

    /// <summary>
    /// A line under a control saying what it is doing now.
    ///
    /// Short on purpose. These used to run to four lines apiece, which was affordable while
    /// each group could be shut and is not now the whole column is open: the explanation lives
    /// in the control's tooltip, where it costs nothing until it is wanted, and what is left
    /// here is the state.
    /// </summary>
    private static TextBlock Note(string text) => new()
    {
        Text = text, Foreground = Brushes.Gray, FontSize = 10, TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 2),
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

    /// <summary>The compass rose, while the vector layer is on. Null when it is off.</summary>
    private TileRidge.Overlays.CompassRoseLayer? _compass;

    private static TextBlock Header(string text) => new()
    {
        Text = text,
        Foreground = Brushes.White,
        FontWeight = FontWeight.SemiBold,
        Margin = new Thickness(0, 6, 0, 0)
    };
}
