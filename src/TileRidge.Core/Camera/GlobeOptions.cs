namespace TileRidge.Camera;

/// <summary>
/// Whether the ground curves onto a sphere as the camera pulls away from it.
///
/// Off by default, and worth saying why it can be: a flat Web Mercator plane is the right answer
/// for every view a map is normally used at. The curve only starts to matter once a view is wide
/// enough that the projection's own distortion is visible - Greenland the size of Africa - and by
/// then nothing else the renderer draws is on screen anyway. Buildings stop at 12 metres a pixel,
/// roads at 0.8; the morph here begins at <see cref="StartResolution"/>, two orders of magnitude
/// coarser, so the globe and the city never have to coexist.
///
/// <para>The tiles themselves need no reprojection. A Web Mercator tile covers an exact box of
/// longitude and latitude, which is exactly what a quad on a sphere covers, so the pyramid that
/// already exists wraps onto the globe unchanged. What the warp costs is one tanh, one cosh and
/// a sin/cos pair per vertex.</para>
///
/// <para>Mercator has no poles - y runs to infinity at ninety degrees and the pyramid stops at
/// 85.051 - so the sphere is left open at both ends and nothing here closes it. Each hole is a
/// cap of about five degrees, 0.19 percent of the sphere by area. It is not invisible: in the
/// view the backend comparison draws, the whole globe from over London, it is a dark blue-grey
/// ellipse 38 by 25 pixels in a disc 371 across - 0.7 percent of the planet, near the top limb,
/// and the tile skirts rather than the background showing through. Filling it would mean
/// geometry with no imagery behind it, written three times, to cover two places the pyramid
/// does not claim to reach - so it is measured and documented here rather than papered over,
/// and a view of a pole is the one view where the globe is visibly incomplete.</para>
/// </summary>
public sealed class GlobeOptions
{
    /// <summary>Whether to curve the ground at all. Off leaves every frame exactly as it was.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The resolution, in <i>ground</i> metres a pixel, at which the ground is still perfectly flat.
    ///
    /// Zoomed in from here nothing changes, which is the point: the default is over a hundred
    /// times coarser than the resolution at which building tiles start, so no close-range work
    /// ever meets a curved vertex.
    ///
    /// <para>Ground rather than projected, and the difference is not academic. Mercator inflates
    /// by sec(latitude), which is 11.5 at the top of the pyramid, so a camera over Svalbard at a
    /// projected 17 km a pixel is looking at a 1,400 km patch of the Arctic and not at the
    /// planet. Measured in projected metres the globe would unroll there while the view was
    /// still regional - and the sphere, whose radius carries the same stretch, would be eleven
    /// times too wide for the frame.</para>
    /// </summary>
    public double StartResolution { get; set; } = 2000.0;

    /// <summary>
    /// The resolution at which the ground is a full sphere.
    ///
    /// Between this and <see cref="StartResolution"/> the two are mixed. The gap is deliberately
    /// about two zoom levels wide: the mismatch between the plane and the sphere grows with the
    /// square of the distance from the view centre, so a hard switch at any single resolution
    /// jumps visibly at the edges of the frame, while a blend spread over a couple of levels
    /// reads as the horizon rolling over.
    /// </summary>
    public double FullResolution { get; set; } = 8000.0;

    /// <summary>The earth's radius in metres, as Web Mercator uses it: a sphere, not an ellipsoid.</summary>
    public const double EarthRadiusMetres = 6378137.0;

