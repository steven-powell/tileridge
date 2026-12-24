using TileRidge.ModelFiles;

namespace TileRidge.Scene;

/// <summary>
/// One model standing somewhere on the map.
///
/// A class and not a record, because a placement has an identity rather than a value: two tracks
/// at the same coordinates are two things, not one, and a thing that moves cannot be compared by
/// where it happens to be at the moment.
///
/// Its position is read here and written through the <see cref="ModelLayer"/> that holds it. A
/// setter on the placement itself could not ask the host for a frame, so a model moved that way
/// would sit at its old spot until something else happened to cause a redraw - and in a browser,
/// where nothing polls, it might never move at all.
/// </summary>
public sealed class MapModelPlacement
{
    /// <param name="id">A name for it, so it can be found, moved or removed again.</param>
    /// <param name="x">Easting in map units.</param>
    /// <param name="y">Northing in map units.</param>
    /// <param name="mesh">The model itself, already at the size the real thing is.</param>
    /// <param name="yawDegrees">Which way it faces, clockwise from north.</param>
    /// <param name="tint">
    /// A colour for every part of it, instead of the materials' own. Useful for a model whose
    /// materials are missing or wrong, and for telling two copies of one model apart.
    /// </param>
    /// <param name="metresAboveGround">
    /// How far off the ground its base sits: 0 stands it on the ground, 300 flies it.
    /// </param>
    public MapModelPlacement(
        string id, double x, double y, ModelMesh mesh, double yawDegrees = 0,
        ShapeColour? tint = null, double metresAboveGround = 0)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(mesh);
        Id = id;
        X = x;
        Y = y;
        Mesh = mesh;
        YawDegrees = yawDegrees;
        Tint = tint;
        MetresAboveGround = metresAboveGround;
    }

    /// <summary>A name for it, fixed for its lifetime; <see cref="ModelLayer"/> indexes on it.</summary>
    public string Id { get; }

    /// <summary>Easting in map units. Move it with <see cref="ModelLayer.MoveTo"/>.</summary>
    public double X { get; internal set; }

    /// <summary>Northing in map units. Move it with <see cref="ModelLayer.MoveTo"/>.</summary>
    public double Y { get; internal set; }

    /// <summary>Which way it faces, clockwise from north.</summary>
    public double YawDegrees { get; internal set; }

    /// <summary>
    /// Metres between the ground under it and its base: 0 stands it on the ground, 300 flies it.
    ///
    /// Measured up from <see cref="GroundMetres"/>, which is an elevation above sea level, so
    /// the two together decide what an altitude means. Left to the renderer, the ground is the
    /// terrain under the model and this is a height above the hillside; stated as 0, sea level
    /// becomes the ground and this is an absolute height, which over high ground puts anything
    /// lower than the hillside inside it.
    ///
    /// Real metres, and they stay real metres whatever the terrain exaggeration is set to. The
    /// ground itself is stretched by that slider - that is what the slider is for - so a thing in
    /// the air has to be lifted off stretched ground by an unstretched amount, or an aeroplane
    /// would climb whenever someone dragged the exaggeration up.
    /// </summary>
    public double MetresAboveGround { get; internal set; }

    /// <summary>The model itself, already at the size the real thing is.</summary>
    public ModelMesh Mesh { get; internal set; }

    /// <summary>A colour for every part of it, instead of the materials' own.</summary>
    public ShapeColour? Tint { get; internal set; }

    /// <summary>
    /// Metres of ground under it, filled in once elevation has arrived.
    ///
    /// Null until then: a model dropped at sea level under a mountain and corrected a second
    /// later is worse than one that waits a second to appear.
    ///
    /// Set it yourself to skip the terrain lookup entirely. That is the difference between a feed
    /// of thousands of tracks costing a millisecond and costing a hundred: a track whose ground
    /// you already know, or that is flying and does not care, need never be sampled.
    /// </summary>
    public float? GroundMetres
    {
        get => _groundMetres;
        set
        {
            var before = NeedsGround;
            _groundMetres = value;
            _groundStale = false;
            GroundFromTerrain = false;
            Owner?.NoteGroundChange(before, NeedsGround);
        }
    }

    private float? _groundMetres;

    /// <summary>
    /// The layer holding it, so a height set from outside still reaches the layer's count.
    ///
    /// <see cref="GroundMetres"/> is public and settable, because a caller stating the height is
    /// the difference between a feed of thousands costing a millisecond and costing fifteen. That
    /// makes the layer's tally of what is still waiting something this object can invalidate, so
    /// it has to be able to say so. A plain reference is safe here where it would not have been
    /// on a record: nothing clones a placement, and nothing compares two by value.
    /// </summary>
    internal ModelLayer? Owner { get; set; }

    /// <summary>
    /// Set when the engine looked the ground up, clear when the caller stated it.
    ///
    /// Finer elevation arriving is a reason to look up again, and no reason at all to overrule
    /// someone who said where their aeroplane is.
    /// </summary>
    internal bool GroundFromTerrain { get; private set; }

    /// <summary>The engine's own answer, which later elevation may revise.</summary>
    internal void SetTerrainGround(float metres)
    {
        var before = NeedsGround;
        _groundMetres = metres;
        _groundStale = false;
        GroundFromTerrain = true;
        Owner?.NoteGroundChange(before, NeedsGround);
    }

    /// <summary>
    /// Set when it has moved somewhere whose ground has not been looked up yet.
    ///
    /// Distinct from a null <see cref="GroundMetres"/>, which means nothing is known and nothing
    /// is drawn. A model that moves keeps standing at the height it last knew about while the new
    /// one is found, because blinking out for a frame at every step reads as a fault.
    /// </summary>
    internal bool GroundStale
    {
        get => _groundStale;
        set
        {
            if (_groundStale == value) return;
            var before = NeedsGround;
            _groundStale = value;
            Owner?.NoteGroundChange(before, NeedsGround);
        }
    }

    private bool _groundStale;

    /// <summary>True while the ground under it is unknown or out of date.</summary>
    internal bool NeedsGround => _groundMetres is null || GroundStale;

    public override string ToString() =>
        $"{Id} at {X:F0}, {Y:F0}" + (MetresAboveGround > 0 ? $" +{MetresAboveGround:F0} m" : "");
}

