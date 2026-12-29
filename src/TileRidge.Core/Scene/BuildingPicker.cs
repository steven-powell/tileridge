using Mapsui;
using TileRidge.Camera;
using Ray = TileRidge.Camera.CameraGeometry.Ray;

namespace TileRidge.Scene;

/// <summary>
/// A building under a screen position, and where on it the pointer landed.
///
/// <para><see cref="RoofMetres"/> is what a caller putting something on the roof wants - a camera
/// on a mast, a marker on a landing pad - and is measured from sea level, as every other height
/// this library reports in metres is.</para>
/// </summary>
public readonly record struct MapBuildingHit(
    /// <summary>Where the ray met the building, in world Mercator.</summary>
    MPoint Point,
    /// <summary>The height of that point in render units, as the terrain picker reports its own.</summary>
    double HeightUnits,
    /// <summary>The top of the building above sea level, in metres.</summary>
    double RoofMetres,
    /// <summary>The underside, in metres. Above the ground only for a part that starts in the air.</summary>
    double BaseMetres,
    /// <summary>The ground the building stands on, in metres - the figure the mesh was baked with.</summary>
    double GroundMetres,
    /// <summary>The centre of its footprint's bounding box, in world Mercator.</summary>
    MPoint Centre,
    /// <summary>Ground area in square metres.</summary>
    double FloorplateMetres,
    /// <summary>True when the ray met the roof rather than a wall.</summary>
    bool OnRoof);

/// <summary>
/// Intersects a screen ray with the buildings, rather than asking which footprint the ground point
/// under the pointer falls in.
///
/// <para>The difference is the whole point. A click halfway up a tower's wall has a ground point
/// somewhere behind the tower - often in the next street - so a footprint test answers with
/// whatever building stands there, or with nothing. At any tilt that is wrong for most of the
/// pixels a tall building covers.</para>
///
/// <para>A building is treated as a flat-topped prism even where the mesh gave it a pitched roof.
/// The ridge is at most a few metres above the eaves and picking a roof slope exactly would cost a
/// second copy of the roof rule; <see cref="MapBuildingHit.RoofMetres"/> is the eaves height, which
/// is the figure anything placed on the roof should stand at anyway.</para>
/// </summary>
public static class BuildingPicker
{
    /// <summary>
    /// The nearest building the ray meets within <paramref name="maxT"/>, or null.
    ///
    /// <paramref name="maxT"/> is normally the distance along the ray at which the terrain was
    /// struck, so ground in front of a building hides it.
    ///
    /// <paramref name="groundUnitsPerMetre"/> must be the scene's own, which the engine takes
    /// from the <em>camera's</em> latitude and not from each tile's: the mesh's ground channel is
    /// in metres and one uniform scales every tile's. The building's own height is in map units
    /// baked at the tile's latitude, so the two factors here are deliberately different.
    /// </summary>
    public static MapBuildingHit? At(
        IReadOnlyList<BuildingPickTile> tiles, Ray ray, double maxT, double groundUnitsPerMetre)
    {
        ArgumentNullException.ThrowIfNull(tiles);
        if (tiles.Count == 0 || maxT <= 0) return null;

        MapBuildingHit? best = null;
        var bestT = maxT;

        foreach (var tile in tiles)
        {
            if (!SegmentMeetsBox(ray, bestT, tile.Extent.MinX, tile.Extent.MinY,
                                 tile.Extent.MaxX, tile.Extent.MaxY)) continue;

            var ox = tile.Extent.MinX;
            var oy = tile.Extent.MinY;
            var upm = tile.UnitsPerMetre;

            foreach (var prism in tile.Prisms)
            {
                // World-space box first: a dense tile holds four thousand buildings and the ray
                // passes within a hair of a handful of them.
                if (!SegmentMeetsBox(ray, bestT, ox + prism.MinX, oy + prism.MinY,
                                     ox + prism.MaxX, oy + prism.MaxY)) continue;

                var groundUnits = prism.GroundMetres * groundUnitsPerMetre;
                var baseZ = groundUnits + prism.MinHeightMetres * upm;
                var topZ = groundUnits + prism.HeightMetres * upm;
                if (topZ <= baseZ) continue;

                if (Hit(tile, prism, ray, bestT, baseZ, topZ) is not { } hit) continue;
                bestT = hit.T;

                var cx = ox + (prism.MinX + prism.MaxX) * 0.5;
                var cy = oy + (prism.MinY + prism.MaxY) * 0.5;
                best = new MapBuildingHit(
                    new MPoint(ray.Origin.X + ray.Direction.X * hit.T,
                               ray.Origin.Y + ray.Direction.Y * hit.T),
                    ray.Origin.Z + ray.Direction.Z * hit.T,
                    prism.GroundMetres + prism.HeightMetres,
                    prism.GroundMetres + prism.MinHeightMetres,
                    prism.GroundMetres,
                    new MPoint(cx, cy),
                    FloorplateMetres(tile, prism, upm),
                    hit.OnRoof);
            }
        }

        return best;
    }

