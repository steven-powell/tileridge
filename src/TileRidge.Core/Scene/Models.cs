using System.Numerics;

namespace TileRidge.Scene;

/// <summary>
/// The low-poly models, built in code so there are no asset files to ship, licence or decode.
///
/// Everything is in metres, facing north (+y), with its origin on the ground at its centre, so
/// an instance's yaw rotates it about its own middle and its position is where it stands.
/// </summary>
public static class Models
{
    /// <summary>A car: body, cabin and four wheels. About 4.4 m long, as a hatchback is.</summary>
    public static MeshBuilder Car()
    {
        var m = new MeshBuilder();
        const float length = 4.4f, width = 1.8f;

        m.AddBox(new Vector3(0, 0, 0.35f), width, length, 0.55f);                   // body
        m.AddBox(new Vector3(0, -0.15f, 0.90f), width * 0.86f, length * 0.46f, 0.50f); // cabin

        const float wheelR = 0.33f, wheelW = 0.22f;
        foreach (var (x, y) in new[] { (-1f, 1f), (1f, 1f), (-1f, -1f), (1f, -1f) })
            m.AddBox(new Vector3(x * (width * 0.5f - wheelW * 0.4f), y * length * 0.31f, 0f),
                     wheelW, wheelR * 2, wheelR * 1.6f);
        return m;
    }

    /// <summary>A person: legs, torso and head. Roughly 1.75 m tall.</summary>
    public static MeshBuilder Person()
    {
        var m = new MeshBuilder();
        m.AddBox(new Vector3(0, 0, 0f), 0.34f, 0.24f, 0.85f);        // legs
        m.AddBox(new Vector3(0, 0, 0.85f), 0.46f, 0.28f, 0.60f);     // torso
        m.AddBox(new Vector3(0, 0, 1.45f), 0.22f, 0.22f, 0.24f);     // head
        return m;
    }

    /// <summary>
    /// A map pin, one unit tall, standing on the point it marks.
    ///
    /// Built as a surface of revolution so it looks the same from every bearing and needs no
    /// billboard shader — it goes through the same instanced pipeline as the cars and buildings,
    /// on all four hosts, with no new GL plumbing at all.
    ///
    /// Unlike the vehicles it is sized in pixels rather than metres: the engine recomputes each
    /// instance's scale from how many map units cover a pixel where that pin stands, so a pin
    /// stays the same size on screen at every zoom.
    /// </summary>
    public static MeshBuilder Pin()
    {
        var m = new MeshBuilder();
        m.AddRevolution(
        [
            (0.00f, 0.00f),     // the tip, on the marked point
            (0.10f, 0.26f),
            (0.21f, 0.52f),
            (0.26f, 0.70f),     // the widest part of the head
            (0.24f, 0.84f),
            (0.15f, 0.95f),
            (0.00f, 1.00f),     // closed over at the top
        ], segments: 12);
        return m;
    }

    /// <summary>
    /// A tree trunk, for every species but the palm.
    ///
    /// Unit height, like every part of a tree here: the whole tree is modelled between z 0 and 1
    /// and the instance's scale is the tree's height in map units, so trunk and canopy grow
    /// together and one mesh serves a five-metre birch and a forty-metre fir. Six sides, because
    /// a trunk is two pixels wide at the zoom a city is read at and nobody has ever counted them.
    ///
    /// It stops at 0.30, which every canopy but the palm's starts at or below, so no trunk pokes
    /// out of the leaves.
    /// </summary>
    public static MeshBuilder TreeTrunk()
    {
        var m = new MeshBuilder();
        m.AddRevolution([(0.034f, 0.00f), (0.030f, 0.14f), (0.024f, 0.30f)], segments: 6);
        return m;
    }

    /// <summary>A palm's trunk: bare most of the way up, leaning on nothing, slightly tapered.</summary>
    public static MeshBuilder PalmTrunk()
    {
        var m = new MeshBuilder();
        m.AddRevolution([(0.040f, 0.00f), (0.034f, 0.35f), (0.028f, 0.68f)], segments: 6);
        return m;
    }

    /// <summary>
    /// A needleleaved canopy: three stacked cones, the lowest widest, as a spruce or fir reads
    /// from above and from the side alike.
    /// </summary>
    public static MeshBuilder ConiferCanopy()
    {
        var m = new MeshBuilder();
        m.AddRevolution(
        [
            (0.000f, 0.14f),
            (0.300f, 0.34f),     // the lowest and widest skirt
            (0.120f, 0.38f),
            (0.235f, 0.58f),
            (0.090f, 0.62f),
            (0.165f, 0.80f),
            (0.000f, 1.00f),     // the leader
        ], segments: 7);
        return m;
    }

