namespace TileRidge.Tiles;

public sealed class TileSelectionOptions
{
    /// <summary>
    /// Hard ceiling on tiles per frame. A tilted view can ask for thousands near the horizon;
    /// when the budget runs out, selection stops descending and leaves coarser tiles in place.
    /// </summary>
    public int MaxTiles { get; set; } = 220;

    /// <summary>
    /// Detail bias. 1.0 matches tile resolution to screen resolution; above 1 loads sharper tiles
    /// (more of them), below 1 loads blurrier tiles (fewer).
    /// </summary>
    public double QualityBias { get; set; } = 1.0;

    /// <summary>How far across the ground the view may reach, as a multiple of the untilted view height.</summary>
    public double MaxGroundDistanceFactor { get; set; } = 6.0;

    /// <summary>Clamp on detail, independent of what the schema offers.</summary>
    public int? MaxLevel { get; set; }
    public int MinLevel { get; set; } = 0;

    /// <summary>
    /// Scales <see cref="MaxTiles"/> with viewport area, relative to a 1280x720 reference.
    /// A fixed budget that suits 720p leaves a 4K view visibly coarse.
    /// </summary>
    public bool ScaleBudgetWithViewport { get; set; } = true;

    /// <summary>Ceiling on that scaling, so a very large window cannot ask for an unbounded number of tiles.</summary>
    public double MaxBudgetScale { get; set; } = 4.0;

    private const double ReferenceArea = 1280.0 * 720.0;

    /// <summary>The tile budget for a given camera, after any viewport scaling.</summary>
    public int EffectiveMaxTiles(Camera.MapCamera camera)
    {
        if (!ScaleBudgetWithViewport) return MaxTiles;
        var area = Math.Max(camera.Width * camera.Height, 1);
        var scale = Math.Clamp(area / ReferenceArea, 1.0, Math.Max(MaxBudgetScale, 1.0));
        return (int)Math.Round(MaxTiles * scale);
    }

    /// <summary>
    /// How far the ground is wrapped onto the globe, which decides what counts as visible.
    ///
    /// Above zero the flat view quad is no longer the whole story - the sphere curves away in
    /// every direction and the quad's corners stop short of the limb - so the visible cap is
    /// taken in as well and the two are hulled together. Zero leaves selection exactly as it was.
    /// </summary>
    /// <para>Settable, but the engine writes it from <c>GlobeOptions</c> at the top of every
    /// frame, so setting it on the engine's own options achieves nothing - set
    /// <c>engine.Globe</c> instead. It is here, and public, because <see cref="TilePyramid.Select"/>
    /// is public too and cannot select for a globe without being told there is one.</para>
    public double GlobeBlend { get; set; }
}
