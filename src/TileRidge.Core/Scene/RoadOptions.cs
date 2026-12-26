using TileRidge.Tiles;

namespace TileRidge.Scene;

/// <summary>
/// Roads drawn as geometry on the ground, rather than painted into the basemap.
///
/// <para>A basemap already shows roads, so this exists for one reason: at close range it cannot.
/// The deepest raster level a public basemap publishes is about 0.3 projected metres a texel, and
/// a camera 40 m from the road is looking at 0.03 metres a pixel — ten screen pixels to a texel,
/// with a lane marking a third of one. No raster overlay on the basemap's own grid can draw a kerb
/// or a centre line at that range. Geometry can, and stays sharp however close the camera gets.</para>
///
/// <para>The widths are rules rather than readings. The vector schema publishes a road's class and
/// whether it is one-way, and no lanes, width or sidewalk field at all, so a secondary road is
/// eleven metres wide here because secondary roads usually are. Pavements are derived the same
/// way: a street class gets one on each side and a motorway does not. Separately mapped footways
/// are drawn where they exist, but they are not the pavement network — of the roads in a Manhattan
/// tile a footway is one line in two, and almost none of them is a pavement beside a street.</para>
///
/// <code>
/// engine.Roads.Enabled = true;
/// engine.Roads.MaxResolution = 0.8;   // only when a pixel is under 0.8 projected metres
/// </code>
/// </summary>
public sealed class RoadOptions
{
    /// <summary>Raised when something here changes that needs the tiles rebuilt or redrawn.</summary>
    internal Action? Changed { get; set; }

    private bool _enabled;
    private bool _pavements = true;
    private bool _markings = true;
    private bool _paths = true;
    private bool _pavedAreas;
    private double _widthScale = 1.0;

    /// <summary>
    /// Whether roads are drawn at all. Off by default: it costs a mesh in every resident tile and
    /// only earns its place when the camera comes close enough to see it.
    /// </summary>
    public bool Enabled
    {
        get => _enabled;
        set { if (_enabled == value) return; _enabled = value; Changed?.Invoke(); }
    }

    /// <summary>
    /// The coarsest view roads are drawn in, in projected metres per pixel. Above this the draw is
    /// skipped and the meshes are kept, so coming back is immediate.
    ///
    /// <para>The default is where a 0.15 m marking is about a fifth of a pixel and a seven-metre
    /// street is nine: wide enough to be worth drawing, and close enough that the basemap's own
    /// roads have gone soft. Set it higher to see them from further out.</para>
    /// </summary>
    public double MaxResolution { get; set; } = 0.8;

    /// <summary>A pavement on each side of the street classes that usually have one.</summary>
    public bool Pavements
    {
        get => _pavements;
        set { if (_pavements == value) return; _pavements = value; Changed?.Invoke(); }
    }

    /// <summary>Centre lines and edge lines. Two-way roads get a dashed centre line; one-way roads do not.</summary>
    public bool Markings
    {
        get => _markings;
        set { if (_markings == value) return; _markings = value; Changed?.Invoke(); }
    }

    /// <summary>Footways, cycleways and steps, drawn as narrow ribbons.</summary>
    public bool Paths
    {
        get => _paths;
        set { if (_paths == value) return; _paths = value; Changed?.Invoke(); }
    }

    /// <summary>
    /// Plazas, pedestrianised squares and bridge decks, which the schema publishes as polygons
    /// rather than lines. Off by default, and worth knowing why.
    ///
    /// <para>They are large and flat, so turning them on replaces whatever the basemap shows of a
    /// square — paving, planting, the fountain — with one grey slab. A Manhattan tile carries 226
    /// of them. Worse, a raised plaza is published as a bridge and drawn here on the ground, so
    /// Vancouver's Robson Square lands on the street it actually spans. Useful where the basemap
    /// has nothing to lose, and a step backwards over aerial imagery.</para>
    /// </summary>
    public bool PavedAreas
    {
        get => _pavedAreas;
        set { if (_pavedAreas == value) return; _pavedAreas = value; Changed?.Invoke(); }
    }

    /// <summary>Every width multiplied by this. For a city whose streets are wider than the rules assume.</summary>
    public double WidthScale
    {
        get => _widthScale;
        set
        {
            var clamped = Math.Clamp(value, 0.25, 4.0);
            if (Math.Abs(_widthScale - clamped) < 1e-9) return;
            _widthScale = clamped;
            Changed?.Invoke();
        }
    }

    /// <summary>How wide a pavement is, in metres, where a class gets one.</summary>
    public double PavementWidthMetres { get; set; } = 2.4;

