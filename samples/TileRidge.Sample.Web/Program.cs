using System.Runtime.InteropServices.JavaScript;
using TileRidge.Camera;
using TileRidge.Tiles;
using TileRidge.Places;
using TileRidge.Interop;
using TileRidge.Web;
using TileRidge.Gl;

// The whole browser host. Everything else — camera, tile selection, terrain, shading — is the
// same engine the Windows builds run.
internal static partial class Program
{
    private static TileRidgeView? _view;

    private static async Task Main()
    {
        var view = await TileRidgeView.CreateAsync("tileridge");
        if (view is null)
        {
            Console.Error.WriteLine("TileRidge: this browser has no WebGL2.");
            return;
        }
        _view = view;

        view.UseDefaultSources();

        // Where the pointer is on the ground, kept here for the page to read. Formatted on this
        // side because the page would otherwise have to know about Mercator.
        view.PointerOverGround += (_, _, ground) =>
        {
            if (ground is null) { _pointerPosition = ""; return; }
            var (lon, lat) = TileRidge.Geo.GeoJson.ToLonLat(ground.X, ground.Y);
            var metres = view.Engine.GroundMetresAt(ground.X, ground.Y);
            _pointerPosition = $"{Math.Abs(lat):F5}\u00b0{(lat >= 0 ? 'N' : 'S')}"
                             + $"  {Math.Abs(lon):F5}\u00b0{(lon >= 0 ? 'E' : 'W')}"
                             + (metres is { } m ? $"   {m:F0} m" : "");
        };

        // Mount Rainier, tilted, because flat ground shows none of the point of this.
        view.GoTo(centerX: -13554253, centerY: 5912730, resolution: 24, pitch: 55);
        view.Camera.MaxPitch = MapCamera.PitchCeiling;

        // The module has to be imported before any of its functions can be called. Relative
        // paths resolve against _framework/, so "../" is the application base.
        await JSHost.ImportAsync("tileridge-page", "../tileridge-page.js");

        // Hand the page the list of places so it can build its own buttons. This is also the
        // pattern for driving the map from an ASP.NET page: export what you want to expose and
        // call it from ordinary JavaScript.
        Page.SetPlaces(string.Join('\n', NotablePlaces.All.Select(p => p.Name)));

        // The ground buttons were wired before this view existed, so they are labelled from a
        // map that was not there. Label them again now they can be asked.
        Page.PaintGround();

        // A click on a pin goes straight back to the page. This is the half that makes markers
        // useful from an ASP.NET page: the page says where the pins are and is told which one was
        // clicked, and never has to know anything about the renderer.
        view.Engine.MarkerClicked += marker => Page.MarkerClicked(
            marker.Id ?? "", marker.X, marker.Y, marker.GroundMetres ?? 0);

        // The baked district. It is fetched rather than embedded so the page starts drawing the
        // map first and the city appears when it arrives.
        if (await view.LoadCityAsync("cities/amsterdam.json"))
        {
            var c = view.Engine.Scene!;
            Page.SetCity($"{c.Name}: {c.BuildingCount} buildings, {c.CarCount} cars, {c.WalkerCount} on foot");
        }
    }

    /// <summary>
    /// Adds a pin, from ordinary JavaScript. Coordinates are EPSG:3857, the same as the camera's.
    ///
    /// Colour is a hex string because the marshaller takes simple types well and a tuple badly;
    /// an empty string means the default red.
    /// </summary>
    [JSExport]
    internal static void AddMarker(string id, double x, double y, string colourHex)
    {
        if (_view is null) return;
        _view.Engine.Markers.Add(new TileRidge.Scene.MapMarker(x, y, id, ParseColour(colourHex)));
    }

    /// <summary>Adds a pin by longitude and latitude, which is what a web page usually has.</summary>
    [JSExport]
    internal static void AddMarkerLonLat(string id, double longitude, double latitude, string colourHex)
    {
        if (_view is null) return;
        var place = new Landmark(id, longitude, latitude, 1);
        var (x, y) = place.Center;
        _view.Engine.Markers.Add(new TileRidge.Scene.MapMarker(x, y, id, ParseColour(colourHex)));
    }

    [JSExport]
    internal static void ClearMarkers() => _view?.Engine.Markers.Clear();

