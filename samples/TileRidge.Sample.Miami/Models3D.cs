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
/// <summary>
/// One of the dressed figures with a walk fitted to it, and how far one time through that walk
/// carries it.
/// </summary>
/// <param name="Model">The figure, posed through the cycle.</param>
/// <param name="StrideMetres">
/// The ground one cycle covers, measured from the donor against this figure's own hip height.
/// Walk it faster than this and the feet slide forwards; slower and it moonwalks.
/// </param>
/// <param name="Name">What the file was called, for the line of credit.</param>
internal sealed record Walker(AnimatedModel Model, double StrideMetres, string Name);

internal sealed class Models3D
{
    public required ModelMesh SportsCarA { get; init; }
    public required ModelMesh SportsCarB { get; init; }
    public required ModelMesh PoliceCar { get; init; }
    /// <summary>
    /// The figures the crowd is made of. More than one because a street of seven hundred
    /// identical men in the same suit reads as a mistake rather than as a crowd.
    ///
    /// <para>Civilians only. The uniformed figure is held back for the two officers who get out
    /// of the police cars: a pavement where every third person is a policeman is not a
    /// pavement.</para>
    /// </summary>
    public required IReadOnlyList<ModelMesh> People { get; init; }

    /// <summary>Which of <see cref="Walkers"/> is in uniform, or -1 if none of them is.</summary>
    public required int OfficerWalker { get; init; }

    /// <summary>
    /// The dressed figures above, lent a walk, or empty if the folder had nothing to lend one
    /// from.
    ///
    /// <para>None of these models has a skeleton: they are single static meshes, which is what a
    /// model library hands out and the reason the crowd used to glide. The walk is read out of a
    /// rigged figure in the same folder and fitted to each of them, so the crowd both walks and
    /// is dressed, which no one model in the folder manages on its own.</para>
    /// </summary>
    public required IReadOnlyList<Walker> Walkers { get; init; }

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

        ModelMesh? Read(string name, double heightMetres, int colours = 12)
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
                    TextureColours = colours,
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
        // Six colours a man rather than twelve.
        //
        // Every part of a model is its own draw and its own buffer of instances, rebuilt each
        // time the crowd moves, so a figure's part count is multiplied by the number of people
        // and again by the number of poses in its walk. Twelve parts across three figures and
        // twelve poses is four hundred and thirty-two buffers a frame; six is half that, and
        // six is about what a dressed man has to say for himself - skin, hair, jacket, shirt,
        // trousers, shoes. The cars keep twelve, because there are four of them.
        var people = new[]
        {
            Read("man-in-business-suit.glb", 1.79, colours: 6),
            Read("realistic-man.glb", 1.83, colours: 6),
        }.Where(m => m is not null).Select(m => m!).ToList();

        // The one in uniform, kept out of the crowd and used only for the officers who get out
        // of the police cars.
        var officer = Read("police-officer-character.glb", 1.86, colours: 6);
        // Every figure that gets a walk: the civilians, then the officer last, so the index of
        // the uniformed one is known without searching by file name.
        var figures = officer is null ? people : [.. people, officer];


        // The walk, borrowed.
        //
        // The rigged figure in the folder is the only one with a skeleton and the only one that
        // does not look like a person - it is a test asset, and it shows. So nothing of it is
        // drawn: its gait is read out and lent to the three dressed figures above, which have no
        // skeletons of their own. Each keeps its own height, its own proportions and its own
        // clothes, and each gets a stride measured from the cycle rather than guessed.
        var walkers = new List<Walker>();
        var donorFile = new[] { "walker.glb", "CesiumMan.glb" }
            .Select(f => Path.Combine(folder, f)).FirstOrDefault(File.Exists);
        if (donorFile is not null)
        {
            try
            {
                var cycle = WalkCycle.FromFile(donorFile);
                foreach (var figure in figures)
                {
                    var measure = ModelAnimation.MeasureFigure(figure);
                    walkers.Add(new Walker(
                        ModelAnimation.Retarget(figure, cycle, poses: 12),
                        cycle.StrideMetres(measure),
                        figure.Name ?? "figure"));
                }
            }
            catch (Exception)
            {
                walkers.Clear();    // a walk that will not fit is not a reason not to start
            }
        }

        var found = new[] { red, blue, police, officer }.Count(m => m is not null) + people.Count;
        const int wanted = 6;

        return new Models3D
        {
            SportsCarA = red ?? built.SportsCarA,
            SportsCarB = blue ?? built.SportsCarB,
            PoliceCar = police ?? built.PoliceCar,
            People = people.Count > 0 ? people : built.People,
            OfficerWalker = officer is not null && walkers.Count == figures.Count ? walkers.Count - 1 : -1,
            Walkers = walkers,
            Source = (found == wanted ? $"models from {folder}"
                   : found == 0 ? "built-in shapes (no models found)"
                   : $"{found} of {wanted} models from {folder}, the rest built in")
                   + (walkers.Count > 0
                      ? $"; {walkers.Count} dressed figures walking, {walkers[0].Model.Poses.Count} poses each"
                      : "; no walk cycle"),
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
        OfficerWalker = -1,
        Walkers = [],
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
