using System.Numerics;
using TileRidge.ModelFiles;
using TileRidge.Scene;

namespace TileRidge.Sample.Miami;

/// <summary>
/// The meshes the chase draws, read from a folder of glTF files or built in code.
///
/// Nothing is committed with the sample. The models it was written for are public domain and
/// could be, but a repository is a poor place for binaries and a sample that works without them
/// is a better sample: point it at a folder and it uses what it finds, or run it with nothing and
/// it builds its own.
/// </summary>
internal sealed class Models3D
{
    public required ModelMesh SportsCarA { get; init; }
    public required ModelMesh SportsCarB { get; init; }
    public required ModelMesh PoliceCar { get; init; }
    /// <summary>
    /// The figures the crowd is made of. More than one because a street of seven hundred
    /// identical men in the same suit reads as a mistake rather than as a crowd.
    /// </summary>
    public required IReadOnlyList<ModelMesh> People { get; init; }

    /// <summary>
    /// A figure with a skeleton, posed through a walk cycle, or null if the folder has none.
    ///
    /// When there is one the crowd uses it and actually walks. When there is not, the crowd is
    /// the static figures above, which can only bob and sway.
    /// </summary>
    public AnimatedModel? Walker { get; init; }

    /// <summary>What was used, for the line of credit the sample writes on screen.</summary>
    public required string Source { get; init; }

    /// <summary>
    /// Looks in a folder for the files by name, and falls back to the built-in shapes for any
    /// it does not find.
    ///
    /// <para>The files it wants, any of which may be missing:</para>
    /// <list type="bullet">
    ///   <item><c>red-sports-car.glb</c></item>
    ///   <item><c>blue-sports-car.glb</c></item>
    ///   <item><c>black-and-white-police-car.glb</c></item>
    ///   <item><c>man-in-business-suit.glb</c></item>
    /// </list>
    /// </summary>
    public static Models3D Load(string? folder)
    {
        if (folder is null || !Directory.Exists(folder)) return BuiltIn("built-in shapes");

        ModelMesh? Read(string name, double heightMetres)
        {
            var path = Path.Combine(folder, name);
            if (!File.Exists(path)) return null;
            try
            {
                return ModelImport.Load(path, new ModelFit
                {
                    HeightMetres = heightMetres,
                    // These are one material with a white base colour and all their paint in a
                    // picture, so without this every car and every person arrives white.
                    TextureColours = 12,
                });
            }
            catch (Exception)
            {
                return null;     // a model that will not read is not a reason not to start
            }
        }

        var built = BuiltIn("built-in shapes");
        var red = Read("red-sports-car.glb", 1.3);
        var blue = Read("blue-sports-car.glb", 1.3);
        var police = Read("black-and-white-police-car.glb", 1.45);
        // Heights are each person's own: a figure scaled to a fixed height makes a crowd of
        // people all exactly as tall as one another, which is its own kind of wrong.
        var people = new[]
        {
            Read("man-in-business-suit.glb", 1.79),
            Read("realistic-man.glb", 1.83),
            Read("police-officer-character.glb", 1.86),
        }.Where(m => m is not null).Select(m => m!).ToList();

        // A rigged walker, if the folder has one.
        //
        // No texture colours. That reads a model's picture and splits it into flat-coloured
        // parts, which is right for a figure whose clothes are painted on and wrong for this
        // one: CesiumMan's texture is the Cesium logo scattered on white, so splitting it gives
        // six shades of green and blue camouflage and puts somebody's trademark on every person
        // in the street. The figure comes in plain and the crowd is coloured one by one instead.
        AnimatedModel? walker = null;
        var walkerFile = new[] { "walker.glb", "CesiumMan.glb" }
            .Select(f => Path.Combine(folder, f)).FirstOrDefault(File.Exists);
        if (walkerFile is not null)
        {
            try
            {
                walker = ModelAnimation.Load(
                    walkerFile,
                    new ModelFit { HeightMetres = 1.8 },
                    clipName: null, poses: 12);
            }
            catch (Exception)
            {
                walker = null;      // a model that will not pose is not a reason not to start
            }
        }

        var found = new[] { red, blue, police }.Count(m => m is not null) + people.Count;
        const int wanted = 6;

        return new Models3D
        {
            SportsCarA = red ?? built.SportsCarA,
            SportsCarB = blue ?? built.SportsCarB,
            PoliceCar = police ?? built.PoliceCar,
            People = people.Count > 0 ? people : built.People,
            Walker = walker,
            Source = (found == wanted ? $"models from {folder}"
                   : found == 0 ? "built-in shapes (no models found)"
                   : $"{found} of {wanted} models from {folder}, the rest built in")
                   + (walker is not null ? $"; walk cycle {walker.Poses.Count} poses" : "; no walk cycle"),
        };
    }

    /// <summary>Shapes built in code, so the sample runs with no files at all.</summary>
    private static Models3D BuiltIn(string source) => new()
    {
        SportsCarA = Car(new ShapeColour(0.70f, 0.09f, 0.12f)),
        SportsCarB = Car(new ShapeColour(0.11f, 0.22f, 0.62f)),
        PoliceCar = Car(new ShapeColour(0.92f, 0.92f, 0.94f)),
        People = [Figure(new ShapeColour(0.25f, 0.27f, 0.34f)),
                  Figure(new ShapeColour(0.42f, 0.33f, 0.30f)),
                  Figure(new ShapeColour(0.20f, 0.33f, 0.40f))],
        Walker = null,
        Source = source,
    };

    private static ModelMesh Car(ShapeColour colour)
    {
        var b = Models.Car();
        return new ModelMesh
        {
            Parts = [new ModelPart { Vertices = b.Vertices, Indices = b.Indices, Colour = colour }],
            Min = new Vector3(-0.9f, -2.2f, 0),
            Max = new Vector3(0.9f, 2.2f, 1.6f),
            Name = "car",
        };
    }

    private static ModelMesh Figure(ShapeColour colour)
    {
        var b = Models.Person();
        return new ModelMesh
        {
            Parts = [new ModelPart
            {
                Vertices = b.Vertices,
                Indices = b.Indices,
                Colour = colour,
            }],
            Min = new Vector3(-0.3f, -0.2f, 0),
            Max = new Vector3(0.3f, 0.2f, 1.75f),
            Name = "person",
        };
    }
}