    /// <summary>
    /// Zeroes the tile-build counters, so a measurement covers a known stretch of time rather than
    /// everything since the page loaded. The figures appear at the end of the status line.
    /// </summary>
    [JSExport]
    internal static void ResetBuildStats() => _view?.Engine.BuildingTiles.ResetBuildStatistics();

    // ---- optional graphics-card features ---------------------------------------
    //
    // Exported rather than wired to fixed buttons, because this is also the pattern an ASP.NET
    // or Razor page would use to drive the map from its own UI.

    /// <summary>Samples per pixel for antialiasing: 0 off, or 2, 4, 8, 16.</summary>
    [JSExport]
    internal static void SetMultisampling(int samples)
    {
        if (_view is not null) _view.Engine.Gpu.Multisampling = samples;
    }

    /// <summary>Anisotropic filtering level, 1 to whatever the browser allows.</summary>
    [JSExport]
    internal static void SetAnisotropy(double level)
    {
        if (_view is not null) _view.Engine.Gpu.Anisotropy = (float)level;
    }

    /// <summary>
    /// Curve the ground onto a globe, and pull the camera back far enough to see it.
    ///
    /// Returns whether the globe is now on. The camera move comes with it because the warp only
    /// does anything past a couple of thousand ground metres a pixel, and a switch that appears
    /// to do nothing at a city view is worse than no switch at all.
    /// </summary>
    /// <summary>
    /// NASA's Black Marble over the night side. Returns whether it is now on.
    ///
    /// Turns the sun on with it: the lights are drawn where the sun has set, so with a fixed
    /// light there is no night anywhere and ticking this would appear to do nothing.
    /// </summary>
    [JSExport]
    internal static bool ToggleCityLights()
    {
        if (_view is null) return false;
        var engine = _view.Engine;
        var on = !engine.HasNightLights;
        if (on)
        {
            engine.SetNightLightsSource(TileRidge.Tiles.Basemaps.NasaBlackMarble(Basemaps.DefaultUserAgent));
            engine.NightLightsOpacity = 1f;
            engine.Sun.Enabled = true;
        }
        else
        {
            engine.NightLightsOpacity = 0f;
            engine.SetNightLightsSource(null);
        }
        engine.InvalidateNow();
        return on;
    }

    private static TileRidge.Weather.WeatherOverlay? _weather;
    private static int _weatherField;

    /// <summary>
    /// Steps through the weather fields: none, cloud, temperature, precipitation, wind, radar.
    ///
    /// Here to put a data field in front of WebGL at all. The tile record grew from 24 floats
    /// to 28 when the field's texture went in, and the browser walks that record at a stride
    /// written out by hand - so this is also the switch that says whether every tile on the web
    /// is still being read from the right place.
    /// </summary>
    [JSExport]
    internal static string CycleWeatherField()
    {
        if (_view is null) return "none";
        _weather ??= new TileRidge.Weather.WeatherOverlay(_view.Engine);
        _weatherField = (_weatherField + 1) % 6;
        var field = _weatherField switch
        {
            1 => TileRidge.Weather.WeatherField.Cloud,
            2 => TileRidge.Weather.WeatherField.Temperature,
            3 => TileRidge.Weather.WeatherField.Precipitation,
            4 => TileRidge.Weather.WeatherField.Wind,
            5 => TileRidge.Weather.WeatherField.Radar,
            _ => (TileRidge.Weather.WeatherField?)null,
        };
        _weather.Show(field);
        _view.Engine.InvalidateNow();
        return field?.ToString() ?? "none";
    }

    [JSExport]
    internal static bool ToggleGlobe()
    {
        if (_view is null) return false;
        var engine = _view.Engine;
        var on = !engine.Globe.Enabled;
        engine.Globe.Enabled = on;
        if (on)
        {
            var cam = engine.Camera;
            var radius = 6378137.0 * TileRidge.Terrain.MercatorElevation.UnitsPerMetre(cam.CenterY);
            cam.Resolution = 2 * radius / (Math.Max(cam.Height, 1) * 0.8);
            // Tilt left alone: the globe levels the view itself and gives the tilt back on the way in.
        }
        engine.InvalidateNow();
        return on;
    }

