namespace TileRidge.Scene;

/// <summary>
/// What kind of tree a plant is, named after what OpenStreetMap's own tags say: a
/// <c>leaf_type</c> of <c>needleleaved</c> is a conifer, <c>broadleaved</c> is a broadleaf or a
/// columnar, and <c>palm</c> is a palm. The vocabulary is borrowed deliberately, so that tree
/// nodes fetched from Overpass one day can choose a species without a translation table.
/// </summary>
public enum TreeSpecies
{
    /// <summary>Spruce, fir, pine: a stack of cones.</summary>
    Conifer,
    /// <summary>Oak, maple, plane: a rounded crown.</summary>
    Broadleaf,
    /// <summary>Poplar, lombardy, birch: narrow and upright.</summary>
    Columnar,
    /// <summary>Palm: a bare trunk and a crown of fronds.</summary>
    Palm,
    /// <summary>Scrub and shrubbery: a low dome with no trunk.</summary>
    Bush,
}

/// <summary>Which trunk a species stands on, if any.</summary>
public enum TreeTrunkKind
{
    /// <summary>No trunk at all: a bush.</summary>
    None,
    /// <summary>The ordinary trunk, which every canopy but the palm's covers.</summary>
    Standard,
    /// <summary>The palm's: bare most of the way up.</summary>
    Palm,
}

/// <summary>
/// What grows on a piece of ground, and how close together.
///
/// The tile schemas carry no individual trees — <c>natural=tree</c> is a node and the schemas
/// drop nodes of that kind — so the only thing to go on is the area and its class. Woodland is
/// planted densely, a park or a garden sparsely, and scrub gets bushes rather than trees: scrub
/// is tagged alongside woodland and looks nothing like it.
/// </summary>
public enum TreeCover
{
    /// <summary>Nothing grows: lawn, sand, bare rock, a flowerbed.</summary>
    None,
    /// <summary>Woodland: close together, mostly what the latitude says grows there.</summary>
    Woodland,
    /// <summary>A park, garden, meadow or village green: widely spaced and planted.</summary>
    Parkland,
    /// <summary>Scrub, shrubbery, heath: bushes.</summary>
    Scrub,
}

/// <summary>
/// How densely trees stand, and whether they are drawn at all.
///
/// Off by default. A map that plants a forest without being asked is worse than one that waits
/// to be told, and the instances cost real memory in a browser tab.
/// </summary>
public sealed class TreeOptions
{
    /// <summary>Raised when a setting changes, so the engine can ask for a frame or a reload.</summary>
    internal Action? Changed { get; set; }

    /// <summary>Raised when a setting changes that the planted positions depend on.</summary>
    internal Action? Replant { get; set; }

    /// <summary>Raised when <see cref="Models"/> is swapped, which the meshes depend on.</summary>
    internal Action? ModelsReplaced { get; set; }

    private bool _enabled;
    private double _density = 1.0;
    private bool _bushes = true;

    /// <summary>Whether to draw trees at all.</summary>
    public bool Enabled
    {
        get => _enabled;
        set { if (value == _enabled) return; _enabled = value; Changed?.Invoke(); }
    }

    /// <summary>
    /// How close together, as a multiple of the default spacing for the land: 2 puts twice as
    /// many trees in a wood, 0.5 half as many. Clamped to a quarter and four times.
    /// </summary>
    public double Density
    {
        get => _density;
        set
        {
            var v = Math.Clamp(value, 0.25, 4.0);
            if (Math.Abs(v - _density) < 1e-6) return;
            _density = v;
            Replant?.Invoke();
        }
    }

    /// <summary>Whether scrub and shrubbery get bushes. They are most of the greenery in some cities.</summary>
    public bool Bushes
    {
        get => _bushes;
        set { if (value == _bushes) return; _bushes = value; Replant?.Invoke(); }
    }

    /// <summary>
    /// The most trees one tile may hold. A wood covering a whole tile at the default spacing is
    /// tens of thousands, which is a megabyte of instances for one tile and most of them behind
    /// another tree.
    /// </summary>
    public int MaxPerTile { get; set; } = 4_000;

