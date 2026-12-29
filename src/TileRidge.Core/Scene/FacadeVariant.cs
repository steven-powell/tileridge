namespace TileRidge.Scene;

/// <summary>
/// How a building's walls are drawn: the size of its windows and how they are arranged.
///
/// Worked out from shape and size, always — height, footprint, outline and whether the building
/// starts above the ground — and refined by <see cref="BuildingStyle"/> only where the classifier
/// had something to say. Deliberately not dependent on it: classification only runs when the
/// colour switch is on, and even then it places about a third of a dense city centre.
/// </summary>
public enum FacadeVariant
{
    /// <summary>Punched windows in a domestic grid: a house, a shop, a small block.</summary>
    Domestic = 0,
    /// <summary>Wide bands of glass between floor slabs: an office or an apartment tower.</summary>
    CurtainWall = 1,
    /// <summary>Tall narrow windows and a lot of wall between them: civic and older stock.</summary>
    Tall = 2,
    /// <summary>Almost blank, with a high strip of glazing: a works, a depot, a warehouse.</summary>
    Blank = 3,
    /// <summary>
    /// An unbroken glazed skin: slim mullions, a spandrel band at each floor and no punched
    /// window at all. What a tower built since about 1970 is made of, and the only variant that
    /// reflects like coated glass rather than like a window.
    /// </summary>
    Glass = 4,
    /// <summary>
    /// A shaft, a leg or a mast: concrete or steel with no storeys in it. Far too slender to hold
    /// floors, so it gets no windows and no floor bands — only the grain of the material.
    /// </summary>
    Mast = 5,

    /// <summary>
    /// A sheet of water. Not a facade at all, and the one variant that does not describe a wall.
    ///
    /// It rides in this channel because the channel is already there, already per vertex, and
    /// already read by all three backends: water needs the fragment shader to treat a surface as
    /// reflective, and a per-draw flag has nowhere to go - the Vulkan push block is full at its
    /// 128-byte guaranteed limit. It is also the one variant whose reflection does not depend on
    /// the facade detail, because water is drawn with no base shading and the facade pass is
    /// switched off for anything that has none.
    /// </summary>
    Water = 6,
}

/// <summary>
/// The measurements a facade is chosen from. All in metres, all taken from the footprint and the
/// heights the tile published, plus what <see cref="BuildingSites"/> could say about the building
/// this footprint is a part of.
/// </summary>
/// <param name="HeightMetres">Height of the top above the ground.</param>
/// <param name="MinHeightMetres">Height of the underside; non-zero means a part of something.</param>
/// <param name="FootprintSquareMetres">Area of the outline.</param>
/// <param name="PerimeterMetres">Length of the outline.</param>
/// <param name="SiteFloorplateMetres">
/// How high the tallest part of this building with a real floorplate reaches. Zero where the
/// tile never said which parts are one building, which is the common case.
/// </param>
/// <param name="SiteIsGlass">Whether the building as a whole was judged an all-glass tower.</param>
public readonly record struct BuildingShape(
    double HeightMetres,
    double MinHeightMetres,
    double FootprintSquareMetres,
    double PerimeterMetres,
    double SiteFloorplateMetres = 0,
    bool SiteIsGlass = false);

/// <summary>Picks a <see cref="FacadeVariant"/> for a building from what is known about it.</summary>
public static class FacadeVariants
{
    /// <summary>A storey, for counting floors out of a height. Deliberately generous.</summary>
    public const double FloorMetres = 3.5;

    /// <summary>Floors at or above which a tower is big enough to be a glass one.</summary>
    public const double GlassFloors = 18;

    /// <summary>
    /// The variant for one building.
    /// </summary>
    public static FacadeVariant For(in BuildingShape shape, BuildingStyle style)
    {
        var area = shape.FootprintSquareMetres;

        // Slenderness from the absolute top, not from the part's own height: a 6-metre stick
        // standing 500 metres up is a mast, and measuring only its own 25 metres would call it a
        // shed. Compactness is the ratio of the outline's area to the area a circle of the same
        // perimeter would enclose: 1 for a circle, about 0.79 for a square, and far less for a
        // sliver or a fin.
        var slenderness = Slenderness(shape);
        var compactness = Compactness(shape);

        // Both of these go above the classifier, not below it. Anything the classifier placed
        // leaves the switch as a curtain wall, so a tower's antenna would grow windows the moment
        // the colouring switch went on — the facade is not allowed to depend on that.

        // A shaft, a leg, an antenna or a spire. Three things have to hold. Slender, so it has no
        // room for floors; plain, because a tower's glazed fins are just as slender and must not
        // go blank; and standing clear of its own building, because a facet of a tower is slender
        // too and belongs to the tower. Measured on these tiles: the CN Tower's shaft is 0.90
        // compact with nothing of its height beside it, while the Bank of America Tower's facets
        // stand alongside a 240-metre floorplate and are part of the same glass skin.
        if (slenderness >= MastSlenderness
            && area <= MastSquareMetres
            && compactness >= MastCompactness
            && shape.HeightMetres >= shape.SiteFloorplateMetres * MastClearance)
            return FacadeVariant.Mast;

        // A modern glass tower. Where the tile said which parts are one building, the building is
        // judged as a whole and its walls all wear the same skin — deciding part by part gave a
        // tower that was glass up one facet and stone up the next.
        if (shape.SiteIsGlass && shape.HeightMetres >= shape.SiteFloorplateMetres * TowerShare)
            return FacadeVariant.Glass;

        // And where it said nothing, which is most of the world, from the shape alone.
        if (shape.SiteFloorplateMetres <= 0 && IsGlassShape(shape))
            return FacadeVariant.Glass;

        // What the classifier knows wins, where it knows anything.
        switch (style)
        {
            case BuildingStyle.Industrial:
                return FacadeVariant.Blank;
            case BuildingStyle.Civic:
                return shape.HeightMetres > 25 ? FacadeVariant.CurtainWall : FacadeVariant.Tall;
            case BuildingStyle.Residential:
                return shape.HeightMetres > 30 ? FacadeVariant.CurtainWall : FacadeVariant.Domestic;
            case BuildingStyle.Commercial:
            case BuildingStyle.Retail:
                return shape.HeightMetres > 18 ? FacadeVariant.CurtainWall : FacadeVariant.Domestic;
        }

        // Otherwise shape alone. A low building covering a lot of ground is a shed or a
        // warehouse whatever is in it; a tall one is an office or a tower block; the rest is
        // the ordinary street.
        if (shape.MinHeightMetres > 0.01) return FacadeVariant.CurtainWall;   // a part above a podium
        if (shape.HeightMetres <= 12 && area > 1500) return FacadeVariant.Blank;
        if (shape.HeightMetres >= 28) return FacadeVariant.CurtainWall;
        if (shape.HeightMetres >= 16) return FacadeVariant.Tall;
        return FacadeVariant.Domestic;
    }

