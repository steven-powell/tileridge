using Mapsui;
using Mapsui.Layers;
using TileRidge.Data;
using TileRidge.Geo;

namespace TileRidge.Weather;

/// <summary>
/// Real weather over the map: cloud, temperature, precipitation and wind, fetched for whatever
/// is on screen and kept up with it.
///
/// <code>
/// using var weather = new WeatherOverlay(engine);
/// engine.SetVectorSource(new MapsuiVectorSource(weather.Map));   // for the icons and arrows
/// weather.Show(WeatherField.Cloud);
/// weather.Symbols = WeatherSymbolKind.Temperature | WeatherSymbolKind.Wind;
/// </code>
///
/// <para>Registers one data layer per field and leaves them switched off; <see cref="Show"/>
/// picks one. The fields are the engine's own <see cref="MapDataLayer"/>, so an application can
/// reach in and change an opacity or a band, or ignore this class and build its own from
/// <see cref="OpenMeteoClient"/>.</para>
///
/// <para>Fetching is on the view, debounced, and never on the thread that draws: a view that
/// moves outside what the last fetch covered, or a fetch older than <see cref="MaxAge"/>, starts
/// another one. Everything it touches afterwards is a reference swap, which is what the engine
/// does with the compass rose for the same reason.</para>
/// </summary>
public sealed class WeatherOverlay : IDisposable
{
    private readonly TileRidgeEngine _engine;
    private readonly OpenMeteoClient _meteo;
    private readonly RainViewerRadar? _radar;
    private readonly MemoryLayer _symbolLayer;
    private readonly bool _ownsMeteo;

    private readonly MapDataLayer _cloud;
    private readonly MapDataLayer _temperature;
    private readonly MapDataLayer _precipitation;
    private readonly MapDataLayer _wind;
    private readonly MapDataLayer? _radarLayer;

    private int _fetching;                      // 0 or 1, as an interlocked flag
    private bool _disposed;
    private double _symbolsBuiltAt;             // the resolution the marks on screen were sized for
    private DateTimeOffset _lastAttempt;        // including the ones that came back with nothing
    private double _fetchedSpanLon;             // how wide the box of the last fetch was
    private DateTimeOffset _radarFrame;         // which scan the radar layer's tiles came from

    public WeatherOverlay(TileRidgeEngine engine,
                          OpenMeteoClient? meteo = null,
                          bool includeRadar = true,
                          string? userAgent = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _meteo = meteo ?? new OpenMeteoClient(userAgent: userAgent);
        _ownsMeteo = meteo is null;

        _symbolLayer = new MemoryLayer("weather-symbols") { Features = Array.Empty<IFeature>() };
        Map = new Map();
        Map.Layers.Add(_symbolLayer);

        // A modelled field has nothing to say about a street. Below about four hundred metres a
        // pixel one cell of an eleven-kilometre model covers the whole frame, so what is drawn
        // is one colour and a lie about its precision.
        const double modelFloor = 400;

        _cloud = MapDataLayer.FromGrid(FieldName(WeatherField.Cloud), ColourRamp.CloudCover);
        _cloud.Lit = true;        // cloud is really there, and goes dark when the ground does
        _cloud.MinResolution = modelFloor;
        _cloud.Attribution = OpenMeteoClient.Attribution;
        _cloud.Description = "How much of the sky is covered, from the forecast model.";

        _temperature = MapDataLayer.FromGrid(FieldName(WeatherField.Temperature), ColourRamp.Temperature);
        _temperature.MinResolution = modelFloor;
        _temperature.Attribution = OpenMeteoClient.Attribution;
        _temperature.Description = "Air temperature two metres up.";

        _precipitation = MapDataLayer.FromGrid(FieldName(WeatherField.Precipitation), ColourRamp.Precipitation);
        _precipitation.MinResolution = modelFloor;
        _precipitation.Attribution = OpenMeteoClient.Attribution;
        _precipitation.Description = "Rain and melted snow in the last hour, from the model.";

        _wind = MapDataLayer.FromGrid(FieldName(WeatherField.Wind), ColourRamp.WindSpeed);
        _wind.MinResolution = modelFloor;
        _wind.Attribution = OpenMeteoClient.Attribution;
        _wind.Description = "Wind speed ten metres up. Turn the arrows on to see which way.";

        foreach (var layer in new[] { _cloud, _temperature, _precipitation, _wind })
            _engine.DataLayers.Add(layer);

        if (includeRadar)
        {
            _radar = new RainViewerRadar(userAgent: userAgent);
            _radarLayer = MapDataLayer.FromTiles(FieldName(WeatherField.Radar), _radar);
            _radarLayer.Attribution = RainViewerRadar.Attribution;
            _radarLayer.Description = "What radar can actually see falling, in the last ten minutes.";
            _radarLayer.Opacity = 0.85f;
            _engine.DataLayers.Add(_radarLayer);
        }

        _engine.ViewChanged += OnViewChanged;
    }