    /// <summary>Measure GPU time per frame, where the browser exposes a timer query.</summary>
    [JSExport]
    internal static void SetGpuTiming(bool on)
    {
        if (_view is not null) _view.Engine.Gpu.GpuTiming = on;
    }

    /// <summary>
    /// Hold the map inside one rectangle of the world, in degrees. Pass all four as NaN to
    /// clear it and give the whole world back.
    ///
    /// The view cannot then be panned or zoomed to look outside it, and no tile outside it is
    /// fetched. Useful for a page that is about one city and should stay there.
    /// </summary>
    [JSExport]
    internal static void SetBounds(double west, double south, double east, double north)
    {
        if (_view is null) return;
        if (double.IsNaN(west) || double.IsNaN(south) || double.IsNaN(east) || double.IsNaN(north))
        {
            _view.Engine.Camera.Bounds = null;
            return;
        }
        var bounds = new MapBounds(west, south, east, north);
        _view.Engine.Camera.Bounds = bounds;
        var (x0, y0, x1, y1) = bounds.ToProjected();
        _view.Engine.Camera.CenterX = (x0 + x1) / 2;
        _view.Engine.Camera.CenterY = (y0 + y1) / 2;
        _view.Engine.Camera.Resolution = Math.Max((x1 - x0) / Math.Max(_view.Engine.Camera.Width, 1), 0.1);
    }

    /// <summary>A square of the given width in kilometres around a point, instead of a rectangle.</summary>
    [JSExport]
    internal static void SetBoundsAround(double longitude, double latitude, double kilometres)
    {
        var b = MapBounds.Around(longitude, latitude, kilometres);
        SetBounds(b.MinLongitude, b.MinLatitude, b.MaxLongitude, b.MaxLatitude);
    }

    /// <summary>
    /// Colour buildings by what they are for — housing, offices, shops, works, schools — rather
    /// than all the same. Returns how many of the resident buildings got a style.
    ///
    /// Turning it on after a city has loaded rebuilds its tiles, because a building carries its
    /// style in its vertices and only gets one while its tile is decoded.
    /// </summary>
    [JSExport]
    internal static void SetBuildingColours(bool on)
    {
        if (_view is not null) _view.Engine.BuildingColours.Enabled = on;
    }

    /// <summary>Windows, mullions and floor bands on the walls, 0 to 1.</summary>
    [JSExport]
    internal static void SetFacades(double strength)
    {
        if (_view is null) return;
        _view.Engine.Gpu.BuildingFacades = (float)strength;
        // Reflections ride with the facade here rather than getting a control of their own:
        // they only do anything where there is glass, and a second switch that does nothing
        // until the first is on is worse than no switch.
        _view.Engine.Gpu.Reflections = (float)strength * 0.7f;
    }

    /// <summary>What the facade strength is now, so the page can show what a preset chose.</summary>
    [JSExport]
    internal static double Facades() => _view?.Engine.Gpu.BuildingFacades ?? 0;

    /// <summary>What multisampling is set to now, so the page can show what a preset chose.</summary>
    [JSExport]
    internal static int Multisampling() => _view?.Engine.Gpu.Multisampling ?? 0;

    /// <summary>What anisotropy is set to now, for the same reason.</summary>
    [JSExport]
    internal static double Anisotropy() => _view?.Engine.Gpu.Anisotropy ?? 1;

    /// <summary>Whether GPU timing is on now. A preset turns it off, and the button has to follow.</summary>
    [JSExport]
    internal static bool GpuTiming() => _view?.Engine.Gpu.GpuTiming ?? false;

    /// <summary>
    /// Choose the settings above to suit whatever the browser is drawing with: 0 off, 1
    /// balanced, 2 quality. Takes effect on the next frame, and again only if the context comes
    /// back as a different device. Returns what the engine settled on, so the page can show it.
    /// </summary>
    [JSExport]
    internal static string AutoConfigureGpu(int preset)
    {
        if (_view is null) return "";
        _view.Engine.AutoConfigureGpu = preset switch
        {
            1 => GpuPreset.Balanced,
            2 => GpuPreset.Quality,
            _ => GpuPreset.Off,
        };
        return _view.Engine.AutoConfigureGpu.ToString();
    }

