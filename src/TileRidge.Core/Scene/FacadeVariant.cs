namespace TileRidge.Scene;

/// <summary>
/// How a building's walls are drawn: the size of its windows and how they are arranged.
///
/// Worked out from shape and size, always — height, footprint and whether the building starts
/// above the ground — and refined by <see cref="BuildingStyle"/> only where the classifier had
/// something to say. Deliberately not dependent on it: classification only runs when the colour
/// switch is on, and even then it places about a third of a dense city centre, which is exactly
/// where facades are seen.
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
}

/// <summary>Picks a <see cref="FacadeVariant"/> for a building from what is known about it.</summary>
public static class FacadeVariants
{
    /// <summary>
    /// The variant for one building.
    /// </summary>
    /// <param name="heightMetres">Its full height, roof included.</param>
    /// <param name="footprintSquareMetres">The area of its outline.</param>
    /// <param name="minHeightMetres">Where its underside starts; non-zero means a part.</param>
    /// <param name="style">What it is for, or Unknown where nothing said.</param>
    public static FacadeVariant For(
        double heightMetres, double footprintSquareMetres, double minHeightMetres, BuildingStyle style)
    {
        // What the classifier knows wins, where it knows anything.
        switch (style)
        {
            case BuildingStyle.Industrial:
                return FacadeVariant.Blank;
            case BuildingStyle.Civic:
                return heightMetres > 25 ? FacadeVariant.CurtainWall : FacadeVariant.Tall;
            case BuildingStyle.Residential:
                return heightMetres > 30 ? FacadeVariant.CurtainWall : FacadeVariant.Domestic;
            case BuildingStyle.Commercial:
            case BuildingStyle.Retail:
                return heightMetres > 18 ? FacadeVariant.CurtainWall : FacadeVariant.Domestic;
        }

        // Otherwise shape alone. A low building covering a lot of ground is a shed or a
        // warehouse whatever is in it; a tall one is an office or a tower block; the rest is
        // the ordinary street.
        if (minHeightMetres > 0.01) return FacadeVariant.CurtainWall;   // a part above a podium
        if (heightMetres <= 12 && footprintSquareMetres > 1500) return FacadeVariant.Blank;
        if (heightMetres >= 28) return FacadeVariant.CurtainWall;
        if (heightMetres >= 16) return FacadeVariant.Tall;
        return FacadeVariant.Domestic;
    }

    /// <summary>Bay width in metres for a variant: how far apart its windows are.</summary>
    public static float BayMetres(FacadeVariant v) => v switch
    {
        FacadeVariant.CurtainWall => 2.0f,
        FacadeVariant.Tall => 4.0f,
        FacadeVariant.Blank => 9.0f,
        _ => 3.2f,
    };

    /// <summary>Storey height in metres for a variant.</summary>
    public static float StoreyMetres(FacadeVariant v) => v switch
    {
        FacadeVariant.CurtainWall => 3.8f,
        FacadeVariant.Tall => 4.4f,
        FacadeVariant.Blank => 6.0f,
        _ => 3.0f,
    };
}
