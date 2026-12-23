using System.Numerics;
using TileRidge.Tiles;

namespace TileRidge.Scene;

/// <summary>
/// Works out what each building in a tile is for, from what stands on it and the land under it.
///
/// There is no building type in the tiles — a footprint carries a height, a min-height, a colour
/// and a hide flag, and nothing else — so this is the substitute. Both inputs come out of the
/// same tile as the footprints, so it costs a decode and no network.
///
/// Measured on five tiles, with administrative polygons excluded as below: 99% of a Toronto
/// suburb, 89-90% of an industrial district, 36-39% of a dense city centre. Downtown most
/// footprints have no tenant and the only polygon over them says which neighbourhood it is,
/// which is not what the building is for. Those stay <see cref="BuildingStyle.Unknown"/>.
/// </summary>
public static class BuildingClassifier
{
    /// <summary>
    /// POI classes that say something about the building they stand on.
    ///
    /// A whitelist rather than a blacklist, because the commonest classes by a long way are
    /// street furniture: waste baskets, bollards, bicycle parking and bus stops between them
    /// outnumber every tenant in the Munich and Toronto tiles, and a bin by a door does not
    /// make a building a bin shop.
    /// </summary>
    private static readonly Dictionary<string, BuildingStyle> PoiStyles = new(StringComparer.Ordinal)
    {
        ["restaurant"] = BuildingStyle.Retail,
        ["fast_food"] = BuildingStyle.Retail,
        ["cafe"] = BuildingStyle.Retail,
        ["bar"] = BuildingStyle.Retail,
        ["pub"] = BuildingStyle.Retail,
        ["shop"] = BuildingStyle.Retail,
        ["clothing_store"] = BuildingStyle.Retail,
        ["grocery"] = BuildingStyle.Retail,
        ["convenience"] = BuildingStyle.Retail,
        ["supermarket"] = BuildingStyle.Retail,
        ["department_store"] = BuildingStyle.Retail,
        ["lodging"] = BuildingStyle.Retail,
        ["bank"] = BuildingStyle.Commercial,
        ["office"] = BuildingStyle.Commercial,
        ["commercial"] = BuildingStyle.Commercial,
        ["school"] = BuildingStyle.Civic,
        ["college"] = BuildingStyle.Civic,
        ["university"] = BuildingStyle.Civic,
        ["library"] = BuildingStyle.Civic,
        ["hospital"] = BuildingStyle.Civic,
        ["doctors"] = BuildingStyle.Civic,
        ["pharmacy"] = BuildingStyle.Civic,
        ["police"] = BuildingStyle.Civic,
        ["fire_station"] = BuildingStyle.Civic,
        ["town_hall"] = BuildingStyle.Civic,
        ["place_of_worship"] = BuildingStyle.Civic,
        ["theatre"] = BuildingStyle.Civic,
        ["museum"] = BuildingStyle.Civic,
        ["industrial"] = BuildingStyle.Industrial,
        ["car_repair"] = BuildingStyle.Industrial,
        ["fuel"] = BuildingStyle.Industrial,
    };

    /// <summary>
    /// Land-use classes that say what the ground is for.
    ///
    /// Deliberately not "quarter", "neighbourhood" or "suburb". Those are administrative areas
    /// and they blanket a city centre: 1,802 of Toronto's 3,057 buildings sit inside a "quarter"
    /// polygon and 845 of Manhattan's inside a "neighbourhood" one. Colouring by them would
    /// paint most of downtown one shade and look like data.
    /// </summary>
    private static readonly Dictionary<string, BuildingStyle> LandStyles = new(StringComparer.Ordinal)
    {
        ["residential"] = BuildingStyle.Residential,
        ["commercial"] = BuildingStyle.Commercial,
        ["retail"] = BuildingStyle.Retail,
        ["industrial"] = BuildingStyle.Industrial,
        ["quarry"] = BuildingStyle.Industrial,
        ["railway"] = BuildingStyle.Industrial,
        ["school"] = BuildingStyle.Civic,
        ["kindergarten"] = BuildingStyle.Civic,
        ["university"] = BuildingStyle.Civic,
        ["college"] = BuildingStyle.Civic,
        ["hospital"] = BuildingStyle.Civic,
        ["library"] = BuildingStyle.Civic,
        ["cemetery"] = BuildingStyle.Civic,
    };

