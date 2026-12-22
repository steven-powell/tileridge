using TileRidge.ModelFiles;

namespace TileRidge.Scene;

/// <summary>One model standing somewhere on the map.</summary>
/// <param name="Id">A name for it, so it can be found or removed again.</param>
/// <param name="X">Easting in map units.</param>
/// <param name="Y">Northing in map units.</param>
/// <param name="Mesh">The model itself, already at the size the real thing is.</param>
/// <param name="YawDegrees">Which way it faces, clockwise from north.</param>
/// <param name="Tint">
/// A colour for every part of it, instead of the materials' own. Useful for a model whose
/// materials are missing or wrong, and for telling two copies of one model apart.
/// </param>
public sealed record MapModelPlacement(
    string Id, double X, double Y, ModelMesh Mesh, double YawDegrees = 0, ShapeColour? Tint = null)
{
    /// <summary>
    /// Metres of ground under it, filled in once elevation has arrived.
    ///
    /// Null until then: a model dropped at sea level under a mountain and corrected a second
    /// later is worse than one that waits a second to appear.
    /// </summary>
    public float? GroundMetres { get; set; }
}

/// <summary>
/// Models read from files, standing on the map.
///
/// Separate from the streamed buildings, which are extruded footprints and have no shape above
/// their outline, and from the markers, which are sized in pixels so they stay legible. A model
/// here is sized in metres: it is a thing in the world, and it gets bigger as you fly towards it.
/// </summary>
public sealed class ModelLayer
{
    private readonly List<MapModelPlacement> _placements = [];

    public IReadOnlyList<MapModelPlacement> Placements => _placements;
    public int Count => _placements.Count;

    /// <summary>Raised when something is added or removed, so the host can draw again.</summary>
    public event Action? Changed;

    public void Add(MapModelPlacement placement)
    {
        ArgumentNullException.ThrowIfNull(placement);
        _placements.Add(placement);
        Changed?.Invoke();
    }

    public void AddRange(IEnumerable<MapModelPlacement> placements)
    {
        ArgumentNullException.ThrowIfNull(placements);
        var before = _placements.Count;
        _placements.AddRange(placements);
        if (_placements.Count != before) Changed?.Invoke();
    }

    public int RemoveById(string id)
    {
        var removed = _placements.RemoveAll(p => p.Id == id);
        if (removed > 0) Changed?.Invoke();
        return removed;
    }

    public void Clear()
    {
        if (_placements.Count == 0) return;
        _placements.Clear();
        Changed?.Invoke();
    }

    /// <summary>Forgets the ground under every model, so it is sampled again.</summary>
    public void InvalidateGround()
    {
        foreach (var placement in _placements) placement.GroundMetres = null;
    }

    /// <summary>True while any model is still waiting for the ground under it.</summary>
    public bool AwaitingGround => _placements.Exists(p => p.GroundMetres is null);
}
