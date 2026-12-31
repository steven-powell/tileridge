using System.Collections;

namespace TileRidge.Data;

/// <summary>
/// The data fields an application has registered, and which of them is on screen.
///
/// <para>Any number may be registered; one is drawn. That is a decision rather than a shortcut.
/// Two fields over the same ground are two colours over the same pixel, and the second one wins -
/// cloud over a heat map tells you neither the cloud nor the temperature. Fields that are
/// genuinely about different things belong on top of each other only as symbols, which go through
/// the vector layer and may be stacked as deep as you like.</para>
///
/// <para>The one drawn is the topmost enabled layer whose band takes the current scale, so
/// switching between them is <see cref="Show"/>, and a layer that is only worth seeing close up
/// gives way to one that is worth seeing far out without anyone arranging it.</para>
/// </summary>
public sealed class DataLayerCollection : IEnumerable<MapDataLayer>
{
    private readonly List<MapDataLayer> _layers = new();

    /// <summary>Raised when what should be on screen changes, so the engine can swap its tiles.</summary>
    internal Action? Changed { get; set; }

    public int Count => _layers.Count;
    public MapDataLayer this[int index] => _layers[index];

    public void Add(MapDataLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (_layers.Any(l => string.Equals(l.Name, layer.Name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"a data layer called '{layer.Name}' is already registered", nameof(layer));
        _layers.Add(layer);
        Changed?.Invoke();
    }

    public bool Remove(string name)
    {
        var found = _layers.FindIndex(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));
        if (found < 0) return false;
        _layers.RemoveAt(found);
        Changed?.Invoke();
        return true;
    }

    public void Clear()
    {
        if (_layers.Count == 0) return;
        _layers.Clear();
        Changed?.Invoke();
    }

    public MapDataLayer? Find(string name)
        => _layers.FirstOrDefault(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Switches one layer on and the rest off. Pass null to show none.
    /// </summary>
    public void Show(string? name)
    {
        foreach (var layer in _layers)
            layer.Enabled = name is not null && string.Equals(layer.Name, name, StringComparison.OrdinalIgnoreCase);
        Changed?.Invoke();
    }

    /// <summary>The name of the layer currently switched on, if any. Setting it is <see cref="Show"/>.</summary>
    public string? Shown
    {
        get => _layers.LastOrDefault(l => l.Enabled)?.Name;
        set => Show(value);
    }

    /// <summary>
    /// Which layer should be drawn at this scale: the last one added that is switched on and
    /// whose band takes it. Null when nothing applies, which is the ordinary state.
    /// </summary>
    public MapDataLayer? ActiveAt(double groundMetresPerPixel)
    {
        for (var i = _layers.Count - 1; i >= 0; i--)
            if (_layers[i].WantsResolution(groundMetresPerPixel))
                return _layers[i];
        return null;
    }

    /// <summary>Tells the engine something about a layer changed, after setting a property directly.</summary>
    public void Invalidate() => Changed?.Invoke();

    public IEnumerator<MapDataLayer> GetEnumerator() => _layers.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
