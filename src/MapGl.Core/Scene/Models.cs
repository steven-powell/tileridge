using System.Numerics;

namespace MapGl.Scene;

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
    public static readonly (float R, float G, float B) BuildingColour = (0.78f, 0.76f, 0.73f);
}
