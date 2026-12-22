using Mapsui;
using TileRidge.Terrain;

namespace TileRidge.Scene;

/// <summary>
/// Traffic anywhere in the world, built from the roads that arrive with the vector tiles the
/// buildings already come from.
///
/// The baked district that ships with the samples holds its own streets and never changes. This
/// is the opposite: the roads under the camera are whatever the tile layer happens to hold right
/// now, and they change as the view moves. So the scene is rebuilt — not every frame, which
/// would be wasteful and would teleport every vehicle, but when the view has moved far enough
/// from where the current one was built, or when the roads underneath it have changed.
///
/// It produces an ordinary <see cref="CityScene"/>, so everything downstream — the simulation,
/// the ground resolution, the draw path, the distance fade, all four backends — is the code that
/// already drives the baked district.
/// </summary>
public sealed class StreetTraffic
{
    private (double X, double Y) _builtAt;
    private int _builtFromTiles = -1;
    private double _builtRadius;

    /// <summary>The scene, or null if nothing has been built yet.</summary>
    public CityScene? Scene { get; private set; }

    public bool Enabled { get; set; }

    public int Cars { get; set; } = 220;
    public int Walkers { get; set; } = 180;

    /// <summary>
    /// How far from the camera roads are taken in, when <see cref="AutoRadius"/> is off.
    ///
    /// A fixed circle is the wrong shape for this: a given number of vehicles spread over 900
    /// metres is a busy city seen from a rooftop and an empty one seen from street level, because
    /// the view at street level covers a fortieth of the area. Measured over Manhattan, a fixed
    /// 900 m radius put 236 pixels of traffic on a close view where the same count over the view
    /// itself puts a street's worth in every street.
    /// </summary>
    public double RadiusMetres { get; set; } = 900;

    /// <summary>
    /// Size the circle from what the camera can actually see, rather than from
    /// <see cref="RadiusMetres"/>. On by default.
    /// </summary>
    public bool AutoRadius { get; set; } = true;

    /// <summary>Bounds on the automatic radius, in metres.</summary>
    public double MinRadiusMetres { get; set; } = 150;
    public double MaxRadiusMetres { get; set; } = 1500;

    /// <summary>The radius the current scene was built with.</summary>
    public double BuiltRadiusMetres => _builtRadius;

    /// <summary>How many streets the last rebuild found. Zero means the tiles held no roads.</summary>
    public int StreetCount { get; private set; }

    public int Rebuilds { get; private set; }

    /// <summary>
    /// Rebuilds if the view has moved on. Returns true if the scene was replaced, which the
    /// caller needs to know because the old one's GL resources have to go.
    /// </summary>
    /// <param name="centre">The view centre, in world Mercator.</param>
    /// <param name="streets">Road centrelines currently available, in world Mercator.</param>
    /// <param name="streetTiles">How many tiles those came from; a change means new roads.</param>
    /// <param name="viewRadiusMetres">
    /// Roughly how far the camera can see, used when <see cref="AutoRadius"/> is on.
    /// </param>
    public bool Update((double X, double Y) centre, Func<IEnumerable<MPoint[]>> streets, int streetTiles,
                       double viewRadiusMetres = 0)
    {
        if (!Enabled)
        {
            if (Scene is null) return false;
            Scene = null;
            _builtFromTiles = -1;
            return true;
        }

        var unitsPerMetre = MercatorElevation.UnitsPerMetre(centre.Y);
        var movedMetres = Scene is null ? double.MaxValue
            : Math.Sqrt(Math.Pow(centre.X - _builtAt.X, 2) + Math.Pow(centre.Y - _builtAt.Y, 2)) / unitsPerMetre;

        // A third of the radius: far enough that rebuilding is rare while panning, near enough
        // that the traffic is never a circle of cars with an empty rim the camera has run into.
        var radius = AutoRadius && viewRadiusMetres > 0
            ? Math.Clamp(viewRadiusMetres, MinRadiusMetres, MaxRadiusMetres)
            : RadiusMetres;

        var farEnough = movedMetres > _builtRadius / 3;
        var roadsChanged = streetTiles != _builtFromTiles;
        // Quantised, or every scroll of the wheel would rebuild and teleport every vehicle.
        var zoomChanged = _builtRadius > 0 && Math.Abs(Math.Log2(radius / _builtRadius)) > 0.6;
        if (Scene is not null && !farEnough && !roadsChanged && !zoomChanged) return false;
        var scene = CityScene.FromStreets("streets", centre, streets(), Cars, Walkers, radius);
        StreetCount = scene.StreetCount;
        if (StreetCount == 0)
        {
            // No roads here — open country, or the tiles have not arrived. Remember what we were
            // built from anyway, or this retries on every single frame.
            _builtFromTiles = streetTiles;
            _builtAt = centre;
            _builtRadius = radius;
            if (Scene is null) return false;
            Scene = null;
            return true;
        }

        Scene = scene;
        _builtAt = centre;
        _builtFromTiles = streetTiles;
        _builtRadius = radius;
        Rebuilds++;
        return true;
    }

    /// <summary>Forces the next <see cref="Update"/> to rebuild.</summary>
    public void Invalidate() => _builtFromTiles = -1;
}