    /// <summary>
    /// The most trees drawn in one frame, across every tile. Spent on the nearest tiles first,
    /// and each tile is planted in a hashed order so that drawing a prefix of one thins it
    /// evenly rather than cutting a corner off it.
    /// </summary>
    public int MaxInstances { get; set; } = 60_000;

    /// <summary>
    /// The most triangles the trees may take in one frame, which is the ceiling that matters
    /// once models are in use: the built-in shapes are around a hundred triangles a tree, where
    /// an imported oak is seven hundred, so the same number of trees can be seven times the
    /// work. Held alongside <see cref="MaxInstances"/>, and whichever bites first wins.
    /// </summary>
    public int MaxTriangles { get; set; } = 9_000_000;

    /// <summary>
    /// The meshes trees are drawn from. <see cref="TreeModelSet.BuiltIn"/> unless something
    /// else is put here; setting it replants every tile, because a tree carries its model's
    /// parts in the instances the tile was packed into.
    /// </summary>
    public TreeModelSet Models
    {
        get => _models;
        set
        {
            if (ReferenceEquals(_models, value)) return;
            _models = value ?? throw new ArgumentNullException(nameof(value));
            // Its own signal, not Replant: density and bushes change what is planted, where a
            // new set changes the meshes on the card as well.
            ModelsReplaced?.Invoke();
            Replant?.Invoke();
        }
    }

    /// <summary>
    /// The coarsest view trees are drawn at, in ground metres to the pixel. Above it a tree is
    /// smaller than a pixel and all it adds is noise and a few milliseconds.
    /// </summary>
    public double MaxMetresPerPixel { get; set; } = 6.0;

    private TreeModelSet _models = TreeModelSet.BuiltIn;

    /// <summary>Trees cast no ray-traced shadow; see the remarks in the README.</summary>
    public override string ToString() =>
        $"trees {(Enabled ? "on" : "off")} density {Density:F2}"
      + (ReferenceEquals(_models, TreeModelSet.BuiltIn) ? "" : $" from {_models.Variants.Count} model(s)");
}

/// <summary>
/// What the schema's classes mean for planting. Keyed on class and subclass together, because
/// the class alone says only that something is green: <c>grass</c> covers a lawn, a park, a
/// garden, a meadow and a patch of scrub, and only one of those is a lawn.
/// </summary>
public static class TreeRules
{
    /// <summary>
    /// The cover and the metres between trees for a piece of ground, or
    /// <see cref="TreeCover.None"/> when nothing grows there.
    /// </summary>
    public static (TreeCover Cover, float SpacingMetres) For(string cls, string subclass)
    {
        switch (cls)
        {
            case "wood":
                // forest, wood: the schema's own two words for the same thing.
                return (TreeCover.Woodland, 13f);

            case "grass":
                switch (subclass)
                {
                    case "scrub":
                    case "shrubbery":
                    case "heath":
                        return (TreeCover.Scrub, 7f);
                    case "park":
                    case "garden":
                    case "recreation_ground":
                    case "village_green":
                    case "meadow":
                    case "grassland":
                    case "allotments":
                    case "orchard":
                    case "vineyard":
                        return (TreeCover.Parkland, subclass == "orchard" ? 11f : 24f);
                    default:
                        // grass, flowerbed, pitch, greenhouse_horticulture: mown or planted low.
                        return (TreeCover.None, 0f);
                }

            // Protection is not ground cover. A national park's boundary is a single polygon
            // over a whole mountain, so planting it would grow a forest across the glaciers and
            // the scree above them. Where a reserve is actually wooded its landcover says so,
            // and that is what gets planted. Listed rather than left to the default so the
            // reason is written down where somebody would otherwise add them back.
            case "national_park":
            case "protected_area":
            case "nature_reserve":
                return (TreeCover.None, 0f);

            default:
                // sand, rock, ice, wetland and the rest: nothing stands on them.
                return (TreeCover.None, 0f);
        }
    }
}