/// <summary>
/// Models read from files, standing on the map.
///
/// Separate from the streamed buildings, which are extruded footprints and have no shape above
/// their outline, and from the markers, which are sized in pixels so they stay legible. A model
/// here is sized in metres: it is a thing in the world, and it gets bigger as you fly towards it.
///
/// <para><b>Moving things.</b> Every placement is reachable by id in constant time, so a feed of
/// live positions - radar tracks, vehicles, aircraft - moves them with <see cref="MoveTo"/> or
/// <see cref="Upsert"/> rather than removing and adding. Removing and adding is the obvious way
/// and it is quadratic: at ten thousand placements it was measured at 1,452 ms a tick against
/// 2 ms for the same work done in place.</para>
///
/// <para><b>Thread safety: none.</b> This layer is touched by the thread that draws, and by no
/// other. A feed arriving on its own thread should hand its positions to the UI thread - Avalonia
/// <c>Dispatcher.UIThread.Post</c>, WPF <c>Dispatcher.BeginInvoke</c> - and apply them there
/// inside a <see cref="BeginUpdate"/> block. Mutating it from a second thread will throw out of
/// the renderer's own iteration if you are lucky and tear a coordinate if you are not.</para>
/// </summary>
public sealed class ModelLayer
{
    private readonly List<MapModelPlacement> _placements = [];
    private readonly Dictionary<string, MapModelPlacement> _byId = new(StringComparer.Ordinal);
    private int _suspended;
    private bool _changedWhileSuspended;

    /// <summary>
    /// Every placement, in the order it was added.
    ///
    /// The live list, not a copy, so the renderer can walk it without allocating. Do not hold on
    /// to it across a change; <see cref="Snapshot"/> if you need something stable.
    /// </summary>
    public IReadOnlyList<MapModelPlacement> Placements => _placements;

    public int Count => _placements.Count;

    /// <summary>
    /// How few pixels across a model may be drawn before it is scaled up to that many.
    ///
    /// Off by default, because a model is a thing in the world and inflating one is a lie about
    /// its size. It is the right lie for a tracking display: at a hundred kilometres across the
    /// screen a four-metre car covers a fourteenth of a pixel, and a display of such things is
    /// made of symbols, not of scale models. Set it to about 8 and a car stays a car-shaped
    /// symbol however far out you are; leave it at 0 and the pyramids stay the size of pyramids.
    /// </summary>
    public double MinimumPixels { get; set; }

    /// <summary>Raised when something is added, removed or moved, so the host can draw again.</summary>
    public event Action? Changed;

