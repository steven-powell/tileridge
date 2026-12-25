using System.Numerics;
using TileRidge.Tiles;

namespace TileRidge.Sample.Miami;

/// <summary>
/// How far off the road the pavement runs before it meets a building, every few metres along
/// the route.
///
/// <para>The crowd used to walk at eleven to seventeen metres from the centre line whatever was
/// there, which on a street of hotels put a good share of it indoors. This reads the real
/// footprints out of the same vector tiles the map already draws its buildings from, walks
/// outwards from the kerb at each point until it hits one, and remembers how far it got.</para>
///
/// <para>A table along the route rather than a test per person per frame. A person's offset then
/// costs one array lookup, which is what lets seven hundred of them be checked every time they
/// move: testing each against every footprint would be a few hundred polygon tests each.</para>
/// </summary>
internal sealed class Pavement
{
    /// <summary>How often the route is sampled, in metres.</summary>
    private const double Step = 3.0;

    /// <summary>How far out to look before giving up and calling it open ground.</summary>
    private const double Reach = 20.0;

    /// <summary>How close to a wall anyone is allowed, in metres.</summary>
    private const double Clear = 1.2;

    /// <summary>
    /// Nobody is pushed closer to the traffic than this: where the carriageway ends and the
    /// pavement begins, in metres from the centreline.
    ///
    /// Passed in rather than fixed, because the renderer now draws the road itself and the two
    /// have to agree. Take it from <c>RoadOptions.WidthMetres</c> for the widest class on
    /// the route and the crowd stands on the pavement; guess it and they stand in the road.
    /// </summary>
    private readonly double _kerb;

    private readonly double[] _left;        // metres, for a positive offset
    private readonly double[] _right;       // metres, for a negative offset
    private readonly double _routeLength;

    private Pavement(double[] left, double[] right, double routeLength, double kerb)
    {
        _left = left;
        _right = right;
        _routeLength = routeLength;
        _kerb = kerb;
    }

    /// <summary>How many footprints were read, for the line on screen.</summary>
    public int Footprints { get; private init; }

    /// <summary>
    /// Where on the pavement someone walking this side of the road is, in metres from the centre
    /// line and with the sign of the side they are on.
    /// </summary>
    /// <param name="along">How far along the route they are.</param>
    /// <param name="side">Which side: negative for the left of the direction of travel.</param>
    /// <param name="lane">
    /// Where across the pavement they keep, from 0 at the kerb to 1 at the wall. A share of what
    /// there is rather than a distance, which is what stops a crowd bunching: clamping everyone
    /// to the widest offset the pavement allows puts them all on the same line, and a street of
    /// people in single file is worse than a street of people walking through a wall.
    /// </param>
    public double Place(double along, double side, double lane)
    {
        var room = Reach;
        if (_left.Length > 0)
        {
            var at = (along % _routeLength + _routeLength) % _routeLength;
            var i = Math.Clamp((int)(at / Step), 0, _left.Length - 1);
            room = side >= 0 ? _left[i] : _right[i];
        }
        return Math.Sign(side) * (_kerb + (room - _kerb) * Math.Clamp(lane, 0, 1));
    }

