using TileRidge.Scene;

namespace TileRidge.Samples;

/// <summary>
/// Finds a folder of tree models to draw a wood from, if there is one.
///
/// Nothing is bundled with the library or with these samples: the models worth using are other
/// people's, and most carry a credit requirement that should not be pushed onto everybody who
/// takes a dependency on TileRidge. So a folder is pointed at instead, by
/// <c>--tree-models &lt;dir&gt;</c> or by the <c>TILERIDGE_TREE_MODELS</c> environment variable,
/// and when neither names one the built-in shapes are drawn.
///
/// Any folder works whose file names say what each model is; see
/// <see cref="TreeModelSet.SpeciesFromName"/> for the convention.
/// </summary>
public static class TreeModelFolder
{
    /// <summary>The environment variable read when no folder is given on the command line.</summary>
    public const string Variable = "TILERIDGE_TREE_MODELS";

    /// <summary>The folder named on the command line or in the environment, or null.</summary>
    public static string? Find(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (args[i] is "--tree-models" or "--treemodels") return args[i + 1];
        var fromEnvironment = Environment.GetEnvironmentVariable(Variable);
        return string.IsNullOrWhiteSpace(fromEnvironment) ? null : fromEnvironment;
    }

    /// <summary>
    /// Loads the set a folder holds, or returns null when none was named.
    ///
    /// A folder that was named but cannot be read is reported and passed over rather than
    /// thrown: a sample that will not start because of a mistyped path is worse than one that
    /// says so and draws the built-in trees.
    /// </summary>
    public static TreeModelSet? Load(string[] args, Action<string>? log = null)
    {
        if (Find(args) is not { } directory) return null;
        try
        {
            var set = TreeModelSet.FromFiles(directory, log: log);
            log?.Invoke($"tree models: {set.Variants.Count} from {directory}, {set.Slots} parts");
            return set;
        }
        catch (Exception e)
        {
            log?.Invoke($"tree models: could not read \'{directory}\' ({e.Message}); using the built-in shapes");
            return null;
        }
    }
}