    /// <summary>
    /// Holds back <see cref="Changed"/> until the returned token is disposed, then raises it once.
    ///
    /// Ten thousand tracks moving is ten thousand reasons to redraw and one redraw. Without this
    /// each one invalidates the host, which on the web is an interop crossing apiece.
    /// </summary>
    public IDisposable BeginUpdate()
    {
        _suspended++;
        return new Batch(this);
    }

    private sealed class Batch(ModelLayer layer) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            layer.EndUpdate();
        }
    }

    private void EndUpdate()
    {
        if (_suspended == 0) return;
        _suspended--;
        if (_suspended != 0 || !_changedWhileSuspended) return;
        _changedWhileSuspended = false;
        Changed?.Invoke();
    }

    private void RaiseChanged()
    {
        if (_suspended > 0) { _changedWhileSuspended = true; return; }
        Changed?.Invoke();
    }

    public void Add(MapModelPlacement placement)
    {
        ArgumentNullException.ThrowIfNull(placement);
        Own(placement);
        _placements.Add(placement);
        _byId.TryAdd(placement.Id, placement);
        RaiseChanged();
    }

    /// <summary>
    /// Takes a placement on, refusing one that is already somewhere.
    ///
    /// Adding the same object twice would make moving it move both copies, and would count its
    /// wait for the ground twice over. Both are confusing enough to find that it is worth
    /// refusing outright.
    /// </summary>
    private void Own(MapModelPlacement placement)
    {
        if (placement.Owner is not null)
            throw new ArgumentException(
                $"The placement '{placement.Id}' is already in a layer. Create another, or move "
                + "the one that is there.", nameof(placement));
        placement.Owner = this;
        if (placement.NeedsGround) _awaitingGround++;
    }

    private void Disown(MapModelPlacement placement)
    {
        if (placement.NeedsGround) _awaitingGround--;
        placement.Owner = null;
    }

    public void AddRange(IEnumerable<MapModelPlacement> placements)
    {
        ArgumentNullException.ThrowIfNull(placements);
        // Read and checked through before anything is added, so a batch with one bad placement in
        // it is refused whole rather than leaving the first half of itself behind. Reading it once
        // also matters because the argument may be a query that would run twice.
        var batch = placements as IReadOnlyList<MapModelPlacement> ?? [.. placements];
        foreach (var placement in batch)
        {
            ArgumentNullException.ThrowIfNull(placement);
            if (placement.Owner is not null)
                throw new ArgumentException(
                    $"The placement '{placement.Id}' is already in a layer. Create another, or "
                    + "move the one that is there.", nameof(placements));
        }
        if (batch.Count == 0) return;
        foreach (var placement in batch)
        {
            Own(placement);
            _placements.Add(placement);
            _byId.TryAdd(placement.Id, placement);
        }
        RaiseChanged();
    }

    /// <summary>The placement with this id, or null. Constant time.</summary>
    public MapModelPlacement? Find(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _byId.GetValueOrDefault(id);
    }

    /// <summary>
    /// Moves one placement, in constant time. False if there is no such id.
    ///
    /// Every argument but the id is optional and leaves that part of the placement alone, so a
    /// feed that knows only a new bearing need not restate the position.
    /// </summary>
    /// <param name="groundMetres">
    /// The elevation above sea level at the new spot, if you already know it: supply it and
    /// nothing is looked up, which is most of the cost of moving a thousand things. Leave it out
    /// and the terrain is sampled again. Passing 0 is not a way of saying the ground does not
    /// matter: it says sea level is the ground, and <see cref="MapModelPlacement.MetresAboveGround"/>
    /// is then measured from there.
    /// </param>
    public bool MoveTo(
        string id, double? x = null, double? y = null, double? yawDegrees = null,
        double? metresAboveGround = null, float? groundMetres = null)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (!_byId.TryGetValue(id, out var placement)) return false;
        Apply(placement, x, y, yawDegrees, metresAboveGround, groundMetres);
        RaiseChanged();
        return true;
    }

    /// <summary>
    /// Moves the placement with this id, or adds it if there is none. True if it was added.
    ///
    /// This is the shape a live feed wants: a sweep hands over every track it can see, without
    /// having to remember which ones it has mentioned before.
    ///
    /// It restates the whole placement, mesh and tint included, so a track reclassified from an
    /// unknown to an aircraft changes shape by being mentioned again. An argument left out is
    /// therefore stated as its default, not left as it was: omitting the tint clears one.
    /// </summary>
    public bool Upsert(
        string id, double x, double y, ModelMesh mesh, double yawDegrees = 0,
        double metresAboveGround = 0, ShapeColour? tint = null, float? groundMetres = null)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(mesh);
        if (_byId.TryGetValue(id, out var placement))
        {
            placement.Mesh = mesh;
            placement.Tint = tint;
            Apply(placement, x, y, yawDegrees, metresAboveGround, groundMetres);
            RaiseChanged();
            return false;
        }

        var added = new MapModelPlacement(id, x, y, mesh, yawDegrees, tint, metresAboveGround);
        if (groundMetres is { } ground) added.GroundMetres = ground;
        Add(added);
        return true;
    }

    private void Apply(
        MapModelPlacement placement, double? x, double? y, double? yawDegrees,
        double? metresAboveGround, float? groundMetres)
    {
        var moved = (x is { } nx && nx != placement.X) || (y is { } ny && ny != placement.Y);
        if (x is { } setX) placement.X = setX;
        if (y is { } setY) placement.Y = setY;
        if (yawDegrees is { } yaw) placement.YawDegrees = yaw;
        if (metresAboveGround is { } up) placement.MetresAboveGround = up;

        // Both of these notify through Owner, so the waiting count looks after itself.
        if (groundMetres is { } ground) placement.GroundMetres = ground;
        else if (moved) placement.GroundStale = true;
    }

    /// <summary>
    /// Removes every placement with this id and returns how many went.
    ///
    /// Linear in the number of placements, unlike moving one. A feed that drops a handful of
    /// tracks a second will not notice; one that replaces the whole picture should
    /// <see cref="Retain"/> or <see cref="Clear"/> instead.
    /// </summary>
    public int RemoveById(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (!_byId.Remove(id)) return 0;
        var removed = _placements.RemoveAll(p =>
        {
            if (!string.Equals(p.Id, id, StringComparison.Ordinal)) return false;
            Disown(p);
            return true;
        });
        if (removed > 0) RaiseChanged();
        return removed;
    }

    /// <summary>
    /// Keeps only the placements whose ids are in this set, in one pass.
    ///
    /// What a sweep-based feed wants at the end of a sweep: whatever it did not mention has gone.
    /// </summary>
    public int Retain(IReadOnlySet<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var removed = _placements.RemoveAll(p =>
        {
            if (ids.Contains(p.Id)) return false;
            Disown(p);
            _byId.Remove(p.Id);
            return true;
        });
        if (removed > 0) RaiseChanged();
        return removed;
    }

    public void Clear()
    {
        if (_placements.Count == 0) return;
        foreach (var placement in _placements) placement.Owner = null;
        _placements.Clear();
        _byId.Clear();
        _awaitingGround = 0;
        RaiseChanged();
    }

    /// <summary>A copy, safe to hold while the layer changes underneath it.</summary>
    public MapModelPlacement[] Snapshot() => [.. _placements];

    /// <summary>Forgets the ground under every model, so it is sampled again.</summary>
    public void InvalidateGround()
    {
        foreach (var placement in _placements) placement.GroundStale = true;
    }

    private int _awaitingGround;

    /// <summary>
    /// True while any model is waiting for the ground under it.
    ///
    /// A count rather than a scan: this is read once a frame, and a scan of ten thousand
    /// placements to discover that none of them is waiting is ten thousand reads for nothing.
    /// </summary>
    public bool AwaitingGround => _awaitingGround > 0;

    /// <summary>Called by the engine once it has put a model on the ground.</summary>
    internal void GroundResolved(MapModelPlacement placement, float metres) =>
        placement.SetTerrainGround(metres);

    /// <summary>
    /// Keeps the waiting count in step with a placement that has just changed its mind about
    /// whether it knows the ground under it.
    /// </summary>
    internal void NoteGroundChange(bool before, bool after)
    {
        if (after && !before) _awaitingGround++;
        else if (!after && before) _awaitingGround--;
    }

    /// <summary>
    /// Marks for another look only those models whose ground the engine found for itself.
    ///
    /// Called when new elevation arrives. A model standing where only a coarse tile had loaded
    /// is on roughly the right ground and should be corrected; one whose height a caller stated
    /// is exactly where it was put and should be left there.
    /// </summary>
    internal void InvalidateTerrainGround()
    {
        foreach (var placement in _placements)
            if (placement.GroundFromTerrain) placement.GroundStale = true;
    }
}
