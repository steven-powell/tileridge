using TileRidge.ModelFiles;

namespace TileRidge.Scene;

/// <summary>
/// One mesh a tree is drawn from, and the colour it is drawn in.
///
/// A part is the unit the card actually draws: every tree that uses it contributes one instance
/// to its buffer. A model of five materials is therefore five parts standing in the same place,
/// because a scene instance carries exactly one colour.
/// </summary>
public sealed class TreeModelPart
{
    /// <summary>Interleaved exactly as <see cref="MeshBuilder.Stride"/> describes.</summary>
    public required float[] Vertices { get; init; }

    public required uint[] Indices { get; init; }

    /// <summary>The colour this part is drawn in, unless it takes the plant's own.</summary>
    public required ShapeColour Colour { get; init; }

    /// <summary>
    /// True for a part that should be drawn in the colour the scatter gave the tree rather than
    /// its own. The built-in canopies do, which is what spreads a wood across several greens;
    /// an imported model does not, because its author already chose its colours.
    /// </summary>
    public bool TakesPlantColour { get; init; }

    /// <summary>What the material was called, for the log.</summary>
    public string? Name { get; init; }

    public int TriangleCount => Indices.Length / 3;
}

/// <summary>
/// One whole tree: the parts that stand together at a plant point.
///
/// A species may have several, and which one a tree gets is a hash of its order, so a wood is a
/// mixture rather than one shape repeated.
/// </summary>
public sealed class TreeModelVariant
{
    public required TreeSpecies Species { get; init; }

    /// <summary>Indices into <see cref="TreeModelSet.Parts"/>, every one filled together.</summary>
    public required int[] PartSlots { get; init; }

    /// <summary>What one tree of this variant costs to draw.</summary>
    public required int TriangleCount { get; init; }

    public string? Name { get; init; }
}

/// <summary>
/// The meshes a wood is drawn from.
///
/// The engine draws trees as instances of a fixed set of meshes, so this is what decides both
/// what a tree looks like and what it costs. <see cref="BuiltIn"/> is five shapes generated in
/// code and is the default; <see cref="FromFiles"/> builds one from model files instead, which
/// look better and cost several times as many triangles.
///
/// **Licences.** Nothing here ships a model. A set built from files carries whatever licence
/// those files came under, and <see cref="Attribution"/> is where a credit line that has to be
/// shown belongs — this library is not the right place to put someone else's obligation on
/// everybody who uses it.
/// </summary>
public sealed class TreeModelSet
{
    private readonly TreeModelVariant[][] _bySpecies;

    /// <param name="parts">The meshes, one per slot.</param>
    /// <param name="variants">Whole trees, each naming the parts it stands on.</param>
    /// <param name="shadeJitter">
    /// How far a tree's colour may wander from its model's own, either way, as a fraction. Zero
    /// for the built-in shapes, whose canopies already take a colour per tree. A built-in part
    /// standing in for a species an imported pack lacks is shaded along with the rest, which is
    /// harmless: its canopy colour was a spread to begin with.
    /// </param>
    /// <param name="attribution">A credit line the files require, if they require one.</param>
    public TreeModelSet(
        IReadOnlyList<TreeModelPart> parts,
        IReadOnlyList<TreeModelVariant> variants,
        float shadeJitter = 0f,
        string? attribution = null)
    {
        if (parts.Count == 0) throw new ArgumentException("A tree model set needs at least one part.", nameof(parts));
        if (variants.Count == 0) throw new ArgumentException("A tree model set needs at least one variant.", nameof(variants));

        foreach (var variant in variants)
        {
            if (variant.PartSlots.Length == 0)
                throw new ArgumentException($"Variant '{variant.Name}' stands on no parts.", nameof(variants));
            foreach (var slot in variant.PartSlots)
                if (slot < 0 || slot >= parts.Count)
                    throw new ArgumentException($"Variant '{variant.Name}' names part {slot}, which does not exist.", nameof(variants));
        }

        Parts = parts;
        Variants = variants;
        ShadeJitter = Math.Clamp(shadeJitter, 0f, 1f);
        Attribution = attribution;

        var species = Enum.GetValues<TreeSpecies>();
        _bySpecies = new TreeModelVariant[species.Length][];
        foreach (var s in species)
        {
            var mine = variants.Where(v => v.Species == s).ToArray();
            // A species with nothing of its own is drawn as whatever the set does have, rather
            // than left as a gap in the wood. A pack of three broadleaves and no palm is a
            // reasonable thing to own, and a bare patch where the palms should be is not a
            // reasonable thing to draw.
            _bySpecies[(int)s] = mine.Length > 0 ? mine : [variants[0]];
        }
    }

    /// <summary>The meshes, indexed by slot.</summary>
    public IReadOnlyList<TreeModelPart> Parts { get; }

    /// <summary>Every whole tree this set can draw.</summary>
    public IReadOnlyList<TreeModelVariant> Variants { get; }

    /// <summary>How many meshes the engine has to create and draw from.</summary>
    public int Slots => Parts.Count;