    /// <summary>
    /// What the browser actually did with the above, one line per feature.
    ///
    /// The page shows this verbatim. WebGL2 cannot provide everything the desktop can, and the
    /// honest thing is to say which, rather than leave a switch looking as though it worked.
    /// </summary>
    [JSExport]
    internal static string GpuFeatures() => _view is null ? "" : _view.Engine.GpuFeatures.ToString();

    /// <summary>
    /// The 3D ground and its relief shading.
    ///
    /// These were keys — T and H — until a search box arrived on this page and a place name
    /// started working the map. A page cannot own single letters, so they are controls now.
    /// </summary>
    [JSExport]
    internal static bool ToggleTerrain()
    {
        if (_view is null) return false;
        var on = !_view.Engine.TerrainOptions.Enabled;
        _view.Engine.SetTerrainEnabled(on);
        return on;
    }

    [JSExport]
    internal static bool TerrainEnabled() => _view?.Engine.TerrainOptions.Enabled ?? false;

    /// <summary>Returns the strength it settled on, so the page can label the switch.</summary>
    [JSExport]
    internal static double ToggleHillshade()
    {
        if (_view is null) return 0;
        _view.Engine.HillshadeStrength = _view.Engine.HillshadeStrength > 0 ? 0 : 0.7;
        return _view.Engine.HillshadeStrength;
    }

    [JSExport]
    internal static double HillshadeStrength() => _view?.Engine.HillshadeStrength ?? 0;

    /// <summary>
    /// The sun, driven from the page.
    ///
    /// Here rather than in a panel because this head has no Avalonia: the buttons are plain HTML
    /// calling in, which is also how an ASP.NET page would drive the map.
    /// </summary>
    [JSExport]
    internal static bool ToggleSun(double timeScale)
    {
        if (_view is null) return false;
        _view.Engine.Sun.TimeScale = timeScale;
        _view.Engine.Sun.Enabled = !_view.Engine.Sun.Enabled;
        return _view.Engine.Sun.Enabled;
    }

    [JSExport]
    internal static void SetSunSpeed(double timeScale)
    {
        if (_view is not null) _view.Engine.Sun.TimeScale = timeScale;
    }

    /// <summary>Jumps the simulated clock, in hours, so dawn and dusk can be reached at once.</summary>
    [JSExport]
    internal static void NudgeSun(double hours)
    {
        if (_view is not null) _view.Engine.Sun.SetTime(_view.Engine.Sun.Now.AddHours(hours));
    }

    /// <summary>The simulated time and how light it is, for the page to show.</summary>
    [JSExport]
    internal static string SunState() =>
        _view is null || !_view.Engine.Sun.Enabled
            ? ""
            : $"{_view.Engine.Sun.Now:yyyy-MM-dd HH:mm} UTC   daylight {_view.Engine.Daylight:F2}";

    [JSExport]
    internal static int MarkerCount() => _view?.Engine.Markers.Count ?? 0;

    /// <summary>
    /// Shows a Mapsui vector layer on the map: geometry, symbols and labels styled by Mapsui's
    /// own renderers, which this engine does not reimplement. Mapsui draws them into tiles and
    /// they are composited over the basemap like any other raster layer.
    ///
    /// Reports how many layers of the Mapsui map it picked up, which is what
    /// <c>UnsupportedLayers</c> would have listed as lost.
    /// </summary>
    [JSExport]
    internal static int ShowDemoVectorLayer(bool on)
    {
        if (_view is null) return 0;
        if (!on)
        {
            _view.Engine.ClearVectorSource();
            _compass?.Dispose();
            _compass = null;
            return 0;
        }

        // The layer rather than the bare features: Mapsui walks a Features sequence once, when
        // it is set, so a rose handed over directly would stay where the camera was.
        _compass?.Dispose();
        _compass = new TileRidge.Overlays.CompassRoseLayer(_view.Engine);
        _view.Engine.SetVectorSource(new MapsuiVectorSource(_compass.Map));
        return _compass.Map.UnsupportedLayers().Count;
    }

    private static TileRidge.Overlays.CompassRoseLayer? _compass;

    /// <summary>Drops the sample's own demonstration pins and reports how many. Driven by the page.</summary>
    [JSExport]
    internal static int ShowDemoMarkers(bool on)
    {
        if (_view is null) return 0;
        _view.Engine.Markers.Clear();
        if (on) _view.Engine.Markers.AddRange(TileRidge.Samples.DemoMarkers.For(_view.Engine.Camera));
        return _view.Engine.Markers.Count;
    }

