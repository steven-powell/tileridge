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
    /// Deliberately dark. Water is not blue because water is blue; it is dark and it reflects
    /// the sky, and a surface painted the blue people expect comes out looking like paint. The
    /// blue arrives through the reflection, which is why this stays out of its way.
    /// </summary>
    public ShapeColour Colour { get; set; } = new(0.04f, 0.09f, 0.12f, 1f);

    /// <summary>
    /// How strongly the surface is disturbed, 0 for a mirror and 1 for choppy.
    ///
    /// This is the width of the ripple, not its height: nothing moves, and the surface stays
    /// geometrically flat. What it changes is the normal the reflection is taken about, which is
    /// the difference between a sheet of glass and water. At zero the sun comes back as a single
    /// hard disc, which no real water does.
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
