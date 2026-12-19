namespace MapGl.Terrain;

public sealed class TerrainOptions
{
    /// <summary>Draw displaced terrain. When false the ground stays an exact plane.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Vertical scale. 1.0 is true-to-life; 1.5–2.5 reads better on gentle ground.
    /// Exactly 0 collapses the mesh to the plane, which must match the flat renderer bit for bit.
    /// </summary>
    public double Exaggeration { get; set; } = 1.0;

    /// <summary>
    /// Raise anything below this height (metres) up to it. Terrarium carries ocean bathymetry,
    /// so without this the sea becomes a sunken basin. Set null to keep true sea-floor depth.
    /// </summary>
    public float? ClampBelowSeaLevelTo { get; set; } = 0f;

    /// <summary>Deepest elevation level to request. The AWS Terrain Tiles set ends at 15.</summary>
    public int MaxLevel { get; set; } = 15;

    /// <summary>
    /// How many levels coarser than the imagery tile the elevation tile is taken from.
    /// At 3, one elevation tile spans 8x8 imagery tiles and supplies exactly 32 posts across
    /// each one, matching the mesh grid, so every tile uses the same ancestor-plus-sub-rect path.
    /// </summary>
    public int LevelOffset { get; set; } = 3;

    /// <summary>Quads per tile edge. 32 pairs with a 33x33 vertex grid.</summary>
    public int GridResolution { get; set; } = 32;

    /// <summary>
    /// How far tile edges are extended downwards, as a fraction of the tile's height range.
    /// Neighbouring tiles at different detail levels do not share edge vertices, so without a
    /// skirt the seam between them shows as a crack straight through to the background.
    /// </summary>
    public double SkirtFactor { get; set; } = 0.15;

    /// <summary>Minimum skirt depth in metres, for tiles over flat ground.</summary>
    public double MinSkirtMetres { get; set; } = 25;

    /// <summary>
    /// Relief shading strength, 0..1. Zero leaves the imagery exactly as it is.
    ///
    /// The default is off because the engine cannot tell what a tile source is, and aerial
    /// photography already carries the sun's shadows: shading it again double-darkens every
    /// slope. It pays off on flat-coloured basemaps — OpenStreetMap, topographic — which carry
    /// no lighting of their own. The samples set it per basemap for that reason.
    ///
    /// This is a draw-time uniform: changing it re-lights the view without rebuilding a mesh.
    /// </summary>
    public double HillshadeStrength { get; set; }

    /// <summary>
    /// Where the light comes from, in degrees clockwise from north. 315 (north-west) is the
    /// cartographic convention: lit from the other side, relief reads inverted to most people.
    /// </summary>
    public double LightAzimuthDegrees { get; set; } = 315;

    /// <summary>Height of the light above the horizon, in degrees. Lower is more dramatic.</summary>
    public double LightAltitudeDegrees { get; set; } = 45;

    /// <summary>
    /// The light as a unit vector in world space: x east, y north, z up, pointing from the
    /// surface towards the light.
    /// </summary>
    public (float X, float Y, float Z) LightDirection()
    {
        var az = LightAzimuthDegrees * Math.PI / 180.0;
        var alt = Math.Clamp(LightAltitudeDegrees, 1, 89) * Math.PI / 180.0;
        var horizontal = Math.Cos(alt);
        return ((float)(Math.Sin(az) * horizontal), (float)(Math.Cos(az) * horizontal), (float)Math.Sin(alt));
    }
}