    private static (float R, float G, float B)? ParseColour(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var t = hex.TrimStart('#');
        if (t.Length != 6 || !int.TryParse(t, System.Globalization.NumberStyles.HexNumber,
                                           System.Globalization.CultureInfo.InvariantCulture, out var v))
            return null;
        return (((v >> 16) & 0xFF) / 255f, ((v >> 8) & 0xFF) / 255f, (v & 0xFF) / 255f);
    }

    /// <summary>
    /// Turns the streamed 3D buildings on or off. Returns a short status for the page.
    ///
    /// Async because the tile URL has to be read from OpenFreeMap's TileJSON: it carries a
    /// planet-build stamp, and the unstamped path answers 200 with an empty body, which would
    /// look like a world with no buildings in it rather than an error.
    /// </summary>
    [JSExport]
    internal static async Task<string> SetWorldBuildings(bool on)
    {
        if (_view is null) return "not ready";
        if (!on)
        {
            _view.Engine.SetBuildingSource(null);
            return "off";
        }

        var source = await BuildingSources.OpenFreeMapAsync();
        if (source is null) return "OpenFreeMap would not answer";
        _view.Engine.SetBuildingSource(source);
        return "on";
    }

    /// <summary>How the streamed building layer is getting on, for the page's status line.</summary>
    [JSExport]
    internal static string WorldBuildingStatus()
    {
        var b = _view?.Engine.BuildingTiles;
        if (b is null || !b.HasSource) return "off";
        var trees = b.TreeCount > 0 ? $", {b.TreeCount:N0} trees" : "";
        return $"{b.BuildingCount:N0} buildings in {b.ResidentTiles} tiles{trees}";
    }

    /// <summary>
    /// Plants trees over the woodland and parkland of the same tiles. Needs the buildings to be
    /// on, because that is what points the vector layer at a source.
    /// </summary>
    /// <summary>
    /// 0 clear, 1 rain, 2 snow, with an intensity of 0 to 1. Returns how many particles the
    /// next frame will draw, which is zero while it is clear.
    /// </summary>
    /// <summary>
    /// Turns the sky on, and tilts into it: below about 67 degrees the whole frame is ground
    /// and an atmosphere would be drawn entirely behind it, so the button would do nothing
    /// visible and look broken.
    /// </summary>
    [JSExport]
    internal static bool SetSky(bool on)
    {
        if (_view is null) return false;
        _view.Engine.Sky.Enabled = on;
        if (on && _view.Camera.Pitch < 72) _view.Engine.SetPitch(72);
        return _view.Engine.Sky.Enabled;
    }

    [JSExport]
    internal static int SetWeather(int kind, double intensity)
    {
        if (_view is null) return 0;
        _view.Engine.Weather.Kind = kind switch
        {
            1 => TileRidge.Scene.WeatherKind.Rain,
            2 => TileRidge.Scene.WeatherKind.Snow,
            _ => TileRidge.Scene.WeatherKind.None,
        };
        _view.Engine.Weather.Intensity = intensity;
        return _view.Engine.Weather.ParticleCount;
    }

    /// <summary>
    /// Dusk with a floodlight on the view centre, or back to daylight with none.
    ///
    /// Both together, because either alone shows nothing: a lamp at noon is invisible, and dusk
    /// on its own is only a dark map. Returns how many lamps the next frame will read.
    /// </summary>
    [JSExport]
    internal static int SetFloodlight(bool on)
    {
        if (_view is null) return 0;
        var engine = _view.Engine;
        engine.Lights.Clear();
        if (!on)
        {
            engine.Lights.Enabled = false;
            engine.LightLevel = null;
            engine.InvalidateNow();
            return 0;
        }

        engine.LightLevel = 0.15f;
        var metres = TileRidge.Terrain.MercatorElevation.UnitsPerMetre(engine.Camera.CenterY);
        var range = engine.Camera.Resolution
                  * Math.Min(engine.Camera.Width, engine.Camera.Height) * 0.45 / Math.Max(metres, 1e-9);
        engine.Lights.Add(new TileRidge.Scene.MapLight(
            engine.Camera.CenterX, engine.Camera.CenterY,
            HeightMetres: Math.Max(range * 0.08, 8),
            BearingDegrees: 90, TiltDegrees: 30,
            ConeDegrees: 70, RangeMetres: Math.Max(range, 40),
            Intensity: 1.8,
            GroundMetres: engine.GroundMetresAt(engine.Camera.CenterX, engine.Camera.CenterY) ?? 0));
        engine.Lights.Enabled = true;
        engine.InvalidateNow();
        return engine.Lights.Count;
    }

