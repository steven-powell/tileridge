using TileRidge.ModelFiles;

namespace TileRidge.Scene;

/// <summary>
/// A walking crowd: one mesh per pose of a clip, and every copy drawn in the pose its own stride
/// has reached.
///
/// The renderer knows nothing about skeletons. What it has is <see cref="InstanceSet"/>, which
/// draws one mesh many times over, so this keeps one of those per pose and sorts the copies into
/// them by how far through the clip each is. A thousand people, each at a different point in
/// their stride, cost one draw per pose rather than one per person.
///
/// The price is draws: poses multiplied by the parts the model is split into. A dozen poses of a
/// figure in half a dozen colours is seventy-odd draws for however many thousand people, which is
/// the right way round, but it is not free and more poses are not better. Twelve is a step every
/// other frame at twenty-four a second, which at the size a person is on a map is already more
/// than anyone can see.
/// </summary>
public sealed class AnimatedInstanceSet
{
    private readonly InstanceSet[] _byPose;
    private readonly List<MapInstance>[] _buckets;

    internal AnimatedInstanceSet(string id, AnimatedModel model, InstanceLayer layer)
    {
        Id = id;
        Model = model;
        _byPose = new InstanceSet[model.Poses.Count];
        _buckets = new List<MapInstance>[model.Poses.Count];
        for (var i = 0; i < model.Poses.Count; i++)
        {
            _byPose[i] = layer.Add($"{id}#{i}", model.Poses[i]);
            _buckets[i] = [];
        }
    }

    public string Id { get; }

    /// <summary>The clip, baked into poses.</summary>
    public AnimatedModel Model { get; }

    /// <summary>How many copies there are, across every pose.</summary>
    public int Count { get; private set; }

    /// <summary>Draw them at all.</summary>
    public bool Visible
    {
        get => _byPose.Length > 0 && _byPose[0].Visible;
        set { foreach (var set in _byPose) set.Visible = value; }
    }

    /// <summary>
    /// Replaces every copy, each with its own moment in the clip.
    /// </summary>
    /// <param name="copies">Where everybody is.</param>
    /// <param name="phaseSeconds">
    /// How far through the clip each of them is, in the same order. Give each person their own
    /// and nobody marches in step; give them all the same and they do. Longer or shorter than
    /// <paramref name="copies"/> is fine - anybody without a phase stands at the start of the
    /// clip.
    /// </param>
    public void Set(ReadOnlySpan<MapInstance> copies, ReadOnlySpan<float> phaseSeconds)
    {
        foreach (var bucket in _buckets) bucket.Clear();
        for (var i = 0; i < copies.Length; i++)
        {
            var phase = i < phaseSeconds.Length ? phaseSeconds[i] : 0f;
            _buckets[Model.PoseIndexAt(phase)].Add(copies[i]);
        }
        for (var i = 0; i < _byPose.Length; i++)
            _byPose[i].Set(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_buckets[i]));
        Count = copies.Length;
    }

    /// <summary>Empties it, leaving the poses registered.</summary>
    public void Clear()
    {
        foreach (var bucket in _buckets) bucket.Clear();
        foreach (var set in _byPose) set.Clear();
        Count = 0;
    }

    /// <summary>How many copies are in each pose, for anyone wondering where the draws go.</summary>
    public IReadOnlyList<int> CountsByPose => [.. _buckets.Select(b => b.Count)];

    public override string ToString() => $"{Id}: {Count} copies over {_byPose.Length} poses";
}