    /// <summary>
    /// A style for every footprint, in the order they were given.
    ///
    /// A tenant on the footprint wins over the land it stands on: a shop in a residential street
    /// is a shop. Where neither says anything the answer is <see cref="BuildingStyle.Unknown"/>,
    /// which is a real answer and keeps the colour the renderer has always used.
    /// </summary>
    public static BuildingStyle[] Classify(
        IReadOnlyList<TileBuilding> buildings,
        IReadOnlyList<TilePoi> points,
        IReadOnlyList<TileLandUse> areas)
    {
        var styles = new BuildingStyle[buildings.Count];
        if (buildings.Count == 0) return styles;

        // The land polygons that mean something, each with its bounding box worked out once.
        var land = new List<(BuildingStyle Style, Vector2[] Ring, float MinX, float MinY, float MaxX, float MaxY)>();
        foreach (var area in areas)
        {
            if (!LandStyles.TryGetValue(area.Class, out var style)) continue;
            if (area.Ring.Length < 3) continue;
            float aMinX = area.Ring[0].X, aMaxX = aMinX, aMinY = area.Ring[0].Y, aMaxY = aMinY;
            foreach (var p in area.Ring)
            {
                if (p.X < aMinX) aMinX = p.X; if (p.X > aMaxX) aMaxX = p.X;
                if (p.Y < aMinY) aMinY = p.Y; if (p.Y > aMaxY) aMaxY = p.Y;
            }
            land.Add((style, area.Ring, aMinX, aMinY, aMaxX, aMaxY));
        }

        // A grid over the points, because a dense tile holds 7,000 of them against 5,000
        // footprints and testing every pair is 35 million point-in-polygon tests a tile.
        const int Cell = 256;
        var grid = new Dictionary<(int, int), List<int>>();
        for (var i = 0; i < points.Count; i++)
        {
            if (!PoiStyles.ContainsKey(points[i].Class)) continue;
            var key = ((int)points[i].Point.X / Cell, (int)points[i].Point.Y / Cell);
            if (!grid.TryGetValue(key, out var list)) grid[key] = list = [];
            list.Add(i);
        }

        for (var b = 0; b < buildings.Count; b++)
        {
            var ring = buildings[b].Ring;
            if (ring.Length < 3) continue;

            float minX = ring[0].X, maxX = ring[0].X, minY = ring[0].Y, maxY = ring[0].Y;
            foreach (var p in ring)
            {
                if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y; if (p.Y > maxY) maxY = p.Y;
            }

            var found = BuildingStyle.Unknown;
            for (var cx = (int)minX / Cell; cx <= (int)maxX / Cell && found == BuildingStyle.Unknown; cx++)
            for (var cy = (int)minY / Cell; cy <= (int)maxY / Cell && found == BuildingStyle.Unknown; cy++)
            {
                if (!grid.TryGetValue((cx, cy), out var list)) continue;
                foreach (var i in list)
                {
                    if (!Contains(ring, points[i].Point)) continue;
                    found = PoiStyles[points[i].Class];
                    break;
                }
            }

            if (found == BuildingStyle.Unknown && land.Count > 0)
            {
                // The footprint's middle against the land polygons. Its middle rather than all of
                // it: a building on the line between two zones belongs to one of them, and which
                // one matters less than deciding at all.
                var cx = (minX + maxX) / 2;
                var cy = (minY + maxY) / 2;
                var centre = new Vector2(cx, cy);
                foreach (var (style, outline, bMinX, bMinY, bMaxX, bMaxY) in land)
                {
                    // The box first. Without it this is every building against every polygon,
                    // and a land polygon has hundreds of vertices: on a Toronto suburb tile that
                    // was 2,928 footprints by 62 areas and most of the classifier's time.
                    if (cx < bMinX || cx > bMaxX || cy < bMinY || cy > bMaxY) continue;
                    if (!Contains(outline, centre)) continue;
                    found = style;
                    break;
                }
            }
            styles[b] = found;
        }
        return styles;
    }

    /// <summary>Crossing count, which is the cheapest test that is right about concave outlines.</summary>
    private static bool Contains(ReadOnlySpan<Vector2> ring, Vector2 p)
    {
        var inside = false;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
        {
            var a = ring[i];
            var b = ring[j];
            if (a.Y > p.Y == b.Y > p.Y) continue;
            var dy = b.Y - a.Y;
            if (MathF.Abs(dy) < 1e-9f) continue;
            if (p.X < (b.X - a.X) * (p.Y - a.Y) / dy + a.X) inside = !inside;
        }
        return inside;
    }
}