    /// <summary>
    /// Paint a stop line across each approach to a junction. On by default.
    ///
    /// <para>What a city grid actually shows from above: lane lines run the length of the
    /// avenues, and every side street is marked where it meets one. Drawn only where two
    /// different roads really share a node, so a way that merely changes its name mid-block gets
    /// nothing.</para>
    /// </summary>
    public bool StopLines { get; set; } = true;

    /// <summary>
    /// Worn asphalt. Lighter than asphalt measures, because these surfaces face straight up and a
    /// sun anywhere but overhead barely grazes them: at a true albedo the roads come out black.
    /// </summary>
    public ShapeColour Carriageway { get; set; } = ShapeColour.FromBytes(95, 93, 91);

    /// <summary>Pavement slabs: lighter than the road and greyer than concrete.</summary>
    public ShapeColour Pavement { get; set; } = ShapeColour.FromBytes(186, 181, 171);

    /// <summary>Paving: plazas, pedestrianised streets and bridge decks.</summary>
    public ShapeColour Paving { get; set; } = ShapeColour.FromBytes(196, 190, 180);

    /// <summary>Lane markings. Not pure white: fresh paint on a dark road reads as a glare.</summary>
    public ShapeColour Marking { get; set; } = ShapeColour.FromBytes(240, 237, 224);

    /// <summary>
    /// The carriageway width in metres for a class, before <see cref="WidthScale"/>.
    ///
    /// A motorway is wider than its lanes because it carries shoulders; a service road is one car
    /// and no more, which is what an alley is.
    /// </summary>
    public static double WidthMetres(RoadClass klass) => klass switch
    {
        RoadClass.Motorway => 22.0,
        RoadClass.Trunk => 16.0,
        RoadClass.Primary => 13.0,
        RoadClass.Secondary => 11.0,
        RoadClass.Tertiary => 9.0,
        RoadClass.Minor => 7.0,
        RoadClass.Service => 4.0,
        RoadClass.Track => 3.0,
        RoadClass.Pedestrian => 6.0,
        RoadClass.Cycleway => 2.2,
        RoadClass.Footway => 1.8,
        RoadClass.Steps => 1.6,
        _ => 0.0,
    };

    /// <summary>
    /// Whether a class is paved for vehicles, which is what gets asphalt, pavements and markings.
    /// The rest are paths, and are drawn as paving.
    /// </summary>
    public static bool IsCarriageway(RoadClass klass) => klass
        is RoadClass.Motorway or RoadClass.Trunk or RoadClass.Primary or RoadClass.Secondary
        or RoadClass.Tertiary or RoadClass.Minor or RoadClass.Service or RoadClass.Track;

    /// <summary>
    /// Whether a class usually has a pavement beside it. A motorway and a trunk road do not, and a
    /// service road is the lane behind the shops.
    /// </summary>
    public static bool HasPavement(RoadClass klass) => klass
        is RoadClass.Primary or RoadClass.Secondary or RoadClass.Tertiary or RoadClass.Minor;

    /// <summary>
    /// Whether a class carries painted lane markings.
    ///
    /// <para>Everything a car drives on and that is wide enough for two lanes. A residential
    /// street is in: it was out, and in a city grid where almost every street is one of these
    /// that left ninety-odd per cent of the roads unpainted and the map looking unfinished.
    /// Measured on one South Beach tile, the old rule painted 50 of 778 roads.</para>
    ///
    /// <para>A service road -- the lane behind the shops, the aisle of a car park -- stays out,
    /// and so do tracks. Neither is painted in life.</para>
    /// </summary>
    public static bool IsMarked(RoadClass klass) => klass
        is RoadClass.Motorway or RoadClass.Trunk or RoadClass.Primary or RoadClass.Secondary
        or RoadClass.Tertiary or RoadClass.Minor;

    /// <summary>
    /// Where the carriageway ends and the pavement begins, in metres from the centreline.
    ///
    /// The figure to place anything that stands beside a road at: a pedestrian, a lamp post, a
    /// parked car. Taken from here rather than guessed, it agrees with the road as drawn;
    /// guessed separately, the thing stands in the outside lane.
    /// </summary>
    public double KerbMetres(RoadClass klass) => WidthMetres(klass) * 0.5 * _widthScale;

    /// <summary>
    /// The far edge of the pavement, in metres from the centreline: as far out as this draws
    /// anything for a road of this class. Where the buildings start, if they start anywhere.
    /// </summary>
    public double BuiltEdgeMetres(RoadClass klass) =>
        KerbMetres(klass) + (HasPavement(klass) ? PavementWidthMetres : 0);

    /// <summary>Asks for a redraw without changing anything, after the colours are edited in place.</summary>
    public void Refresh() => Changed?.Invoke();
}