    /// <summary>The Mapsui map the icons, figures and arrows are drawn into.</summary>
    /// <remarks>
    /// Hand it to a <c>MapsuiVectorSource</c> to see them. Add your own layers to it as well if
    /// you like: this one only ever replaces the features of its own layer.
    /// </remarks>
    public Map Map { get; }

    /// <summary>The last readings fetched, or null before the first fetch lands.</summary>
    public WeatherSnapshot? Latest { get; private set; }

    /// <summary>Raised when a fetch lands, on whatever thread it landed on.</summary>
    public event Action<WeatherSnapshot>? Updated;

    /// <summary>Which marks are drawn at each post. None by default.</summary>
    public WeatherSymbolKind Symbols
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            RebuildSymbols();
            FetchIfNeeded();        // as with Show: turning marks on is not a view change
        }
    }

    /// <summary>How old a fetch may be before the next view change replaces it.</summary>
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The least time between attempts, successful or not.
    ///
    /// Without it a fetch that fails - a service down, a network away - is retried on the very
    /// next view change, and a view change is every frame of a drag. This is a free service with
    /// a daily allowance, and a map nobody is even looking at the weather on should not be
    /// spending it.
    /// </summary>
    public TimeSpan MinGapBetweenFetches { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Whether to fetch at all while nothing of the weather is on screen.
    ///
    /// Off by default, and the default is the point: an application that registers the overlay
    /// and never shows a field should not be calling a weather service on every pan. Turn it on
    /// to have the readings in hand the moment somebody asks for them.
    /// </summary>
    public bool FetchWhenHidden { get; set; }

    /// <summary>
    /// Posts across and up the view. Their product is capped by the client.
    ///
    /// <para>These are what the field's detail is made of, and there is no getting round what
    /// they cost: one call buys a hundred readings, so a view of one province is sampled every
    /// few tens of kilometres and a view of the whole planet every forty-odd degrees. At that
    /// spacing temperature still reads true - it varies smoothly with latitude, and the globe
    /// shows the Arctic cold and the tropics warm exactly as it should - while cloud becomes a
    /// wash, because cloud is the detail. Raise them for more, within the client's
    /// <see cref="OpenMeteoClient.MaxPoints"/>; the marks thin themselves separately, so a
    /// denser field does not mean a crowded one.</para>
    /// </summary>
    public int Columns { get; set; } = 12;
    public int Rows { get; set; } = 8;

    /// <summary>Everyone who needs crediting for what is currently on screen.</summary>
    public string Attribution => _radar is null
        ? OpenMeteoClient.Attribution
        : $"{OpenMeteoClient.Attribution} | {RainViewerRadar.Attribution}";

    /// <summary>
    /// Shows one field, or none, and fetches for it if what is in hand will not do.
    ///
    /// The fetch matters: nothing else would ask for one. The readings are fetched when the
    /// view changes, and switching a field on is not a view change - so on a map nobody has
    /// touched since it opened, picking a field would otherwise show an empty one until
    /// somebody panned.
    /// </summary>
    public void Show(WeatherField? field)
    {
        _engine.DataLayers.Show(field is null ? null : FieldName(field.Value));
        FetchIfNeeded();
    }

    /// <summary>
    /// Fetches for the view as it stands if the readings in hand are missing, stale, or were
    /// taken across a much wider view than this one. Does nothing if they will do.
    /// </summary>
    public void FetchIfNeeded()
    {
        if (_disposed) return;
        if (!FetchWhenHidden && Shown is null && Symbols == WeatherSymbolKind.None) return;
        if (DateTimeOffset.UtcNow - _lastAttempt < MinGapBetweenFetches) return;
        var view = _engine.View;
        if (!NeedsFetch(view)) return;
        _ = Fetch(view, CancellationToken.None);
    }

    /// <summary>
    /// Whether the readings in hand will do for this view.
    ///
    /// <para>Three ways they will not. There are none. They are older than <see cref="MaxAge"/>.
    /// Or they were taken for a much wider view: containment alone is not enough, because a
    /// fetch made with the whole planet in frame has posts tens of degrees apart, and zooming
    /// from that to one province stays inside the box it covered while the readings under it
    /// become an interpolation across half a continent.</para>
    /// </summary>
    private bool NeedsFetch(TileRidge.Camera.CameraView view)
    {
        var snapshot = Latest;
        if (snapshot is null || DateTimeOffset.UtcNow - snapshot.Taken > MaxAge) return true;
        var (west, south, east, north) = Box(view);
        if (!snapshot.Covers(west, south, east, north)) return true;
        // Three times narrower than what was fetched for, which at nine posts across is the
        // point where a post is no longer inside the frame it is meant to describe.
        return _fetchedSpanLon > 0 && east - west < _fetchedSpanLon / 3.0;
    }

    /// <summary>Which field is on screen, if any.</summary>
    public WeatherField? Shown
    {
        get
        {
            foreach (var value in Enum.GetValues<WeatherField>())
                if (_engine.DataLayers.Find(FieldName(value)) is { Enabled: true }) return value;
            return null;
        }
    }

    /// <summary>The data layer behind a field, to change its opacity or the scale it draws at.</summary>
    public MapDataLayer Layer(WeatherField field) => field switch
    {
        WeatherField.Cloud => _cloud,
        WeatherField.Temperature => _temperature,
        WeatherField.Precipitation => _precipitation,
        WeatherField.Wind => _wind,
        WeatherField.Radar => _radarLayer ?? throw new InvalidOperationException("this overlay was built without radar"),
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    /// <summary>The name a field is registered under with the engine.</summary>
    public static string FieldName(WeatherField field) => field switch
    {
        WeatherField.Cloud => "Cloud",
        WeatherField.Temperature => "Temperature",
        WeatherField.Precipitation => "Precipitation",
        WeatherField.Wind => "Wind",
        WeatherField.Radar => "Radar",
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    /// <summary>Fetches for the view as it stands now, whether or not anything has moved.</summary>
    public Task RefreshAsync(CancellationToken cancellationToken = default)
        => Fetch(_engine.View, cancellationToken);

    private void OnViewChanged(TileRidge.Camera.CameraView view)
    {
        if (_disposed) return;
        // Nothing of the weather on screen is nothing to fetch for.
        if (!FetchWhenHidden && Shown is null && Symbols == WeatherSymbolKind.None) return;

        if (NeedsFetch(view))
        {
            if (DateTimeOffset.UtcNow - _lastAttempt >= MinGapBetweenFetches)
                _ = Fetch(view, CancellationToken.None);
        }
        else if (Symbols != WeatherSymbolKind.None
                 && (_symbolsBuiltAt <= 0 || view.MetresPerPixel / _symbolsBuiltAt is > 1.6 or < 0.62))
            RebuildSymbols();
    }

    private async Task Fetch(TileRidge.Camera.CameraView view, CancellationToken cancellationToken)
    {
        // One at a time. A pan raises the view event on every frame, and a fetch for each would
        // be a hundred calls across a drag that the last one makes irrelevant anyway.
        if (Interlocked.Exchange(ref _fetching, 1) == 1) return;
        _lastAttempt = DateTimeOffset.UtcNow;
        try
        {
            var (west, south, east, north) = Box(view);
            // A little wider than the frame, so a small pan does not start another fetch.
            var padLon = (east - west) * 0.15;
            var padLat = (north - south) * 0.15;
            var snapshot = await _meteo.FetchAsync(
                Math.Max(west - padLon, -179.9), Math.Max(south - padLat, -84.0),
                Math.Min(east + padLon, 179.9), Math.Min(north + padLat, 84.0),
                Columns, Rows, cancellationToken).ConfigureAwait(false);
            if (snapshot is null || _disposed) return;

            Latest = snapshot;
            _fetchedSpanLon = snapshot.StepLon * Math.Max(snapshot.Columns - 1, 1);

            // Radar comes from a tile server whose answer moves with the clock, so the layer has
            // to be told its tiles are a picture of the last scan rather than this one.
            if (_radarLayer is not null && _radar?.FrameTime is { } frame && frame != _radarFrame)
            {
                _radarFrame = frame;
                _radarLayer.Refresh();
            }
            // Each field is a different reading of the same fetch, so all of them are refreshed
            // whichever one happens to be on screen: switching between them should not wait for
            // another call, and the engine only draws tiles for the one that is showing.
            if (_cloud.GridSource is { } c) c.Grid = snapshot.CloudCover;
            if (_temperature.GridSource is { } t) t.Grid = snapshot.Temperature;
            if (_precipitation.GridSource is { } p) p.Grid = snapshot.Precipitation;
            if (_wind.GridSource is { } w) w.Grid = snapshot.WindSpeed;
            _engine.DataLayers.Invalidate();

            RebuildSymbols();
            Updated?.Invoke(snapshot);
        }
        catch (OperationCanceledException) { }
        finally
        {
            Interlocked.Exchange(ref _fetching, 0);
        }
    }

    private void RebuildSymbols()
    {
        var snapshot = Latest;
        if (snapshot is null || _disposed) return;
        var metresPerPixel = _engine.View.MetresPerPixel;
        if (metresPerPixel <= 0) return;

        _symbolLayer.Features = Symbols == WeatherSymbolKind.None
            ? Array.Empty<IFeature>()
            : WeatherSymbols.For(snapshot, Symbols, metresPerPixel).ToList();
        _symbolsBuiltAt = metresPerPixel;
        _engine.RefreshVectorLayer();
    }

    /// <summary>The view's own rectangle in longitude and latitude, clamped to the world.</summary>
    private static (double West, double South, double East, double North) Box(TileRidge.Camera.CameraView view)
    {
        var halfX = Math.Max(view.WidthPixels, 1) * view.Resolution * 0.5;
        var halfY = Math.Max(view.HeightPixels, 1) * view.Resolution * 0.5;
        var sw = GeoJson.ToLonLat(view.CenterX - halfX, view.CenterY - halfY);
        var ne = GeoJson.ToLonLat(view.CenterX + halfX, view.CenterY + halfY);
        return (Math.Clamp(sw.Lon, -179.9, 179.8), Math.Clamp(sw.Lat, -84.0, 83.9),
                Math.Clamp(ne.Lon, -179.8, 179.9), Math.Clamp(ne.Lat, -83.9, 84.0));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _engine.ViewChanged -= OnViewChanged;
        foreach (var value in Enum.GetValues<WeatherField>())
            _engine.DataLayers.Remove(FieldName(value));
        _radar?.Dispose();
        if (_ownsMeteo) _meteo.Dispose();
    }
}

/// <summary>The fields this overlay registers.</summary>
public enum WeatherField
{
    /// <summary>How much of the sky is covered, as white over the ground.</summary>
    Cloud,
    /// <summary>Air temperature, as a heat map.</summary>
    Temperature,
    /// <summary>Modelled precipitation in the last hour.</summary>
    Precipitation,
    /// <summary>Wind speed, which the arrows give a direction to.</summary>
    Wind,
    /// <summary>What radar sees, which is nearer the truth than any of the above.</summary>
    Radar,
}
