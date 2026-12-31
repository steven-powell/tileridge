using TileRidge.Camera;
using Mapsui;

namespace TileRidge.Scene;

/// <summary>
/// A pin on the map: where it stands, what it is called, and what colour to draw it.
///
/// <see cref="Id"/> is the caller's own handle — it is what comes back from a click, and what an
/// ASP.NET page or an Avalonia view uses to look up whatever the pin stands for. It is never
/// interpreted here.
/// </summary>
public sealed record MapMarker(
    double X,
    double Y,
    string? Id = null,
    (float R, float G, float B)? Colour = null)
{
    /// <summary>
    /// Elevation in metres, once terrain has resolved it. Null means not yet known.
    ///
    /// The engine fills this in from the elevation the tiles are drawn at. Settable so a caller
    /// who already knows a pin's height can supply it and skip the wait, and so tests can pin it.
    /// </summary>
    public float? GroundMetres { get; set; }
}

/// <summary>
/// The markers on a map, and the hit-testing that turns a click into one of them.
///
/// Markers deliberately do not go through <see cref="CityScene"/>. The city has a distance cull,
/// a movers switch and a minimum pixel size, all of which are right for traffic and wrong for a
/// pin that must be clickable wherever it is — and keeping the two apart means the city's own
/// instance count still means what it says.
/// </summary>
public sealed class MarkerLayer
{
    private readonly List<MapMarker> _markers = new();

    /// <summary>How tall a pin is drawn, in device-independent pixels, at any zoom.</summary>
    public double PixelHeight { get; set; } = 30;

    /// <summary>
    /// How close a click has to land, in pixels, to count as hitting a pin. Measured against the
    /// pin's head rather than its tip, because that is the part the eye aims at.
    /// </summary>
    public double HitRadiusPixels { get; set; } = 16;

    public IReadOnlyList<MapMarker> Markers => _markers;
    public int Count => _markers.Count;

    /// <summary>Raised whenever the set of markers changes, so the engine can rebuild and redraw.</summary>
    public event Action? Changed;

    public void Add(MapMarker marker)
    {
        ArgumentNullException.ThrowIfNull(marker);
        _markers.Add(marker);
        Changed?.Invoke();
    }

    public void AddRange(IEnumerable<MapMarker> markers)
    {
        ArgumentNullException.ThrowIfNull(markers);
        var before = _markers.Count;
        _markers.AddRange(markers);
        if (_markers.Count != before) Changed?.Invoke();
    }

    public bool Remove(MapMarker marker)
    {
        var removed = _markers.Remove(marker);
        if (removed) Changed?.Invoke();
        return removed;
    }

    /// <summary>Removes every marker carrying this id. Returns how many went.</summary>
    public int RemoveById(string id)
    {
        var removed = _markers.RemoveAll(m => m.Id == id);
        if (removed > 0) Changed?.Invoke();
        return removed;
    }

    public void Clear()
    {
        if (_markers.Count == 0) return;
        _markers.Clear();
        Changed?.Invoke();
    }

    /// <summary>
    /// The marker nearest a screen position, or null if none is within <see cref="HitRadiusPixels"/>.
    ///
    /// Hit-testing is done in screen space against the pin's head, not against its anchor: a pin is
    /// drawn standing up, so on a tilted view the head can be tens of pixels from the point it
    /// marks, and testing the anchor would mean clicking the ground below a pin rather than the pin.
    ///
    /// <paramref name="isVisible"/> lets the caller reject a pin hidden behind terrain. A pin is a
    /// real solid here, so the depth buffer already hides one behind a ridge; without this the
    /// invisible pin would still answer clicks.
    /// </summary>
    public MapMarker? HitTest(
        MapCamera camera,
        double screenX,
        double screenY,
        double exaggeration,
        Func<MapMarker, bool>? isVisible = null)
    {
        if (_markers.Count == 0) return null;

        var projector = new GroundProjector(camera);
        MapMarker? best = null;
        var bestDistance = HitRadiusPixels;

        foreach (var marker in _markers)
        {
            if (!TryHeadPosition(marker, projector, exaggeration, out var hx, out var hy)) continue;

            var dx = hx - screenX;
            var dy = hy - screenY;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance > bestDistance) continue;
            if (isVisible is not null && !isVisible(marker)) continue;

            bestDistance = distance;
            best = marker;
        }

        return best;
    }

    /// <summary>
    /// Where a pin's head lands on screen, which is both what the hit test aims at and what a host
    /// would anchor a tooltip to.
    /// </summary>
    public bool TryHeadPosition(
        MapMarker marker,
        in GroundProjector projector,
        double exaggeration,
        out double screenX,
        out double screenY)
    {
        screenX = screenY = 0;
        var heightUnits = GroundUnits(marker) * exaggeration;

        var unitsPerPixel = projector.UnitsPerHorizontalPixelAt(marker.X, marker.Y, heightUnits);
        if (unitsPerPixel is not { } upp) return false;

        // The head sits about seven tenths of the way up the pin; see Models.Pin.
        var headUnits = heightUnits + PixelHeight * HeadFraction * upp;
        var head = projector.ToScreen(marker.X, marker.Y, headUnits);
        if (!head.Visible) return false;

        screenX = head.X;
        screenY = head.Y;
        return true;
    }

    /// <summary>Where up the pin its widest point is, matching the profile in <see cref="Models.Pin"/>.</summary>
    public const double HeadFraction = 0.70;

    /// <summary>
    /// A marker's ground height in render units before exaggeration — metres times the Mercator
    /// stretch at its own latitude.
    ///
    /// The one place this is worked out. Drawing and hit-testing each had their own copy, and the
    /// hit-test's left the stretch out: at Rainier that put the head it tested about 200 pixels
    /// below the pin on screen, so clicking a pin missed it. Worse, the harness clicked wherever
    /// this said, so it agreed with itself and the check passed.
    /// </summary>
    /// <param name="unitScale">
    /// <see cref="TileRidge.Geo.MapBody.UnitScale"/>, so a height in metres means this body's
    /// metres. 1 on the earth.
    /// </param>
    public static double GroundUnits(MapMarker marker, double unitScale = 1.0)
        => (marker.GroundMetres ?? 0) * Terrain.MercatorElevation.UnitsPerMetre(marker.Y, unitScale);
}
