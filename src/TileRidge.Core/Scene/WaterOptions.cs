namespace TileRidge.Scene;

/// <summary>
/// Whether the sea, lakes and rivers are drawn as a surface of their own, and how they look.
///
/// Off by default. A basemap already paints water, and at any distance its painting is better
/// than a flat sheet - what this adds is a surface that catches the sky and the sun, which no
/// painted tile can do because it was painted before anyone knew where the camera would be.
/// </summary>
public sealed class WaterOptions
{
    /// <summary>Whether to draw water at all.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Drawn only when a pixel covers fewer projected metres than this.
    ///
    /// Looser than the roads' limit: a lake reads as a lake from much further off than a kerb
    /// reads as a kerb, and the mesh is a few hundred triangles against a road network's tens
    /// of thousands.
    /// </summary>
    public double MaxResolution { get; set; } = 8.0;

    /// <summary>
    /// The water's own colour, seen through whatever it reflects.
    ///
    /// Deliberately dark, and deliberately faint. Water is not blue because water is blue; it is
    /// dark and it reflects the sky, and a surface painted the blue people expect comes out
    /// looking like paint. The blue arrives through the reflection, which is why this stays out
    /// of its way.
    ///
    /// The alpha is how much of this colour shows at the steepest angle - looking straight down,
    /// where the reflection is about two per cent and the basemap's own painting of the water is
    /// better than anything this can put over it. At a third it came out as a dark slab laid over
    /// a turquoise sea, which is the one thing this feature must not do.
    /// </summary>
    public ShapeColour Colour { get; set; } = new(0.05f, 0.11f, 0.15f, 0.12f);

    /// <summary>
    /// How finely and steeply the surface is rippled, 0 for a long smooth swell and 1 for choppy.
    ///
    /// Nothing moves and the surface stays geometrically flat: what this changes is the normal
    /// the reflection is taken about, which is the whole difference between a sheet of glass and
    /// a sheet of water. At zero the sun comes back as a single hard disc, which no real water
    /// does; towards one it spreads into a path across the water.
    ///
    /// Read when a tile is built, not per frame, so changing it takes effect as tiles are rebuilt
    /// rather than at once - a frame-wide uniform would need room in the Vulkan push block, which
    /// is full at its 128-byte guaranteed limit.
    /// </summary>
    public double Chop { get; set; } = 0.45;

    /// <summary>
    /// Whether swimming pools are drawn.
    ///
    /// They are the most numerous water feature in a city tile by a wide margin - 43 of the 56
    /// bodies in a Miami Beach tile, and 0.15% of its area between them - and each is a few
    /// metres across, so at any resolution where a pool is more than a pixel the camera is on
    /// the roof next door. Off by default for that reason, not because they look wrong.
    /// </summary>
    public bool SwimmingPools { get; set; }
}