    /// <summary>
    /// Whether the camera levels itself as the ground rolls up, so the planet is seen from
    /// straight on and sits in the middle of the frame.
    ///
    /// <para>On by default, because a tilted camera over a sphere is not a view of a planet: the
    /// globe slides to one side of the frame, its near limb runs off the bottom edge, and the
    /// axis leans. The tilt is not thrown away - <see cref="TileRidge.Camera.MapCamera.Pitch"/>
    /// keeps it and the view returns to it on the way back in - only
    /// <see cref="TileRidge.Camera.MapCamera.EffectivePitch"/> gives it up, and it does so
    /// smoothly across the same two zoom levels the warp itself runs over.</para>
    ///
    /// <para>Turn it off to look at a tilted globe deliberately: an oblique planet with its limb
    /// against space is a fine shot, and the backend comparison wants that frame too.</para>
    /// </summary>
    public bool LevelTheView { get; set; } = true;

    /// <summary>
    /// What fills the hole at each pole, as red, green and blue in 0..1.
    ///
    /// Web Mercator stops at 85.051 degrees, so a globe built from its tiles is open at both
    /// ends -- 0.19% of the sphere, and conspicuous, because a hole in a planet reads as a
    /// drawing error rather than as geography. The warp closes the geometry by pulling
    /// Mercator's edge onto the axis, and this colour goes over the join.
    ///
    /// Pale ice by default, which is what is actually there: sea ice at one end and a continent
    /// of it at the other. Set it to suit a basemap that is not photographic -- a dark
    /// cartographic style wants something much darker, or the caps read as two lamps. It is flat
    /// on purpose: a colour that followed the imagery underneath would reproduce the very
    /// streaking it exists to cover, which is what the first attempt did.
    /// </summary>
    public (float R, float G, float B) CapColour { get; set; } = (0.66f, 0.73f, 0.81f);

    /// <summary>
    /// How much of the camera's tilt has been given up at a given ground resolution: 0 none,
    /// 1 fully levelled. Zero whenever <see cref="LevelTheView"/> is off.
    ///
    /// <para>A ramp in the <i>logarithm</i> of the resolution, where <see cref="BlendAt"/> is a
    /// ramp in the resolution itself, and that is not a detail. The control is a wheel, whose
    /// notches are a constant ratio - 1.3 on every host here - so the band is about five notches
    /// wide however it is measured, and what a person feels is how much the tilt moves per
    /// notch. Measured from 60 degrees across those notches: a ramp in the resolution gives a
    /// worst step of 17.1 degrees, smoothstepped 19.4, and this one 11.4 - the same on every
    /// notch, because even steps in the resolution's logarithm are even steps on the wheel. The
    /// smooth-looking curve is the worst of the three here; its flat ends are spent inside a
    /// single notch where nobody can see them.</para>
    /// </summary>
    public double LevellingAt(double groundResolution)
    {
        if (!Enabled || !LevelTheView) return 0.0;
        var start = StartResolution;
        var full = FullResolution;
        // A band that is degenerate or starts at zero has no logarithm to ramp through; fall
        // back to the warp's own switch so the two cannot disagree about which side we are on.
        if (full <= start || start <= 0 || !double.IsFinite(groundResolution)) return BlendAt(groundResolution);
        var t = Math.Log(groundResolution / start) / Math.Log(full / start);
        return t <= 0.0 ? 0.0 : t >= 1.0 ? 1.0 : t;
    }

    /// <summary>
    /// How far the warp has run at a given ground resolution: 0 flat, 1 sphere.
    ///
    /// The argument is metres of <i>ground</i> a pixel - a camera's projected resolution divided
    /// by the Mercator stretch at its centre - for the reason <see cref="StartResolution"/> gives.
    ///
    /// Returns 0 whenever the globe is off, so a caller can push the result straight into the
    /// frame uniforms without testing <see cref="Enabled"/> as well.
    /// </summary>
    public double BlendAt(double groundResolution)
    {
        var resolution = groundResolution;
        if (!Enabled) return 0.0;
        var start = StartResolution;
        var full = FullResolution;
        if (full <= start) return resolution >= full ? 1.0 : 0.0;
        var t = (resolution - start) / (full - start);
        return t <= 0.0 ? 0.0 : t >= 1.0 ? 1.0 : t;
    }
}
