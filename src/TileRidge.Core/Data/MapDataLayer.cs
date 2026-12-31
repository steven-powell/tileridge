using TileRidge.Tiles;

namespace TileRidge.Data;

/// <summary>
/// A field of data drawn over the map: weather, or anything else that has a value everywhere.
///
/// <para>Two kinds, and they are the same kind underneath. <see cref="FromTiles"/> takes a tile
/// server - radar, a choropleth somebody has already rendered, any <see cref="ITileByteSource"/>
/// at all. <see cref="FromGrid"/> takes numbers and a <see cref="ColourRamp"/> and renders them
/// here. Either way what reaches the screen is tiles, so both get the cache, the eviction, the
/// coarse-ancestor borrowing, the drape over terrain and the curve onto the globe for nothing.</para>
///
/// <code>
/// engine.DataLayers.Add(MapDataLayer.FromGrid("Income", grid, ramp));
/// engine.DataLayers.Show("Income");
/// </code>
///
/// <para>The band matters as much as the colours. A field of eleven-kilometre model output is
/// worth looking at across a country and meaningless over a street, so <see cref="MinResolution"/>
/// and <see cref="MaxResolution"/> are in ground metres a pixel and the engine stops drawing the
/// layer outside them - the same arrangement the roads and the water use at the other end of the
/// scale.</para>
/// </summary>
public sealed class MapDataLayer
{
    private MapDataLayer(string name, ITileByteSource? source, GridFieldSource? grid)
    {
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Source = source;
        GridSource = grid;
    }

    /// <summary>What this layer is called, and how <see cref="DataLayerCollection.Show"/> finds it.</summary>
    public string Name { get; }

    /// <summary>Where its tiles come from.</summary>
    public ITileByteSource? Source { get; }

    /// <summary>The grid behind it, for a layer built from numbers; null for one built from tiles.</summary>
    public GridFieldSource? GridSource { get; }

    /// <summary>Whether it is drawn at all. A layer may be registered and switched off.</summary>
    public bool Enabled { get; set; }

    /// <summary>How strongly, 0 to 1.</summary>
    public float Opacity { get; set; } = 1f;

    /// <summary>
    /// Whether the field is part of the world or a reading drawn over it.
    ///
    /// Cloud is really there and should go dark when the ground does; a heat map or a choropleth
    /// means what its legend says at midnight as much as at noon, and dimming it would be a lie
    /// about the number.
    /// </summary>
    public bool Lit { get; set; }

    /// <summary>Closest view the layer is drawn at, in ground metres a pixel. 0 for no limit.</summary>
    public double MinResolution { get; set; }

    /// <summary>Widest view it is drawn at, in ground metres a pixel. 0 for no limit.</summary>
    public double MaxResolution { get; set; }

    /// <summary>Whoever the data belongs to, to be shown with the map's other credits.</summary>
    public string? Attribution { get; set; }

    /// <summary>A sentence for a tooltip or a legend caption.</summary>
    public string? Description { get; set; }

    /// <summary>
    /// How many times the layer has been told its tiles are out of date.
    ///
    /// <para>A tile layer whose server answers differently over time - radar, which moves on
    /// every scan - has no way to say so: the source object is the same one, its tiles are
    /// still there, and nothing downstream can tell they are now a picture of ten minutes ago.
    /// <see cref="Refresh"/> is how the holder says it, and the engine drops the layer's tiles
    /// when this moves. A grid layer says the same thing by replacing its numbers.</para>
    /// </summary>
    public int Version { get; private set; }

    /// <summary>Says the tiles drawn from this layer are out of date and should be fetched again.</summary>
    public void Refresh() => Version++;

    /// <summary>Whether this layer wants to be drawn at this scale.</summary>
    /// <remarks>
    /// A field built from numbers that has none yet is not ready, and saying so here is what
    /// keeps it off the screen. The alternative - letting it be drawn and answering every tile
    /// with nothing - poisons it: the loader reads a source that hands back nothing as a tile
    /// that does not exist, records it as permanently absent, and never asks again. The field
    /// then stays blank for the rest of the session however many forecasts arrive, which is
    /// exactly what the render check caught.
    /// </remarks>
    public bool WantsResolution(double groundMetresPerPixel)
        => Enabled
        && Source is not null
        && (GridSource is null || GridSource.Grid is not null)
        && (MinResolution <= 0 || groundMetresPerPixel >= MinResolution)
        && (MaxResolution <= 0 || groundMetresPerPixel <= MaxResolution);

    /// <summary>A layer drawn from somebody's tile server.</summary>
    public static MapDataLayer FromTiles(string name, ITileByteSource source)
        => new(name, source ?? throw new ArgumentNullException(nameof(source)), null);

    /// <summary>
    /// A layer drawn from numbers. The grid may be null to begin with and set later, which is
    /// the ordinary case: the layer is registered when the application starts and the first
    /// forecast arrives a second afterwards.
    /// </summary>
    public static MapDataLayer FromGrid(string name, ColourRamp ramp, ValueGrid? grid = null, int maxLevel = 7)
    {
        var source = new GridFieldSource(name, ramp, maxLevel) { Grid = grid };
        return new MapDataLayer(name, source, source);
    }
}
