namespace TileRidge.Scene;

/// <summary>
/// What a building is for, as far as the map can tell.
///
/// Not a tag. The streamed vector tiles carry no building type at all — only a height, a
/// min-height, a colour and a hide flag — so this is read off what stands on the footprint and
/// what land it sits on, both of which are in the same tile. Measured on five tiles, that
/// classifies 99% of a Toronto suburb, 83-90% of an industrial district and 36-39% of a dense
/// city centre, where most footprints have no tenant and the only polygon over them is an
/// administrative one.
///
/// <see cref="Unknown"/> is therefore a real answer rather than a failure, and it keeps the
/// colour the renderer has always used.
/// </summary>
public enum BuildingStyle
{
    /// <summary>Nothing said what this is. Drawn as before.</summary>
    Unknown = 0,
    /// <summary>Housing: a residential landuse polygon, or a dwelling on the footprint.</summary>
    Residential = 1,
    /// <summary>Offices and businesses.</summary>
    Commercial = 2,
    /// <summary>Shops, restaurants, hotels — somewhere that sells to the street.</summary>
    Retail = 3,
    /// <summary>Works, warehouses, depots.</summary>
    Industrial = 4,
    /// <summary>Schools, hospitals, universities, libraries, places of worship.</summary>
    Civic = 5,
}

/// <summary>
/// The colour each <see cref="BuildingStyle"/> is drawn in, and whether to use them at all.
///
/// Held here and sent to the card once a frame rather than written into the mesh, so that
/// changing a colour is a property set rather than every resident tile being rebuilt.
/// </summary>
public sealed class BuildingPalette
{
    /// <summary>How many styles the shaders have room for. Raising it means changing them too.</summary>
    public const int Count = 8;

    /// <summary>Raised when a colour changes, so the engine can ask for a frame.</summary>
    internal Action? Changed { get; set; }

    /// <summary>
    /// Colour buildings by what they are, rather than all the same.
    ///
    /// Off by default: a renderer that recolours a city without being asked is worse than one
    /// that waits to be told.
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set { if (value == _enabled) return; _enabled = value; Changed?.Invoke(); }
    }
    private bool _enabled;

    private readonly ShapeColour[] _colours =
    [
        new(0.78f, 0.76f, 0.73f),   // unknown: the colour buildings have always been
        new(0.56f, 0.72f, 0.50f),   // residential, green
        new(0.42f, 0.58f, 0.78f),   // commercial, blue
        new(0.84f, 0.52f, 0.60f),   // retail, pink
        new(0.86f, 0.76f, 0.36f),   // industrial, yellow
        new(0.70f, 0.62f, 0.82f),   // civic, violet
        new(0.78f, 0.76f, 0.73f),   // spare
        new(0.78f, 0.76f, 0.73f),   // spare
    ];

    /// <summary>Reads or sets the colour for one style.</summary>
    public ShapeColour this[BuildingStyle style]
    {
        get => _colours[Math.Clamp((int)style, 0, Count - 1)];
        set
        {
            var i = Math.Clamp((int)style, 0, Count - 1);
            if (_colours[i] == value) return;
            _colours[i] = value;
            Changed?.Invoke();
        }
    }

    /// <summary>The whole palette as the shaders want it: <see cref="Count"/> lots of r, g, b.</summary>
    public void CopyTo(Span<float> rgb)
    {
        for (var i = 0; i < Count && i * 3 + 2 < rgb.Length; i++)
        {
            rgb[i * 3] = _colours[i].R;
            rgb[i * 3 + 1] = _colours[i].G;
            rgb[i * 3 + 2] = _colours[i].B;
        }
    }
}
