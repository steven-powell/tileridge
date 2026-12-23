using System.Numerics;

namespace TileRidge.Scene;

/// <summary>
/// Decides which buildings get a pitched roof, and how steep.
///
/// Not from a tag. The vector tiles carry no roof information at all, and in OpenStreetMap
/// itself <c>roof:shape</c> is on about 7% of buildings in a well-mapped city centre, a third of
/// that saying "flat". So this is a rule about shape and size: a small, low, simple building is
/// a house or a shed and gets a roof; everything else keeps the flat top it has always had.
///
/// Wrong sometimes, by construction. A low flat-roofed office of the right size will get a roof
/// it does not have. The alternative is a city of flat-topped boxes where the houses are, which
/// is wrong far more often.
/// </summary>
public sealed class RoofRules
{
    /// <summary>Raised when the rule changes, so the tiles it shaped can be rebuilt.</summary>
    internal Action? Changed { get; set; }

    /// <summary>Put pitched roofs on buildings the rule picks out. Off by default.</summary>
    public bool Enabled
    {
        get => _enabled;
        set { if (value == _enabled) return; _enabled = value; Changed?.Invoke(); }
    }
    private bool _enabled;

    /// <summary>
    /// Tallest building to put a roof on, in metres. About four storeys.
    ///
    /// Above this a pitched roof reads as a mistake: an eight-storey block with a gable looks
    /// like a toy, and tall buildings in these tiles are overwhelmingly flat-topped anyway.
    /// </summary>
    public double MaxHeightMetres
    {
        get => _maxHeight;
        set { if (Math.Abs(value - _maxHeight) < 1e-9) return; _maxHeight = value; Changed?.Invoke(); }
    }
    private double _maxHeight = 14;

    /// <summary>
    /// Largest footprint to put a roof on, in square metres.
    ///
    /// A warehouse is low and simple too, and a 4,000 square metre gable is a circus tent.
    /// </summary>
    public double MaxFootprintSquareMetres
    {
        get => _maxFootprint;
        set { if (Math.Abs(value - _maxFootprint) < 1e-9) return; _maxFootprint = value; Changed?.Invoke(); }
    }
    private double _maxFootprint = 600;

    /// <summary>Pitch of the roof, in degrees from horizontal.</summary>
    public double PitchDegrees
    {
        get => _pitch;
        set { if (Math.Abs(value - _pitch) < 1e-9) return; _pitch = value; Changed?.Invoke(); }
    }
    private double _pitch = 32;

    /// <summary>
    /// Deepest a roof may be, in metres, however wide the building.
    ///
    /// Without it a square footprint gets a pyramid as tall as it is wide: the inset runs to the
    /// middle, and at 32 degrees a 20 metre house would carry a 6 metre roof.
    /// </summary>
    public double MaxRoofHeightMetres
    {
        get => _maxRoofHeight;
        set { if (Math.Abs(value - _maxRoofHeight) < 1e-9) return; _maxRoofHeight = value; Changed?.Invoke(); }
    }
    private double _maxRoofHeight = 4;

    /// <summary>
    /// How a building should be built: flat as before, or with a roof of this depth and inset.
    ///
    /// Returns null where the rule says no, which is most buildings.
    /// </summary>
    public (float RoofHeightMetres, float InsetMetres)? For(
        IReadOnlyList<Vector2> ringInMetres, double heightMetres, double minHeightMetres)
    {
        if (!Enabled) return null;
        // A part that starts above the ground is a tower on a podium or a bay on a wall, not a
        // building with a roof.
        if (minHeightMetres > 0.01) return null;
        if (heightMetres <= 0 || heightMetres > MaxHeightMetres) return null;
        if (ringInMetres.Count < 3) return null;

        var area = Math.Abs(MeshBuilder.SignedArea(ringInMetres));
        if (area <= 1 || area > MaxFootprintSquareMetres) return null;

        // Only a simple outline. The inset that makes the roof is a straight offset, which
        // behaves on a convex ring and folds through itself on a spiky one.
        if (!IsSimpleEnough(ringInMetres)) return null;

        // Half the narrow way across, which is what decides how far the inset can run. Taken
        // from the footprint's own extent along its two principal directions rather than from a
        // bounding box in map axes: a house at forty-five degrees to north is still a house.
        var halfWidth = HalfNarrowWidth(ringInMetres);
        if (halfWidth < 1.5f) return null;              // too thin to carry a roof

        // Nine tenths of the way to the middle, not all of it. Taken to exactly half the width
        // the inset ring collapses onto its own centreline, has no area, and the offset refuses
        // it — so the building silently fell back to a flat top. Measured: at the full half
        // width a Toronto suburb produced 9,114 extra vertices where a roof on every one of the
        // 1,738 it claimed would be nearer 28,000.
        var inset = (float)Math.Min(halfWidth * 0.9, MaxRoofHeightMetres / Math.Tan(PitchDegrees * Math.PI / 180));
        var roofHeight = (float)(inset * Math.Tan(PitchDegrees * Math.PI / 180));
        if (roofHeight < 0.5f) return null;
        // The roof comes out of the building's height, so it cannot eat the walls.
        roofHeight = (float)Math.Min(roofHeight, heightMetres * 0.45);
        if (roofHeight < 0.5f) return null;
        return (roofHeight, inset);
    }

    /// <summary>At most one reflex corner, and no spikes: enough for the offset to behave.</summary>
    private static bool IsSimpleEnough(IReadOnlyList<Vector2> ring)
    {
        if (ring.Count > 16) return false;              // a curved or detailed outline
        int reflex = 0;
        var ccw = MeshBuilder.SignedArea(ring) > 0;
        for (int i = 0; i < ring.Count; i++)
        {
            var a = ring[(i - 1 + ring.Count) % ring.Count];
            var b = ring[i];
            var c = ring[(i + 1) % ring.Count];
            var cross = (b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X);
            if (ccw ? cross < 0 : cross > 0) reflex++;
            if (reflex > 1) return false;
        }
        return true;
    }

    /// <summary>
    /// Half the footprint's narrowest extent, measured across the direction its longest edge
    /// runs. A rectangle's longest edge is along its length, so this is half its width.
    /// </summary>
    private static float HalfNarrowWidth(IReadOnlyList<Vector2> ring)
    {
        var longest = Vector2.Zero;
        var best = 0f;
        for (int i = 0; i < ring.Count; i++)
        {
            var e = ring[(i + 1) % ring.Count] - ring[i];
            var len = e.LengthSquared();
            if (len > best) { best = len; longest = e; }
        }
        if (best < 1e-6f) return 0;
        longest = Vector2.Normalize(longest);
        var across = new Vector2(-longest.Y, longest.X);

        float min = float.MaxValue, max = float.MinValue;
        foreach (var p in ring)
        {
            var d = Vector2.Dot(p, across);
            if (d < min) min = d;
            if (d > max) max = d;
        }
        return (max - min) / 2;
    }
}
