using System.Numerics;
using TileRidge.Tiles;

namespace TileRidge.Scene;

/// <summary>What a whole building looks like, for a footprint that is one part of it.</summary>
/// <param name="SetbackTiers">How many of its parts with a real floorplate start above the ground.</param>
/// <param name="FloorplateMetres">How high its tallest part with a real floorplate reaches.</param>
/// <param name="AllGlass">Whether the building as a whole was judged a modern glass tower.</param>
public readonly record struct SiteShape(int SetbackTiers, double FloorplateMetres, bool AllGlass)
{
    /// <summary>The answer for a footprint nothing grouped: judge it on its own.</summary>
    public static readonly SiteShape Ungrouped = new(0, 0, false);
}

/// <summary>
/// Which published parts belong to the same building, and how that building is put together.
///
/// A vector tile gives a tall building as a pile of parts with no key saying they are one thing.
/// The schema does mark the whole outline <c>hide_3d</c>, though — it exists precisely so a
/// renderer does not draw the box as well as the parts — and that outline is the grouping key.
///
/// What the grouping is for is one number: how many of a building's parts start above the ground.
/// A tower built as a stack of shrinking tiers has many; a tower built as slabs rising from the
/// pavement has none. That is the difference between a setback skyscraper and a plain shaft, and
/// it is the only part of "is this building modern" that the geometry actually answers. Measured
/// on the tiles this reads: the Empire State Building has six such parts, the Bank of America
/// Tower none, 30 Hudson Yards one.
///
/// The verdict is then the whole building's, not each part's. Judging part by part gave a tower
/// that was glass up one facet and stone up the next, because a tower is published as a dozen
/// slabs and fins of differing shapes.
/// </summary>
public sealed class BuildingSites
{
    private readonly Vector2[][] _rings;
    private readonly float[] _minX, _minY, _maxX, _maxY;
    private readonly SiteShape[] _shapes;

    /// <summary>Nothing grouped: every building stands alone. Used where a tile has no outlines.</summary>
    public static readonly BuildingSites None = new([], [], 1);

    /// <summary>
    /// Groups <paramref name="buildings"/> under <paramref name="sites"/>, both in the same
    /// tile-local coordinates, and works out what each whole building is.
    /// </summary>
    /// <param name="metresPerUnit">
    /// Ground metres to one tile coordinate unit, at this tile's latitude. The rules are written
    /// in metres — "a floorplate of six hundred square metres" means nothing in tile units, which
    /// change size with the zoom level and with how far north the tile is.
    /// </param>
    public BuildingSites(
        IReadOnlyList<TileSite> sites, IReadOnlyList<TileBuilding> buildings, double metresPerUnit)
    {
        _rings = new Vector2[sites.Count][];
        _minX = new float[sites.Count];
        _minY = new float[sites.Count];
        _maxX = new float[sites.Count];
        _maxY = new float[sites.Count];
        _shapes = new SiteShape[sites.Count];

        for (int i = 0; i < sites.Count; i++)
        {
            var ring = sites[i].Ring;
            _rings[i] = ring;
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            foreach (var p in ring)
            {
                if (p.X < x0) x0 = p.X;
                if (p.Y < y0) y0 = p.Y;
                if (p.X > x1) x1 = p.X;
                if (p.Y > y1) y1 = p.Y;
            }
            _minX[i] = x0; _minY[i] = y0; _maxX[i] = x1; _maxY[i] = y1;
        }

        // One pass over the buildings, because a second lookup per building is the expensive part.
        var tiers = new int[sites.Count];
        var floorplate = new double[sites.Count];
        var glass = new bool[sites.Count];
        for (int b = 0; b < buildings.Count; b++)
        {
            var site = IndexAt(Centroid(buildings[b].Ring));
            if (site < 0) continue;
            var shape = Measure(buildings[b], metresPerUnit);
            if (shape.FootprintSquareMetres < FacadeVariants.TierSquareMetres) continue;
            if (buildings[b].MinHeightMetres > 0.01f) tiers[site]++;
            if (shape.FootprintSquareMetres >= FacadeVariants.GlassSquareMetres)
            {
                if (shape.HeightMetres > floorplate[site]) floorplate[site] = shape.HeightMetres;
                // The verdict for the whole building comes from its shafts. One part of it
                // having the shape of a glass tower is enough: the rest are its other faces.
                if (FacadeVariants.IsGlassShape(shape)) glass[site] = true;
            }
        }
        for (int i = 0; i < sites.Count; i++)
            _shapes[i] = new SiteShape(
                tiers[i], floorplate[i],
                glass[i] && tiers[i] < FacadeVariants.SetbackTiers);
    }

    /// <summary>
    /// What the whole building around this footprint is, or
    /// <see cref="SiteShape.Ungrouped"/> where the tile published no outline around it.
    /// The footprint's own ring, in tile-local coordinates.
    /// </summary>
    public SiteShape SiteOf(Vector2[] ring)
    {
        var site = IndexAt(Centroid(ring));
        return site < 0 ? SiteShape.Ungrouped : _shapes[site];
    }

    /// <summary>One footprint's measurements in metres, from its tile-local ring.</summary>
    public static BuildingShape Measure(in TileBuilding building, double metresPerUnit)
    {
        double area = 0, perimeter = 0;
        var ring = building.Ring;
        for (int i = 0; i < ring.Length; i++)
        {
            var a = ring[i];
            var b = ring[(i + 1) % ring.Length];
            area += (double)a.X * b.Y - (double)b.X * a.Y;
            perimeter += Math.Sqrt((double)(b.X - a.X) * (b.X - a.X) + (double)(b.Y - a.Y) * (b.Y - a.Y));
        }
        return new BuildingShape(
            building.HeightMetres, building.MinHeightMetres,
            Math.Abs(area / 2) * metresPerUnit * metresPerUnit,
            perimeter * metresPerUnit);
    }

    private static Vector2 Centroid(Vector2[] ring)
    {
        if (ring.Length == 0) return Vector2.Zero;
        double x = 0, y = 0;
        foreach (var p in ring) { x += p.X; y += p.Y; }
        return new Vector2((float)(x / ring.Length), (float)(y / ring.Length));
    }

    /// <summary>
    /// The site a point falls in, or -1. The bounding box first: a dense tile holds a couple of
    /// hundred outlines and several thousand parts, and walking every outline's vertices for
    /// every part is the shape of loop that cost this project 14 ms a tile once already.
    /// </summary>
    private int IndexAt(Vector2 p)
    {
        for (int i = 0; i < _rings.Length; i++)
        {
            if (p.X < _minX[i] || p.X > _maxX[i] || p.Y < _minY[i] || p.Y > _maxY[i]) continue;
            if (Contains(_rings[i], p)) return i;
        }
        return -1;
    }

    private static bool Contains(Vector2[] ring, Vector2 p)
    {
        bool inside = false;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            var a = ring[i];
            var b = ring[j];
            if (a.Y > p.Y == b.Y > p.Y) continue;
            var t = (p.Y - a.Y) / (b.Y - a.Y);
            if (p.X < a.X + t * (b.X - a.X)) inside = !inside;
        }
        return inside;
    }
}