    /// <summary>
    /// Roads drawn as geometry on the ground rather than painted into the basemap. Needs the
    /// buildings on, since they come off the same vector tiles, and a close view.
    /// </summary>
    [JSExport]
    internal static bool SetRoads(bool on)
    {
        if (_view is null) return false;
        _view.Engine.Roads.Enabled = on;
        return _view.Engine.Roads.Enabled;
    }

    /// <summary>
    /// The sea, lakes and rivers as a surface. Off the same vector tiles as the buildings, so it
    /// needs those on, and it shows itself most at a grazing angle rather than in plan view.
    /// </summary>
    [JSExport]
    internal static bool SetWater(bool on)
    {
        if (_view is null) return false;
        _view.Engine.Water.Enabled = on;
        return _view.Engine.Water.Enabled;
    }

    [JSExport]
    internal static bool SetTrees(bool on)
    {
        if (_view is null) return false;
        _view.Engine.Trees.Enabled = on;
        return _view.Engine.Trees.Enabled;
    }

    /// <summary>Called from the page to show or hide the traffic. Returns the new state.</summary>
    /// <summary>
    /// The basemap labels, newline-separated and in order, so the page can build its list from
    /// this table rather than keeping a copy. A second copy in JavaScript is a copy that drifts.
    /// </summary>
    [JSExport]
    internal static string BasemapLabels()
    {
        var labels = new string[Basemaps_.Length];
        for (int i = 0; i < Basemaps_.Length; i++) labels[i] = Basemaps_[i].Label;
        return string.Join("\n", labels);
    }

    /// <summary>Index of the basemap now showing, so the page can set its list's initial value.</summary>
    [JSExport]
    internal static int BasemapIndex() => _basemapIndex;

    /// <summary>
    /// Shows the basemap at <paramref name="index"/>. Called from the page: this is also the
    /// pattern for driving the control from a Razor page or any other host that is not Avalonia.
    /// </summary>
    [JSExport]
    internal static string SetBasemap(int index)
    {
        if (_view is null) return "";
        if (index < 0 || index >= Basemaps_.Length) return CurrentBasemap();
        _basemapIndex = index;
        var (_, make, shade, _) = Basemaps_[_basemapIndex];
        _view.Engine.SetTileSource(make());
        _view.Engine.HillshadeStrength = shade;
        _view.Engine.InvalidateNow();
        return CurrentBasemap();
    }

    /// <summary>Steps to the next basemap. Part of the page's scripting surface.</summary>
    [JSExport]
    internal static string SwitchBasemap() => SetBasemap((_basemapIndex + 1) % Basemaps_.Length);

    private static int _basemapIndex;

    /// <summary>
    /// The basemaps, from the one list every head shares.
    ///
    /// No disk to cache to in a browser, so each source is used as the catalogue builds it;
    /// what comes from the catalogue is which basemaps there are, what they are called, what
    /// has to be credited and how hard to shade the ground under each one.
    /// </summary>
    private static readonly (string Label, Func<ITileByteSource> Make, double Shade, string Attribution)[] Basemaps_ =
        BasemapCatalog.All
            .Select(c => (c.Label, Make: (Func<ITileByteSource>)(() => c.Make(Basemaps.DefaultUserAgent)), c.Shade, c.Attribution))
            .ToArray();