    /// <summary>
    /// Reads the footprints around a route and measures the pavement either side of it.
    ///
    /// Returns null rather than throwing if the tiles cannot be had: a crowd that walks through
    /// a wall is a poorer picture, not a reason for the sample not to start.
    /// </summary>
    public static async Task<Pavement?> ReadAsync(
        (double X, double Y)[] route, double[] legLengths, double routeLength,
        double metresPerUnit, string userAgent, double kerb)
    {
        try
        {
            var template = await BuildingSources
                .ResolveTileUrlAsync(BuildingSources.OpenFreeMapTileJson, userAgent)
                .ConfigureAwait(false);
            if (template is null) return null;

            var rings = await ReadRingsAsync(template, route, userAgent).ConfigureAwait(false);
            if (rings.Count == 0) return null;

            return Measure(rings, route, legLengths, routeLength, metresPerUnit, kerb);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Every building outline near the route, in map units, with its bounding box.</summary>
    private static async Task<List<(Vector2[] Ring, float MinX, float MinY, float MaxX, float MaxY)>>
        ReadRingsAsync(string template, (double X, double Y)[] route, string userAgent)
    {
        const double HalfWorld = 20037508.342789244;
        const int Zoom = 14;                       // as deep as OpenFreeMap publishes
        var span = HalfWorld * 2 / (1 << Zoom);

        // Which tiles the route touches, with a margin wider than anyone will be asked to walk.
        var margin = 60.0;
        var minX = route.Min(p => p.X) - margin;
        var maxX = route.Max(p => p.X) + margin;
        var minY = route.Min(p => p.Y) - margin;
        var maxY = route.Max(p => p.Y) + margin;

        int Col(double x) => (int)Math.Floor((x + HalfWorld) / span);
        int Row(double y) => (int)Math.Floor((HalfWorld - y) / span);

        var rings = new List<(Vector2[], float, float, float, float)>();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        for (var col = Col(minX); col <= Col(maxX); col++)
            for (var row = Row(maxY); row <= Row(minY); row++)
            {
                var url = template
                    .Replace("{z}", Zoom.ToString())
                    .Replace("{x}", col.ToString())
                    .Replace("{y}", row.ToString());
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                using var response = await http.SendAsync(request).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;
                var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);

                var buildings = VectorTileReader.ReadBuildings(bytes, out var extent);
                if (extent <= 0) continue;

                // Tile-local coordinates to map units: x grows east from the tile's west edge,
                // y grows south from its north edge, which is why the second one is subtracted.
                var west = -HalfWorld + col * span;
                var north = HalfWorld - row * span;
                var scale = span / extent;
                foreach (var b in buildings)
                {
                    if (b.Ring.Length < 3) continue;
                    var ring = new Vector2[b.Ring.Length];
                    float rminX = float.MaxValue, rminY = float.MaxValue;
                    float rmaxX = float.MinValue, rmaxY = float.MinValue;
                    for (var i = 0; i < ring.Length; i++)
                    {
                        var x = (float)(west + b.Ring[i].X * scale);
                        var y = (float)(north - b.Ring[i].Y * scale);
                        ring[i] = new Vector2(x, y);
                        rminX = Math.Min(rminX, x); rmaxX = Math.Max(rmaxX, x);
                        rminY = Math.Min(rminY, y); rmaxY = Math.Max(rmaxY, y);
                    }
                    // Only what is near the route; a z14 tile is a couple of kilometres across
                    // and most of what is on it is nowhere near this street.
                    if (rmaxX < minX || rminX > maxX || rmaxY < minY || rminY > maxY) continue;
                    rings.Add((ring, rminX, rminY, rmaxX, rmaxY));
                }
            }
        return rings;
    }

    /// <summary>Walks outwards from the kerb at each sample until it meets something.</summary>
    private static Pavement Measure(
        List<(Vector2[] Ring, float MinX, float MinY, float MaxX, float MaxY)> rings,
        (double X, double Y)[] route, double[] legLengths, double routeLength, double metresPerUnit,
        double kerb)
    {
        var count = Math.Max(1, (int)Math.Ceiling(routeLength / Step));
        var left = new double[count];
        var right = new double[count];
        var unitsPerMetre = 1.0 / metresPerUnit;

        for (var i = 0; i < count; i++)
        {
            var along = i * Step;
            var (x, y, dx, dy) = At(route, legLengths, along);
            // Right of the direction of travel is (dy, -dx), which is the sign convention the
            // chase already uses for an offset.
            left[i] = Probe(rings, x, y, dy, -dx, unitsPerMetre, kerb);
            right[i] = Probe(rings, x, y, -dy, dx, unitsPerMetre, kerb);
        }
        return new Pavement(left, right, routeLength, kerb) { Footprints = rings.Count };
    }

    private static double Probe(
        List<(Vector2[] Ring, float MinX, float MinY, float MaxX, float MaxY)> rings,
        double x, double y, double ux, double uy, double unitsPerMetre, double kerb)
    {
        for (var metres = kerb; metres <= Reach; metres += 0.75)
        {
            var px = (float)(x + ux * metres * unitsPerMetre);
            var py = (float)(y + uy * metres * unitsPerMetre);
            foreach (var (ring, minX, minY, maxX, maxY) in rings)
            {
                if (px < minX || px > maxX || py < minY || py > maxY) continue;
                if (Inside(ring, px, py)) return Math.Max(kerb, metres - Clear);
            }
        }
        return Reach;
    }

    /// <summary>Where a distance along the route is, and which way it is heading there.</summary>
    private static (double X, double Y, double Dx, double Dy) At(
        (double X, double Y)[] route, double[] legLengths, double along)
    {
        var leg = 0;
        while (leg < legLengths.Length - 1 && along > legLengths[leg])
        {
            along -= legLengths[leg];
            leg++;
        }
        var a = route[leg];
        var b = route[(leg + 1) % route.Length];
        var t = legLengths[leg] > 0 ? Math.Clamp(along / legLengths[leg], 0, 1) : 0;
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length > 0) { dx /= length; dy /= length; }
        return (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, dx, dy);
    }

    /// <summary>The crossing-number test: a ray east from the point, counting edges crossed.</summary>
    private static bool Inside(Vector2[] ring, float px, float py)
    {
        var inside = false;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            var a = ring[i];
            var b = ring[j];
            if (a.Y > py != b.Y > py
                && px < (b.X - a.X) * (py - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }
}
