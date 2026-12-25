using TileRidge.ModelFiles;

namespace TileRidge.Scene;

/// <summary>
/// One copy of a mesh, as a caller hands it over in bulk.
///
/// Deliberately not the renderer's own instance type, which carries a single height that the
/// terrain exaggeration is applied to. Ground and height above it are separate here because they
/// scale differently: stretch the terrain and the ground beneath a helicopter rises, while the
/// helicopter stays the same distance above it.
/// </summary>
public struct MapInstance
{
    /// <summary>
    /// Opaque and full size unless something says otherwise.
    ///
    /// The parameterless constructor is what makes that true. A struct's fields are zero without
    /// it, so an array of these built by the runtime would be invisible things of no size, and
    /// a caller filling in only the positions would see nothing at all and have no clue why.
    /// Note that the runtime zeroes an array without running any constructor, so every element
    /// still has to be assigned.
    /// </summary>
    public MapInstance() { }

    /// <summary>Easting in map units.</summary>
    public double X;

    /// <summary>Northing in map units.</summary>
    public double Y;

    /// <summary>Elevation of the ground under it, above sea level.</summary>
    public float GroundMetres;

    /// <summary>How far its base sits above that ground. Real metres, whatever the exaggeration.</summary>
    public float MetresAboveGround;

    /// <summary>Which way it faces, clockwise from north.</summary>
    public float YawDegrees;

    /// <summary>Multiplies the size the mesh already is.</summary>
    public float Scale = 1f;

    /// <summary>What colour to draw it. White leaves the mesh's own part colours alone.</summary>
    public ShapeColour Colour = new(1f, 1f, 1f);
}

/// <summary>
/// One mesh and every copy of it, handed over as a block.
///
/// The placement layer keeps an object per thing and works out what to draw each frame. This
/// keeps nothing per thing: a caller with its own simulation already has the positions, and the
/// shortest path from those to the screen is to write them into a span and let the renderer
/// upload it. Nothing is allocated per copy and nothing is looked up by name.
///
/// What it buys over placements is a set that holds still. The positions are kept relative to
/// their own anchor rather than to the camera, so panning and zooming do not touch them: a
/// hundred thousand parked cars are uploaded once and then cost nothing on the processor until
/// the caller says otherwise.
/// </summary>
public sealed class InstanceSet
{
    private MapInstance[] _instances = [];
    private int _count;

    internal InstanceSet(string id, ModelMesh mesh, InstanceLayer owner)
    {
        Id = id;
        Mesh = mesh;
        Owner = owner;
    }

    /// <summary>A name for it, fixed for its lifetime.</summary>
    public string Id { get; }

    /// <summary>The mesh every copy draws.</summary>
    public ModelMesh Mesh { get; }

    /// <summary>Draw this set at all. Hiding costs a frame; removing costs the upload again.</summary>
    public bool Visible
    {
        get => _visible;
        set
        {
            if (_visible == value) return;
            _visible = value;
            Owner.NoteChanged();
        }
    }

    private bool _visible = true;

    /// <summary>How many copies there are.</summary>
    public int Count => _count;

    internal InstanceLayer Owner { get; }

    /// <summary>Goes up whenever the copies change, so the renderer knows to upload again.</summary>
    internal int Revision { get; private set; }

    /// <summary>
    /// The copies as they stand, for a caller that would rather read them back than keep its own
    /// second copy. Valid until the next <see cref="Set"/>.
    /// </summary>
    public ReadOnlySpan<MapInstance> Copies => _instances.AsSpan(0, _count);

    /// <summary>
    /// Replaces every copy in one go.
    ///
    /// Copied rather than kept by reference: the renderer reads these on its own schedule, and a
    /// caller that went on writing into the span it handed over would be changing what is being
    /// drawn halfway through drawing it.
    /// </summary>
    public void Set(ReadOnlySpan<MapInstance> instances)
    {
        if (instances.Length > _instances.Length)
            _instances = new MapInstance[Math.Max(instances.Length, _instances.Length * 2)];
        instances.CopyTo(_instances);
        _count = instances.Length;
        Revision++;
        Owner.NoteChanged();
    }

    /// <summary>Removes every copy, leaving the mesh registered.</summary>
    public void Clear()
    {
        if (_count == 0) return;
        _count = 0;
        Revision++;
        Owner.NoteChanged();
    }
}

/// <summary>
/// Meshes drawn many times over, for a caller that keeps its own positions.
///
/// Register a mesh once and hand over the copies; the renderer uploads them when they change and
/// draws them when they do not. For a few things that each have a name and move on their own,
/// <see cref="ModelLayer"/> is the easier shape. For thousands that a simulation already tracks,
/// this one asks for nothing it does not need.
///
/// <para><b>Thread safety: none</b>, as everywhere else here. Fill a span on whatever thread
/// produced the positions, then hand it over on the thread that drives the map.</para>
/// </summary>
public sealed class InstanceLayer
{
    private readonly List<InstanceSet> _sets = [];
    private readonly Dictionary<string, InstanceSet> _byId = new(StringComparer.Ordinal);

    /// <summary>Every set, in the order it was added.</summary>
    public IReadOnlyList<InstanceSet> Sets => _sets;

    public int Count => _sets.Count;

    /// <summary>Raised when a set is added, removed, hidden or refilled.</summary>
    public event Action? Changed;

    /// <summary>
    /// How few pixels across a copy may be drawn before it is scaled up to that many.
    ///
    /// The same floor <see cref="ModelLayer.MinimumPixels"/> puts under a placed model, and off
    /// for the same reason: inflating a thing is a lie about its size that only a display made
    /// of symbols wants.
    /// </summary>
    public double MinimumPixels { get; set; }

    /// <summary>Registers a mesh and returns the set to fill. The id must be new.</summary>
    public InstanceSet Add(string id, ModelMesh mesh)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(mesh);
        if (_byId.ContainsKey(id))
            throw new ArgumentException($"There is already a set called '{id}'.", nameof(id));
        var set = new InstanceSet(id, mesh, this);
        _sets.Add(set);
        _byId[id] = set;
        Changed?.Invoke();
        return set;
    }

    /// <summary>
    /// Registers an animated model and returns the set to fill, which keeps one ordinary set per
    /// pose and sorts its copies between them.
    /// </summary>
    public AnimatedInstanceSet AddAnimated(string id, ModelFiles.AnimatedModel model)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(model);
        if (model.Poses.Count == 0)
            throw new ArgumentException("the model has no poses.", nameof(model));
        return new AnimatedInstanceSet(id, model, this);
    }

    /// <summary>The set with this id, or null.</summary>
    public InstanceSet? Find(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _byId.GetValueOrDefault(id);
    }

    /// <summary>Removes a set and everything in it. True if there was one.</summary>
    public bool Remove(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (!_byId.Remove(id, out var set)) return false;
        _sets.Remove(set);
        Retired.Add(set);
        Changed?.Invoke();
        return true;
    }

    public void Clear()
    {
        if (_sets.Count == 0) return;
        Retired.AddRange(_sets);
        _sets.Clear();
        _byId.Clear();
        Changed?.Invoke();
    }

    /// <summary>
    /// Sets that have been removed but whose buffers the card still holds.
    ///
    /// A layer cannot free those itself: it has no device, and the thread it is removed from is
    /// very likely not the one with the context. The renderer empties this on its next frame.
    /// </summary>
    internal List<InstanceSet> Retired { get; } = [];

    internal void NoteChanged() => Changed?.Invoke();
}