    /// <summary>
    /// Label and attribution for the basemap now showing, newline-separated.
    ///
    /// Attribution is not decoration here: the default imagery is CC BY, and the credit line is a
    /// condition of the licence rather than a courtesy.
    /// </summary>
    [JSExport]
    internal static string CurrentBasemap()
    {
        var (label, _, _, attribution) = Basemaps_[_basemapIndex];
        // Required whenever the streamed buildings are on screen: the footprints are
        // OpenStreetMap's, under ODbL, served by OpenFreeMap.
        var buildings = _view?.Engine.BuildingTiles.HasSource == true
            ? $"  |  {BuildingSources.OpenFreeMapAttribution}" : "";
        return $"{label}\n{attribution}  |  Elevation: AWS Terrain Tiles{buildings}";
    }

    [JSExport]
    internal static bool ToggleTraffic()
    {
        if (_view is null) return false;
        _view.ShowMovers = !_view.ShowMovers;
        return _view.ShowMovers;
    }

    /// <summary>
    /// Where the pointer is on the ground, as "lat,lon,metres" — or an empty string past the
    /// horizon. The page reads this on each pointer move rather than being pushed to, because an
    /// interop call per mouse move in the other direction is the expensive way round.
    /// </summary>
    [JSExport]
    internal static string PointerPosition() => _pointerPosition;

    private static string _pointerPosition = "";

    /// <summary>
    /// The searchable place list, fetched the first time the box is typed in.
    ///
    /// Not part of the boot payload: it is three quarters of a megabyte, and holding up the first
    /// frame of the map for a box most people never touch is the wrong trade on a web page.
    /// </summary>
    /// <param name="url">
    /// An absolute URL. The browser's HttpClient has no base address — a relative path comes
    /// back as net_http_client_invalid_requesturi — so the page, which knows where it is,
    /// resolves it and passes it in.
    /// </param>
    [JSExport]
    internal static async Task<string> LoadPlaces(string url)
    {
        if (_places is not null) return $"{_places.Count}";
        try
        {
            using var http = new HttpClient();
            var bytes = await http.GetByteArrayAsync(url);
            _places = PlaceIndex.Load(new MemoryStream(bytes));
            return $"{_places.Count}";
        }
        catch (Exception ex) { return $"error: {ex.Message}"; }
    }

    private static PlaceIndex? _places;
    private static IReadOnlyList<TileRidge.Places.Place> _hits = [];

    /// <summary>One result per line: "name, country\tpopulation".</summary>
    [JSExport]
    internal static string SearchPlaces(string query)
    {
        if (_places is null) return "";
        _hits = _places.Search(query, 10);
        return string.Join("\n", _hits.Select(h =>
            $"{h.Describe()}\t{(h.Population > 0 ? h.Population.ToString("N0") : "")}"));
    }

    [JSExport]
    internal static void GoToSearchResult(int index)
    {
        if (_view is null || index < 0 || index >= _hits.Count) return;
        var p = TileRidge.Geo.GeoJson.ToMercator(_hits[index].Longitude, _hits[index].Latitude);
        _view.GoTo(p.X, p.Y, 4, _view.Camera.Pitch);
    }

    /// <summary>The credit the place data's licence requires.</summary>
    [JSExport]
    internal static string PlaceAttribution() => _places?.Attribution ?? "";

    /// <summary>Called from the page when a place button is clicked.</summary>
    [JSExport]
    internal static void GoToPlace(int index)
    {
        var places = NotablePlaces.All.ToArray();
        if (_view is null || index < 0 || index >= places.Length) return;
        var place = places[index];
        var (x, y) = place.Center;
        _view.GoTo(x, y, place.Resolution, _view.Camera.Pitch);
    }

    /// <summary>Called from the page to start or stop the rotation. Returns the new state.</summary>
    [JSExport]
    internal static bool ToggleSpin(double degreesPerSecond)
    {
        if (_view is null) return false;
        var on = _view.Engine.SpinDegreesPerSecond == 0;
        _view.Engine.SpinDegreesPerSecond = on ? degreesPerSecond : 0;
        _view.Engine.InvalidateNow();
        return on;
    }
}

internal static partial class Page
{
    [JSImport("setCity", "tileridge-page")]
    internal static partial void SetCity(string description);

    [JSImport("setPlaces", "tileridge-page")]
    internal static partial void SetPlaces(string newlineSeparatedNames);

    [JSImport("paintGround", "tileridge-page")]
    internal static partial void PaintGround();

    [JSImport("markerClicked", "tileridge-page")]
    internal static partial void MarkerClicked(string id, double x, double y, double groundMetres);
}