    /// <summary>How far a tree's colour may wander from its model's own, either way.</summary>
    public float ShadeJitter { get; }

    /// <summary>A credit line the models require, or null when they require none.</summary>
    public string? Attribution { get; }

    /// <summary>
    /// Which whole tree a plant is drawn as. Decided by the plant's hashed order, so it is the
    /// same on every machine and does not change when a tile is dropped and fetched again.
    /// </summary>
    public TreeModelVariant Variant(TreeSpecies species, uint order)
    {
        var choices = _bySpecies[(int)species];
        return choices.Length == 1 ? choices[0] : choices[TreeScatter.VariantIndex(order, choices.Length)];
    }

    /// <summary>How many whole trees this set can draw a species as.</summary>
    public int VariantCount(TreeSpecies species) => _bySpecies[(int)species].Length;

    /// <summary>
    /// The five shapes generated in code: a canopy per species on one of two trunks.
    ///
    /// This is what the engine draws unless it is given something else, and it owes nobody a
    /// credit. The canopies take the colour the scatter gave each tree.
    /// </summary>
    public static TreeModelSet BuiltIn { get; } = CreateBuiltIn();

    private static TreeModelSet CreateBuiltIn()
    {
        // Slot order is the one the engine has always used: a canopy per species in species
        // order, then the two trunks. Keeping it means a built-in wood is drawn exactly as it
        // was before this seam existed.
        var canopies = new[]
        {
            (TreeSpecies.Conifer, Models.ConiferCanopy()),
            (TreeSpecies.Broadleaf, Models.BroadleafCanopy()),
            (TreeSpecies.Columnar, Models.ColumnarCanopy()),
            (TreeSpecies.Palm, Models.PalmCanopy()),
            (TreeSpecies.Bush, Models.BushCanopy()),
        };

        var parts = new List<TreeModelPart>();
        foreach (var (species, mesh) in canopies)
            parts.Add(new TreeModelPart
            {
                Vertices = mesh.Vertices,
                Indices = mesh.Indices,
                Colour = new ShapeColour(1f, 1f, 1f),
                TakesPlantColour = true,
                Name = $"{species} canopy",
            });

        var trunk = Models.TreeTrunk();
        var palmTrunk = Models.PalmTrunk();
        var bark = new ShapeColour(Models.BarkColour.R, Models.BarkColour.G, Models.BarkColour.B);
        parts.Add(new TreeModelPart { Vertices = trunk.Vertices, Indices = trunk.Indices, Colour = bark, Name = "trunk" });
        parts.Add(new TreeModelPart { Vertices = palmTrunk.Vertices, Indices = palmTrunk.Indices, Colour = bark, Name = "palm trunk" });

        var variants = new List<TreeModelVariant>();
        foreach (var (species, _) in canopies)
        {
            var canopy = (int)species;
            var trunkSlot = species switch
            {
                TreeSpecies.Bush => -1,
                TreeSpecies.Palm => 6,
                _ => 5,
            };
            int[] slots = trunkSlot < 0 ? [canopy] : [canopy, trunkSlot];
            variants.Add(new TreeModelVariant
            {
                Species = species,
                PartSlots = slots,
                TriangleCount = slots.Sum(s => parts[s].TriangleCount),
                Name = species.ToString(),
            });
        }
        return new TreeModelSet(parts, variants);
    }

    /// <summary>
    /// Builds a set from models already read, one variant per model.
    ///
    /// Each model's parts become slots of their own and keep their material colours, so what the
    /// author drew is what is drawn. Every model must already be one unit tall standing on zero,
    /// which is what <see cref="ModelFit.HeightMetres"/> of 1 produces: the scatter decides how
    /// tall each tree really is and scales the mesh to match.
    /// </summary>
    public static TreeModelSet FromModels(
        IEnumerable<(TreeSpecies Species, ModelMesh Model)> models,
        float shadeJitter = 0.16f,
        string? attribution = null)
    {
        var parts = new List<TreeModelPart>();
        var variants = new List<TreeModelVariant>();
        var credits = new List<string>();
        foreach (var (species, model) in models)
        {
            var slots = new List<int>();
            foreach (var part in model.Parts)
            {
                if (part.Indices.Length == 0) continue;
                slots.Add(parts.Count);
                parts.Add(new TreeModelPart
                {
                    Vertices = part.Vertices,
                    Indices = part.Indices,
                    Colour = part.Colour,
                    Name = $"{model.Name}:{part.MaterialName ?? "?"}",
                });
            }
            if (slots.Count == 0) continue;
            variants.Add(new TreeModelVariant
            {
                Species = species,
                PartSlots = [.. slots],
                TriangleCount = slots.Sum(s => parts[s].TriangleCount),
                Name = model.Name,
            });
            if (model.Copyright is { } credit && !credits.Contains(credit)) credits.Add(credit);
        }
        if (variants.Count == 0)
            throw new ArgumentException("None of the models had any triangles.", nameof(models));

        // A species the pack says nothing about is drawn with the shape generated in code for
        // it, not with whatever else the pack happens to hold. A pack of broadleaves and no
        // palm should put palms in the tropics, and certainly should not put oaks there; nor
        // should scrub along a roadside come out as a stand of birches.
        foreach (var species in Enum.GetValues<TreeSpecies>())
        {
            if (variants.Exists(v => v.Species == species)) continue;
            var fallback = BuiltIn.Variant(species, 0u);
            var slots = new List<int>();
            foreach (var slot in fallback.PartSlots)
            {
                slots.Add(parts.Count);
                parts.Add(BuiltIn.Parts[slot]);
            }
            variants.Add(new TreeModelVariant
            {
                Species = species,
                PartSlots = [.. slots],
                TriangleCount = fallback.TriangleCount,
                Name = $"built-in {species}",
            });
        }

        // The files' own credit lines, when the caller did not supply one. A model that asks to
        // be credited says so in asset.copyright, and carrying that is most of honouring it.
        attribution ??= credits.Count > 0 ? string.Join("  |  ", credits) : null;
        return new TreeModelSet(parts, variants, shadeJitter, attribution);
    }

