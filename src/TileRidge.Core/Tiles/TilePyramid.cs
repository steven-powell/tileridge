using BruTile;
using Mapsui;
using TileRidge.Camera;

namespace TileRidge.Tiles;

/// <summary>A tile chosen for this frame, with the information needed to draw and prioritise it.</summary>
public readonly record struct SelectedTile(TileKey Key, Extent Extent, double ScreenDistance, double GroundResolution);

/// <summary>
/// Chooses which tiles to draw for a camera by descending the tile quadtree and stopping where a
/// tile is already detailed enough for the screen area it covers.
///
/// Uniform resolution over the whole footprint is not viable on a tilted view: the visible trapezoid
/// at 45 degrees needs hundreds of tiles at the near resolution, which both explodes bandwidth and
/// trips Mapsui's own tile cap. Mixing levels within one frame is what keeps the count bounded.
/// </summary>
public static class TilePyramid
{
    public static IReadOnlyList<SelectedTile> Select(MapCamera camera, ITileSchema schema, TileSelectionOptions options)
    {
        if (!camera.HasSize) return [];

        if (schema.Resolutions.Count == 0) return [];
        // Min and max level without sorting the whole key set into a new array every frame.
        int lowestLevel = int.MaxValue, highestLevel = int.MinValue;
        foreach (var level in schema.Resolutions.Keys)
        {
            if (level < lowestLevel) lowestLevel = level;
            if (level > highestLevel) highestLevel = level;
        }

        var projector = new GroundProjector(camera);
        var maxGround = camera.DefaultMaxGroundDistance(options.MaxGroundDistanceFactor);
        // On a globe the quad cut from the frustum by the ground plane stops well short of the
        // limb, so the cap the camera can actually see is hulled in beside it.
        var footprint = new ConvexFootprint(options.GlobeBlend > 0
            ? [.. camera.GetGroundPolygon(maxGround), .. camera.GetGlobeCapPolygon()]
            : camera.GetGroundPolygon(maxGround));
        var schemaExtent = schema.Extent;

        int minLevel = Math.Max(options.MinLevel, lowestLevel);
        int maxLevel = Math.Min(options.MaxLevel ?? highestLevel, highestLevel);
        int budget = options.EffectiveMaxTiles(camera);

        // Candidate tiles, refined worst-first. Refining the tile with the largest shortfall in
        // detail spends the budget where the viewer is looking, instead of stopping the whole
        // frontier at one level and leaving the foreground as blurry as the horizon.
        var working = new Dictionary<TileKey, SelectedTile>();
        var queue = new PriorityQueue<TileKey, double>();

        void Consider(TileKey key)
        {
            if (!TryGetExtent(schema, key, out var extent)) return;
            if (!Intersects(extent, schemaExtent)) return;
            // Nothing outside the camera's bounds is selected, so nothing outside it is ever
            // requested either: every fetch in this renderer starts from a selected tile. The
            // camera clamp alone would still draw a band of the next city past the edge at a
            // tilt, because the tilted footprint reaches well beyond the face-on view.
            if (camera.Bounds is { } limit
                && !limit.Intersects(extent.MinX, extent.MinY, extent.MaxX, extent.MaxY)) return;
            // Past this point the tile is placed, not merely identified. On the globe a view may
            // straddle the antimeridian - the cap reaches right round it - and the pyramid's
            // copy of New Zealand is twenty thousand kilometres from a camera over Fiji, so the
            // footprint rejects it and half the planet is sliced off down a straight edge.
            // Moving the extent a whole world sideways puts it where the camera is looking.
            // Everything downstream reads the placed extent: the footprint test, the screen
            // measurement, and the rectangle the tile is finally drawn in. The key does not
            // move, so the same texture serves either copy, and no view can span a whole world,
            // so at most one copy of a tile is ever wanted.
            if (options.GlobeBlend > 0) extent = NearestCopy(extent, camera.CenterX);

            if (!footprint.IntersectsRect(extent.MinX, extent.MinY, extent.MaxX, extent.MaxY)) return;

            var (requiredRes, screenDist, anyVisible) = Measure(projector, camera.Width, camera.Height, camera.Resolution, extent);
            if (!anyVisible) return;

            double tileRes = schema.Resolutions[key.Level].UnitsPerPixel;
            working[key] = new SelectedTile(key, extent, screenDist, tileRes);

            if (key.Level >= maxLevel) return;
            // Shortfall: how much coarser this tile is than the screen needs here. Above 1 it is blurry.
            double deficit = tileRes / Math.Max(requiredRes / Math.Max(options.QualityBias, 1e-6), 1e-9);
            if (deficit > 1.0)
                queue.Enqueue(key, -deficit);           // PriorityQueue pops the smallest, so negate
        }

        foreach (var key in RootTiles(schema, minLevel))
            Consider(key);

        while (queue.Count > 0 && working.Count < budget)
        {
            var parent = queue.Dequeue();
            if (!working.ContainsKey(parent)) continue;  // already refined away

            int childLevel = parent.Level + 1;
            if (childLevel > maxLevel || !schema.Resolutions.ContainsKey(childLevel)) continue;

            Span<TileKey> children =
            [
                new(childLevel, parent.Col * 2,     parent.Row * 2),
                new(childLevel, parent.Col * 2 + 1, parent.Row * 2),
                new(childLevel, parent.Col * 2,     parent.Row * 2 + 1),
                new(childLevel, parent.Col * 2 + 1, parent.Row * 2 + 1),
            ];

            // Only count children that survive culling, so the budget is not spent on tiles
            // that lie outside the footprint.
            int visibleChildren = 0;
            foreach (var child in children)
            {
                if (!TryGetExtent(schema, child, out var cExt)) continue;
                if (!Intersects(cExt, schemaExtent)) continue;
                if (!footprint.IntersectsRect(cExt.MinX, cExt.MinY, cExt.MaxX, cExt.MaxY)) continue;
                visibleChildren++;
            }
            if (visibleChildren == 0) continue;

            // Replacing the parent with its children is a net gain of (visibleChildren - 1).
            if (working.Count + visibleChildren - 1 > budget) continue;

            working.Remove(parent);
            foreach (var child in children) Consider(child);
        }

        var accepted = working.Values.ToList();
        // Nearest first: the loader should fill in what the eye is actually on.
        accepted.Sort((a, b) => a.ScreenDistance.CompareTo(b.ScreenDistance));
        return accepted;
    }