    /// <summary>Nearest meeting of the ray with one prism: its roof, its underside or a wall.</summary>
    private static (double T, bool OnRoof)? Hit(
        BuildingPickTile tile, BuildingPrism prism, Ray ray, double maxT, double baseZ, double topZ)
    {
        double bestT = maxT;
        bool bestRoof = false;
        var found = false;

        // The roof, and the underside for a part that starts in the air. A horizontal plane is
        // met at one t, and the ring test says whether that t is on the building or past it.
        if (Math.Abs(ray.Direction.Z) > 1e-12)
        {
            foreach (var (z, roof) in new[] { (topZ, true), (baseZ, false) })
            {
                var t = (z - ray.Origin.Z) / ray.Direction.Z;
                if (t <= 1e-6 || t >= bestT) continue;
                var x = ray.Origin.X + ray.Direction.X * t;
                var y = ray.Origin.Y + ray.Direction.Y * t;
                if (!InRing(tile, prism, x, y)) continue;
                bestT = t; bestRoof = roof; found = true;
            }
        }

        // The walls. Each is the vertical quad over one edge of the ring, so the ray meets it
        // where it crosses the edge in plan and its height there is between the two caps.
        var xy = tile.RingXY;
        var ox = tile.Extent.MinX;
        var oy = tile.Extent.MinY;
        for (var i = 0; i < prism.RingCount; i++)
        {
            var a = (prism.RingStart + i) * 2;
            var b = (prism.RingStart + (i + 1) % prism.RingCount) * 2;
            var ax = ox + xy[a]; var ay = oy + xy[a + 1];
            var bx = ox + xy[b]; var by = oy + xy[b + 1];

            var ex = bx - ax; var ey = by - ay;
            var denom = ray.Direction.X * ey - ray.Direction.Y * ex;
            if (Math.Abs(denom) < 1e-15) continue;             // parallel to this wall

            var dx = ax - ray.Origin.X; var dy = ay - ray.Origin.Y;
            var t = (dx * ey - dy * ex) / denom;
            if (t <= 1e-6 || t >= bestT) continue;
            // Cramer on [t, s]: the determinant of the system is -denom, and both numerators
            // carry that sign, so neither t nor s takes the minus. Negating s here passed the
            // roof tests untouched and rejected the near wall of every tower.
            var s = (dx * ray.Direction.Y - dy * ray.Direction.X) / denom;
            if (s < 0 || s > 1) continue;                      // crosses the line, not the edge

            var z = ray.Origin.Z + ray.Direction.Z * t;
            if (z < baseZ || z > topZ) continue;               // over the roof or under the floor
            bestT = t; bestRoof = false; found = true;
        }

        return found ? (bestT, bestRoof) : null;
    }

    /// <summary>Crossing count, in the tile's own coordinates so the ring needs no copy.</summary>
    private static bool InRing(BuildingPickTile tile, BuildingPrism prism, double worldX, double worldY)
    {
        var x = worldX - tile.Extent.MinX;
        var y = worldY - tile.Extent.MinY;
        var xy = tile.RingXY;
        var inside = false;
        for (int i = 0, j = prism.RingCount - 1; i < prism.RingCount; j = i++)
        {
            var ix = xy[(prism.RingStart + i) * 2]; var iy = xy[(prism.RingStart + i) * 2 + 1];
            var jx = xy[(prism.RingStart + j) * 2]; var jy = xy[(prism.RingStart + j) * 2 + 1];
            if (iy > y != jy > y && x < (jx - ix) * (y - iy) / (jy - iy) + ix) inside = !inside;
        }
        return inside;
    }

    private static double FloorplateMetres(BuildingPickTile tile, BuildingPrism prism, double unitsPerMetre)
    {
        if (unitsPerMetre <= 0) return 0;
        var xy = tile.RingXY;
        double twice = 0;
        for (int i = 0, j = prism.RingCount - 1; i < prism.RingCount; j = i++)
        {
            var ix = xy[(prism.RingStart + i) * 2]; var iy = xy[(prism.RingStart + i) * 2 + 1];
            var jx = xy[(prism.RingStart + j) * 2]; var jy = xy[(prism.RingStart + j) * 2 + 1];
            twice += (jx + ix) * (jy - iy);
        }
        return Math.Abs(twice) * 0.5 / (unitsPerMetre * unitsPerMetre);
    }

    /// <summary>
    /// Whether the ray's first <paramref name="maxT"/> passes anywhere near a box, in plan.
    ///
    /// A slab test on the segment rather than a test of the segment's own bounding box: a ray
    /// crossing a city diagonally has a bounding box covering the whole city, which rejects
    /// nothing at all.
    /// </summary>
    private static bool SegmentMeetsBox(Ray ray, double maxT, double minX, double minY, double maxX, double maxY)
    {
        double t0 = 0, t1 = maxT;
        if (!Slab(ray.Origin.X, ray.Direction.X, minX, maxX, ref t0, ref t1)) return false;
        if (!Slab(ray.Origin.Y, ray.Direction.Y, minY, maxY, ref t0, ref t1)) return false;
        return t0 <= t1;

        static bool Slab(double origin, double direction, double low, double high, ref double t0, ref double t1)
        {
            if (Math.Abs(direction) < 1e-15) return origin >= low && origin <= high;
            var a = (low - origin) / direction;
            var b = (high - origin) / direction;
            if (a > b) (a, b) = (b, a);
            if (a > t0) t0 = a;
            if (b < t1) t1 = b;
            return t0 <= t1;
        }
    }
}