    /// <summary>
    /// Reads every model in a folder whose name says what it is, and builds a set from them.
    ///
    /// The species is taken from the file name by <see cref="SpeciesFromName"/>; a file the
    /// convention does not recognise is passed over, so a folder of mixed scenery can be handed
    /// over whole and only its trees are used.
    /// </summary>
    /// <param name="directory">The folder to read.</param>
    /// <param name="shadeJitter">How far a tree's colour may wander from its model's own.</param>
    /// <param name="attribution">A credit line the files require, if they require one.</param>
    /// <param name="log">Called once per file with what was made of it.</param>
    public static TreeModelSet FromFiles(
        string directory,
        float shadeJitter = 0.16f,
        string? attribution = null,
        Action<string>? log = null)
    {
        var found = new List<(TreeSpecies, ModelMesh)>();
        foreach (var path in Directory.EnumerateFiles(directory).OrderBy(p => p, StringComparer.Ordinal))
        {
            if (!ModelImport.CanRead(path)) continue;
            var name = Path.GetFileNameWithoutExtension(path);
            if (SpeciesFromName(name) is not { } species)
            {
                log?.Invoke($"{name}: not a tree by its name, passed over");
                continue;
            }
            // One unit tall on zero, turned no further than the file already is, and left on
            // whatever origin its author gave it. Re-centring on the bounding box is refused
            // on purpose: a model whose author deliberately put the origin at the foot of the
            // trunk would be shifted off it, and a leaning tree shifted furthest of all.
            var model = ModelImport.Load(path, new ModelFit
            {
                HeightMetres = 1,
                RestOnGround = true,
                CentreOnOrigin = false,
                Up = ModelAxis.YUp,
            });
            found.Add((species, model));
            log?.Invoke($"{name}: {species}, {model.Parts.Count} part(s), {model.TriangleCount} triangles");
        }
        if (found.Count == 0)
            throw new InvalidOperationException($"No tree models found in '{directory}'.");
        return FromModels(found, shadeJitter, attribution);
    }

    /// <summary>
    /// What a model file's name says it is, or null for something that is not a tree.
    ///
    /// A convention rather than a list of one pack's files, so any folder that names its models
    /// in plain English can be pointed at. Scenery a wood has no use for — rocks, cliffs, logs,
    /// stumps, mushrooms, flowers — is turned away by name, and so is a dead tree, which is bare
    /// and grey and would stand out among the living ones.
    ///
    /// A convention is a guess, and this one can be wrong about a file. Use
    /// <see cref="FromModels"/> to say outright what each model is.
    /// </summary>
    public static TreeSpecies? SpeciesFromName(string name)
    {
        var n = name.ToLowerInvariant();
        if (Has(n, "palm")) return TreeSpecies.Palm;
        if (Has(n, "birch", "poplar", "cypress", "columnar", "aspen")) return TreeSpecies.Columnar;
        if (Has(n, "pine", "fir", "spruce", "conifer", "cedar")) return TreeSpecies.Conifer;
        if (Has(n, "bush", "berry", "shrub", "grass", "fern")) return TreeSpecies.Bush;
        // Turned away before the catch-all below, which would otherwise take anything with
        // "tree" in its name — a tree stump among them. An autumn tree is turned away for a
        // different reason: it is a fine model, but as one broadleaf among three it puts orange
        // trees through every wood in every month, which is wrong far more often than it is
        // right. Rename it after a species to plant it anyway.
        if (Has(n, "dead", "stump", "log", "rock", "boulder", "cliff", "mushroom", "flower", "stone",
                   "autumn", "fall-", "winter")) return null;
        if (Has(n, "oak", "maple", "beech", "elm", "round", "birch", "tree")) return TreeSpecies.Broadleaf;
        return null;
    }

    private static bool Has(string haystack, params string[] needles)
    {
        foreach (var needle in needles)
            if (haystack.Contains(needle, StringComparison.Ordinal)) return true;
        return false;
    }
}