    /// <summary>Height over the square root of the footprint: how tall it is for its base.</summary>
    public static double Slenderness(in BuildingShape shape) =>
        shape.FootprintSquareMetres > 0
            ? shape.HeightMetres / Math.Sqrt(shape.FootprintSquareMetres)
            : double.MaxValue;

    /// <summary>
    /// The outline's area over the area a circle of the same perimeter would enclose: 1 for a
    /// circle, about 0.79 for a square, far less for a sliver, a fin or a building with wings.
    /// </summary>
    public static double Compactness(in BuildingShape shape) =>
        shape.PerimeterMetres > 0
            ? 4 * Math.PI * shape.FootprintSquareMetres / (shape.PerimeterMetres * shape.PerimeterMetres)
            : 0;

    /// <summary>
    /// Whether one footprint, on its own, has the shape of a modern glass tower: enough floors of
    /// its own to be a tower, a floorplate big enough to be an office or apartment building
    /// rather than a stick, tall for its base, and a plain outline.
    ///
    /// This says nothing about when the building was built, because nothing in a footprint and a
    /// height does. What rules a 1930s skyscraper out is the stack of tiers above it, which
    /// <see cref="BuildingSites"/> counts and this cannot see.
    /// </summary>
    public static bool IsGlassShape(in BuildingShape shape)
    {
        var own = Math.Max(shape.HeightMetres - shape.MinHeightMetres, 0.0);
        var slenderness = Slenderness(shape);
        return own / FloorMetres >= GlassFloors
            && shape.FootprintSquareMetres >= GlassSquareMetres
            && Compactness(shape) >= GlassCompactness
            && slenderness >= GlassSlenderness
            && slenderness < MastSlenderness;
    }

    /// <summary>Height over the square root of the footprint, at or above which nothing has floors.</summary>
    public const double MastSlenderness = 12.0;
    /// <summary>A mast is small on the ground as well as slender.</summary>
    public const double MastSquareMetres = 500.0;
    /// <summary>A mast has a plain outline; a glazed fin of the same slenderness does not.</summary>
    public const double MastCompactness = 0.50;
    /// <summary>A glass tower has a floorplate, not a footprint.</summary>
    public const double GlassSquareMetres = 600.0;
    /// <summary>And a plain one: a tower built as one prism rather than as wings.</summary>
    public const double GlassCompactness = 0.55;
    /// <summary>This many tiers above the ground and the building is a setback skyscraper.</summary>
    public const int SetbackTiers = 3;
    /// <summary>
    /// A tower is tall for its base as well as tall. Without a floor here a stadium roof came out
    /// mirror-glazed: eighteen storeys high, six thousand square metres on the ground, and round
    /// enough to pass every other test.
    /// </summary>
    public const double GlassSlenderness = 2.5;
    /// <summary>A part this far clear of its building's floorplates is standing on its own.</summary>
    public const double MastClearance = 1.25;
    /// <summary>A part this far up its building's tallest shaft is part of the tower.</summary>
    public const double TowerShare = 0.5;
    /// <summary>A tier or a floorplate has to be this big to be either.</summary>
    public const double TierSquareMetres = 300.0;

    /// <summary>Bay width in metres for a variant: how far apart its windows are.</summary>
    public static float BayMetres(FacadeVariant v) => v switch
    {
        FacadeVariant.CurtainWall => 2.0f,
        FacadeVariant.Tall => 4.0f,
        FacadeVariant.Blank => 9.0f,
        FacadeVariant.Glass => 1.5f,     // slim mullions, close together
        FacadeVariant.Mast => 5.0f,      // nothing to space out; keeps the grain coarse
        _ => 3.2f,
    };

    /// <summary>Storey height in metres for a variant.</summary>
    public static float StoreyMetres(FacadeVariant v) => v switch
    {
        FacadeVariant.CurtainWall => 3.8f,
        FacadeVariant.Tall => 4.4f,
        FacadeVariant.Blank => 6.0f,
        FacadeVariant.Glass => 4.0f,
        FacadeVariant.Mast => 9.0f,
        _ => 3.0f,
    };
}