    /// <summary>A broadleaved canopy: the rounded crown of an oak, maple or plane.</summary>
    public static MeshBuilder BroadleafCanopy()
    {
        var m = new MeshBuilder();
        m.AddRevolution(
        [
            (0.000f, 0.28f),
            (0.200f, 0.38f),
            (0.330f, 0.54f),
            (0.345f, 0.70f),
            (0.270f, 0.84f),
            (0.140f, 0.94f),
            (0.000f, 1.00f),
        ], segments: 8);
        return m;
    }

    /// <summary>
    /// A narrow upright canopy: poplar, lombardy, birch. Reads as a different tree from the
    /// broadleaf at any distance, because the silhouette differs rather than the colour.
    /// </summary>
    public static MeshBuilder ColumnarCanopy()
    {
        var m = new MeshBuilder();
        m.AddRevolution(
        [
            (0.000f, 0.20f),
            (0.105f, 0.30f),
            (0.150f, 0.52f),
            (0.140f, 0.74f),
            (0.090f, 0.90f),
            (0.000f, 1.00f),
        ], segments: 7);
        return m;
    }

    /// <summary>
    /// A palm's crown: seven fronds radiating from the top of the trunk and drooping.
    ///
    /// Not a surface of revolution, because the gaps between the fronds are the whole of what
    /// makes a palm look like a palm from below and from the side.
    /// </summary>
    public static MeshBuilder PalmCanopy()
    {
        var m = new MeshBuilder();
        const int fronds = 7;
        const float hub = 0.68f;
        for (var i = 0; i < fronds; i++)
        {
            var a = i / (float)fronds * MathF.PI * 2f;
            var c = MathF.Cos(a);
            var sn = MathF.Sin(a);
            // Across the frond, so each one has width without being a flat sheet seen edge on.
            var ac = MathF.Cos(a + MathF.PI / 2f) * 0.035f;
            var asn = MathF.Sin(a + MathF.PI / 2f) * 0.035f;

            var root = new Vector3(c * 0.02f, sn * 0.02f, hub);
            var mid = new Vector3(c * 0.22f, sn * 0.22f, hub + 0.32f);
            var tip = new Vector3(c * 0.42f, sn * 0.42f, hub + 0.14f);

            m.AddQuad(root + new Vector3(ac, asn, 0), mid + new Vector3(ac * 1.6f, asn * 1.6f, 0),
                      mid - new Vector3(ac * 1.6f, asn * 1.6f, 0), root - new Vector3(ac, asn, 0));
            m.AddTriangle(mid + new Vector3(ac * 1.6f, asn * 1.6f, 0), tip,
                          mid - new Vector3(ac * 1.6f, asn * 1.6f, 0));
        }
        // A stub of crown shaft, so the fronds do not appear to grow out of nothing.
        m.AddRevolution([(0.055f, hub - 0.06f), (0.030f, hub + 0.05f)], segments: 6);
        return m;
    }

    /// <summary>
    /// A bush: a low wide dome with no trunk at all, for scrub, shrubbery and heath.
    ///
    /// Scrub is tagged like woodland and is nothing like it. Planting conifers on it put a forest
    /// on every patch of rough ground in the Netherlands.
    /// </summary>
    public static MeshBuilder BushCanopy()
    {
        var m = new MeshBuilder();
        m.AddRevolution(
        [
            (0.220f, 0.00f),
            (0.340f, 0.26f),
            (0.360f, 0.56f),
            (0.260f, 0.82f),
            (0.000f, 1.00f),
        ], segments: 7);
        return m;
    }

    /// <summary>Bark: one colour for every trunk, because a trunk is never more than a few pixels.</summary>
    public static readonly (float R, float G, float B) BarkColour = (0.34f, 0.26f, 0.19f);

    /// <summary>Default pin colour: a strong red that reads over imagery, streets and relief alike.</summary>
    public static readonly (float R, float G, float B) MarkerColour = (0.86f, 0.22f, 0.20f);

    /// <summary>Paint colours, picked to read against aerial imagery and a street basemap.</summary>
    public static readonly (float R, float G, float B)[] CarColours =
    [
        (0.84f, 0.86f, 0.88f),   // silver
        (0.15f, 0.17f, 0.20f),   // graphite
        (0.72f, 0.19f, 0.17f),   // red
        (0.17f, 0.35f, 0.62f),   // blue
        (0.93f, 0.93f, 0.90f),   // white
        (0.25f, 0.46f, 0.31f),   // green
    ];

    public static readonly (float R, float G, float B)[] ClothingColours =
    [
        (0.20f, 0.24f, 0.33f), (0.56f, 0.22f, 0.24f), (0.26f, 0.37f, 0.28f),
        (0.74f, 0.69f, 0.56f), (0.33f, 0.33f, 0.36f), (0.45f, 0.30f, 0.52f),
    ];

    /// <summary>Building walls. Deliberately plain: the basemap under them carries the detail.</summary>
    public static readonly (float R, float G, float B) BuildingColour = (0.87f, 0.84f, 0.78f);
}