    private static IEnumerable<TileKey> RootTiles(ITileSchema schema, int level)
    {
        long w = schema.GetMatrixWidth(level), h = schema.GetMatrixHeight(level);
        int fc = schema.GetMatrixFirstCol(level), fr = schema.GetMatrixFirstRow(level);
        // Guard against a pathologically coarse start: cap the root grid we enumerate.
        const int maxRoot = 64;
        for (long c = fc; c < fc + Math.Min(w, maxRoot); c++)
            for (long r = fr; r < fr + Math.Min(h, maxRoot); r++)
                yield return new TileKey(level, (int)c, (int)r);
    }

    /// <summary>Tile extent via BruTile's own transform, so the schema's Y-axis convention is honoured.</summary>
    public static bool TryGetExtent(ITileSchema schema, TileKey key, out Extent extent)
    {
        extent = default;
        if (!schema.Resolutions.ContainsKey(key.Level)) return false;
        long mw = schema.GetMatrixWidth(key.Level), mh = schema.GetMatrixHeight(key.Level);
        int fc = schema.GetMatrixFirstCol(key.Level), fr = schema.GetMatrixFirstRow(key.Level);
        if (key.Col < fc || key.Row < fr || key.Col >= fc + mw || key.Row >= fr + mh) return false;
        try { extent = TileTransform.TileToWorld(new TileRange(key.Col, key.Row), key.Level, schema); }
        catch { return false; }
        return true;
    }

    /// <summary>
    /// The copy of a tile's extent nearest a longitude, a whole world either way.
    ///
    /// Web Mercator is periodic in x with a period of the equator's length, and the sphere is
    /// periodic in longitude, so a tile at 179 degrees east and the same tile shifted a world
    /// west are the same piece of ground seen from either side of the seam. The pyramid stores
    /// only one of them.
    /// </summary>
    private static Extent NearestCopy(Extent e, double centreX)
    {
        const double world = 2 * Math.PI * 6378137.0;
        var shift = Math.Round((centreX - (e.MinX + e.MaxX) * 0.5) / world) * world;
        return shift == 0 ? e : new Extent(e.MinX + shift, e.MinY, e.MaxX + shift, e.MaxY);
    }

    private static bool Intersects(Extent a, Extent b)
        => a.MinX < b.MaxX && a.MaxX > b.MinX && a.MinY < b.MaxY && a.MaxY > b.MinY;

    /// <summary>Finest resolution the tile needs anywhere on its surface, plus how near it is on screen.</summary>
    private static (double requiredRes, double screenDistance, bool anyVisible) Measure(
        in GroundProjector projector, double camWidth, double camHeight, double camResolution, Extent e)
    {
        Span<(double x, double y)> pts = stackalloc (double, double)[5];
        pts[0] = (e.MinX, e.MinY); pts[1] = (e.MaxX, e.MinY);
        pts[2] = (e.MaxX, e.MaxY); pts[3] = (e.MinX, e.MaxY);
        pts[4] = (e.CenterX, e.CenterY);

        double required = double.PositiveInfinity;
        double nearest = double.PositiveInfinity;
        bool anyVisible = false;
        double scx = camWidth * 0.5, scy = camHeight;     // the bottom-centre is nearest on a tilted view

        // One projection per point serves both answers; this used to project each point twice.
        double nearestSq = double.PositiveInfinity;
        foreach (var (x, y) in pts)
        {
            var r = projector.ResolutionAt(x, y, out var s);
            if (!double.IsInfinity(r))
            {
                anyVisible = true;
                required = Math.Min(required, r);         // the sharpest corner sets the requirement
            }
            if (s.Visible)
            {
                anyVisible = true;
                // Kept squared around the loop: the nearest point by squared distance is the
                // nearest point, and that is one square root instead of five.
                var dsq = (s.X - scx) * (s.X - scx) + (s.Y - scy) * (s.Y - scy);
                if (dsq < nearestSq) nearestSq = dsq;
            }
        }
        if (!double.IsInfinity(nearestSq)) nearest = Math.Sqrt(nearestSq);

        if (double.IsInfinity(required)) required = camResolution;
        if (double.IsInfinity(nearest)) nearest = double.MaxValue / 4;
        return (required, nearest, anyVisible);
    }
}
