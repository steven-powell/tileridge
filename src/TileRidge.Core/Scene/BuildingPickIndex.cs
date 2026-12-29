using BruTile;

namespace TileRidge.Scene;

/// <summary>
/// One building's prism, as the pick index holds it.
///
/// <para>The ring lives in a single array shared by the whole tile, so a tile of four thousand
/// buildings is two allocations rather than four thousand. Coordinates are map units relative to
/// the tile's own south-west corner, which is exactly how the mesh's own vertices are written -
/// the point being that the pick and the picture cannot disagree about where a wall is.</para>
///
/// <para>The ground is kept in metres, not in render units, because the exaggeration slider moves
/// after a tile is baked and the mesh's ground channel is in metres for the same reason.</para>
/// </summary>
public readonly record struct BuildingPrism(
    int RingStart,
    int RingCount,
    float MinX,
    float MinY,
    float MaxX,
    float MaxY,
    float HeightMetres,
    float MinHeightMetres,
    float GroundMetres);

/// <summary>
/// Where one tile's buildings stand, kept so a click can be answered.
///
/// <para>This is not the footprints the rebuild holds. Those are let go the moment the ground
/// under a tile is as fine as the source can give, which in the real application is a few seconds
/// after the tile arrives - a pick reading them would pass every test, because a test has no
/// terrain and so a tile is never final, and return null in the application. So the index is built
/// once at bake time, from the same loop that writes the vertices, and outlives them.</para>
/// </summary>
public sealed class BuildingPickTile
{
    public required Extent Extent { get; init; }

    /// <summary>Ring vertices, x and y interleaved, tile-local map units.</summary>
    public required float[] RingXY { get; init; }

    public required BuildingPrism[] Prisms { get; init; }

    /// <summary>The Mercator stretch at this tile's latitude, as the mesh was built with.</summary>
    public required double UnitsPerMetre { get; init; }

    /// <summary>Roughly what this index costs, for the figure in the documentation.</summary>
    public long ApproximateBytes => RingXY.Length * 4L + Prisms.Length * 36L;
}

/// <summary>
/// Builds a tile's pick index as the mesh is written, one building at a time.
/// </summary>
public sealed class BuildingPickBuilder
{
    private readonly List<float> _ring = [];
    private readonly List<BuildingPrism> _prisms = [];

    public int Count => _prisms.Count;

    /// <param name="ring">Tile-local map units, the same list the mesh builder is given.</param>
    public void Add(IReadOnlyList<System.Numerics.Vector2> ring,
                    float heightMetres, float minHeightMetres, float groundMetres)
    {
        if (ring.Count < 3) return;
        var start = _ring.Count / 2;
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (var p in ring)
        {
            _ring.Add(p.X);
            _ring.Add(p.Y);
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
        _prisms.Add(new BuildingPrism(start, ring.Count, minX, minY, maxX, maxY,
                                      heightMetres, minHeightMetres, groundMetres));
    }

    public BuildingPickTile? Finish(Extent extent, double unitsPerMetre) =>
        _prisms.Count == 0
            ? null
            : new BuildingPickTile
            {
                Extent = extent,
                RingXY = [.. _ring],
                Prisms = [.. _prisms],
                UnitsPerMetre = unitsPerMetre,
            };
}
