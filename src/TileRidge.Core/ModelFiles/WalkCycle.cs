using System.Numerics;
using TileRidge.Scene;

namespace TileRidge.ModelFiles;

/// <summary>
/// A walk borrowed from a figure that has a skeleton, for use on figures that have none.
///
/// <para>Most of the human figures a model library hands out are a single static mesh: no joints,
/// no weights, nothing to pose. They are also the ones that look like people, because somebody
/// dressed them. The rigged ones tend to be test assets, and tend to look like test assets. This
/// reads the motion out of one and lends it to the others.</para>
///
/// <para>What is taken is the <em>shape of the gait</em> and nothing else - where each leg points
/// at each moment, and how far the hips rise and fall - so the figure it is lent to keeps its own
/// proportions, its own height and its own clothes. Nothing of the donor's geometry survives, and
/// nothing of its bone lengths: a short donor does not give a tall figure short steps.</para>
///
/// <para>The donor's own translation and scale channels are deliberately ignored. Carrying them
/// over would drag every joint back to the donor's skeleton, which is the one thing this is
/// trying not to do. Measured on CesiumMan: nineteen joints, all nineteen with a rotation channel
/// that varies, all nineteen with a scale channel that does not, and exactly one translation
/// channel that does - the hips, rising 67 mm over the cycle. Even that one is dropped: a
/// borrowed leg is a different length, so the rise that kept the donor's feet on the ground
/// lifts the borrower's off it. The rise is worked out from the legs instead, by putting the
/// lower foot on the pavement and letting the hips fall where they must.</para>
/// </summary>
public sealed class WalkCycle
{
    private readonly GltfRig _rig;
    private readonly GltfRig.Skin _skin;
    private readonly GltfRig.Clip? _clip;
    // Indices into the skin's joint list, deepest first: hip, knee, ankle, toe.
    private readonly int[] _left;
    private readonly int[] _right;
    private readonly Vector3[] _restLeft;
    private readonly Vector3[] _restRight;
    private readonly float _restHipUp;

    private WalkCycle(
        GltfRig rig, GltfRig.Skin skin, GltfRig.Clip? clip,
        int[] left, int[] right, Vector3[] restLeft, Vector3[] restRight,
        string? copyright, double footTravel)
    {
        _rig = rig;
        _skin = skin;
        _clip = clip;
        _left = left;
        _right = right;
        _restLeft = restLeft;
        _restRight = restRight;
        _restHipUp = restLeft[0].Z;
        DurationSeconds = clip?.Duration ?? 0;
        ClipName = clip?.Name;
        Copyright = copyright;
        FootTravelPerHeight = footTravel;
    }

    /// <summary>How long one time through the cycle takes.</summary>
    public double DurationSeconds { get; }

    /// <summary>What the donor called the clip.</summary>
    public string? ClipName { get; }

    /// <summary>The donor file's own <c>asset.copyright</c>, which is where a credit line lives.</summary>
    public string? Copyright { get; }

    /// <summary>
    /// How far the donor's foot travels fore and aft over one cycle, as a fraction of the donor's
    /// own hip height.
    ///
    /// Only useful through <see cref="StrideMetres"/>, which turns it into the ground a figure of
    /// a given height covers.
    /// </summary>
    public double FootTravelPerHeight { get; }

    /// <summary>
    /// How far one time through the cycle should carry a figure, in metres.
    ///
    /// <para>Measured from the donor rather than guessed, because the two have to agree or the
    /// feet skate: a figure moved faster than its cycle slides forwards, and one moved slower
    /// moonwalks. The foot's travel relative to the hips is one step, and a cycle is two of
    /// them.</para>
    ///
    /// <para>Against the hip rather than the whole figure, because that is what a step is in
    /// proportion to. Measuring against the hips and spending against the height is how this
    /// first gave a 1.8 m man a stride of 4.77 m.</para>
    /// </summary>
    public double StrideMetres(HumanoidMeasure figure)
    {
        ArgumentNullException.ThrowIfNull(figure);
        return StrideForHipHeight(figure.HipMetres);
    }

    /// <inheritdoc cref="StrideMetres"/>
    public double StrideForHipHeight(double hipMetres) => FootTravelPerHeight * hipMetres * 2;

    /// <summary>Reads a walk out of a rigged glTF or GLB file.</summary>
    /// <param name="path">The donor file.</param>
    /// <param name="clipName">Which clip to take, or null for the first.</param>
    public static WalkCycle FromFile(string path, string? clipName = null)
    {
        using var stream = File.OpenRead(path);
        return FromStream(stream, clipName);
    }

    /// <inheritdoc cref="FromFile"/>
    public static WalkCycle FromStream(Stream stream, string? clipName = null)
    {
        var rigged = GltfReader.ReadRigged(stream);
        var rig = rigged.Rig;
        if (rig is null || rig.Skins.Count == 0)
            throw new InvalidDataException(
                "The donor has no skeleton, so there is no walk in it to lend.");

        var skin = rig.Skins[0];
        GltfRig.Clip? clip = null;
        if (clipName is not null)
        {
            clip = rig.Clips.FirstOrDefault(c =>
                string.Equals(c.Name, clipName, StringComparison.OrdinalIgnoreCase));
            if (clip is null)
                throw new ArgumentException(
                    $"The donor has no clip called '{clipName}'. It has: "
                  + (rig.Clips.Count == 0 ? "none" : string.Join(", ", rig.Clips.Select(c => c.Name ?? "(unnamed)"))),
                    nameof(clipName));
        }
        else clip = rig.Clips.FirstOrDefault();

        // Where every joint rests, in this library's space rather than glTF's.
        var rest = ToModelSpace(rig.JointGlobals(skin, null, 0));
        var (left, right) = FindLegs(rest);

        var restLeft = left.Select(i => rest[i]).ToArray();
        var restRight = right.Select(i => rest[i]).ToArray();

        // How far the toes travel fore and aft over the cycle, which is a step. Sampled rather
        // than taken from two moments: a cycle's extremes are not at its ends.
        double travel = 0;
        if (clip is not null && clip.Duration > 0)
        {
            var (lo, hi) = (double.MaxValue, double.MinValue);
            for (var k = 0; k < 32; k++)
            {
                var at = ToModelSpace(rig.JointGlobals(skin, clip, clip.Duration * k / 32.0));
                var toe = at[left[^1]].Y;
                lo = Math.Min(lo, toe);
                hi = Math.Max(hi, toe);
            }
            var hipUp = restLeft[0].Z;
            travel = hipUp > 1e-4 ? (hi - lo) / hipUp : 0;
        }

        return new WalkCycle(rig, skin, clip, left, right, restLeft, restRight,
                             rigged.Copyright, travel);
    }

    /// <summary>
    /// Joint positions in metres, x east, y north, z up - the same space a model is imported
    /// into, so a direction read here can be applied there without a second conversion.
    ///
    /// glTF puts up on y and this library puts it on z, and the importer's own mapping is the
    /// one that has to be matched exactly. A sign out of place here is a figure that walks on
    /// its side, so it is taken from <see cref="ModelImport"/> rather than written out again.
    /// </summary>
    private static Vector3[] ToModelSpace(Matrix4x4[] globals)
    {
        var all = new Vector3[globals.Length];
        for (var i = 0; i < globals.Length; i++)
            all[i] = ModelImport.Upright(globals[i].Translation, ModelAxis.YUp);
        return all;
    }

    /// <summary>
    /// Picks the two leg chains out of a skeleton by where its joints rest, not by what they
    /// are called.
    ///
    /// <para>A leg joint is off to one side and is one of the ones nearest the floor. The spine
    /// is as low as the hips but sits on the centre line, and the arms are off to the side but
    /// are higher up than any of the legs, so taking the four lowest on each side gives the hip,
    /// knee, ankle and toe and nothing else. No naming convention is needed.</para>
    ///
    /// <para>Taking everything below a fraction of the skeleton's height was tried first and is
    /// wrong. The fraction has to be above the hip and below the hand, and on a figure with
    /// ordinary proportions - hip at about half the stature, hand at hip height - there is no
    /// such fraction. It appeared to work only because CesiumMan is short in the leg: its hips
    /// sit at 52 per cent of its skeleton against the 58 per cent of a figure built to human
    /// proportions, which a synthetic one promptly was, and its hips vanished.</para>
    ///
    /// <para>Checked against CesiumMan, whose joints are named helpfully enough to confirm the
    /// answer: this picks leg_joint_L_1, _L_2, _L_3 and _L_5 for the left and the matching four
    /// for the right, and leaves the five torso and neck joints and the six arm joints alone.</para>
    /// </summary>
    private static (int[] Left, int[] Right) FindLegs(Vector3[] rest)
    {
        if (rest.Length < 6)
            throw new InvalidDataException(
                $"The donor's skeleton has only {rest.Length} joints, too few to be a pair of legs.");

        var floor = rest.Min(p => p.Z);
        var top = rest.Max(p => p.Z);
        var span = top - floor;
        if (span <= 1e-4f)
            throw new InvalidDataException("The donor's skeleton is flat; it cannot be a figure.");

        var offCentre = span * 0.02f;

        // East is positive, and which side is which does not matter: a walk is symmetrical and
        // the two chains only have to be told apart, not labelled. Lowest first, because that is
        // the end the picking is done from.
        var a = Enumerable.Range(0, rest.Length)
            .Where(i => rest[i].X > offCentre).OrderBy(i => rest[i].Z).ToArray();
        var b = Enumerable.Range(0, rest.Length)
            .Where(i => rest[i].X < -offCentre).OrderBy(i => rest[i].Z).ToArray();

        if (a.Length < 3 || b.Length < 3)
            throw new InvalidDataException(
                $"The donor's skeleton does not have two sets of joints off the centre line "
              + $"(found {a.Length} and {b.Length}). Only a walking figure can lend a walk.");

        // Four is hip, knee, ankle and toe. More than that is a toe split into segments, and the
        // extra ones are past the end of anything a borrowed leg can use.
        var take = Math.Min(4, Math.Min(a.Length, b.Length));
        var left = Enumerable.Reverse(a[..take]).ToArray();      // hip first, toe last
        var right = Enumerable.Reverse(b[..take]).ToArray();

        // A leg reaches most of the way up a figure. Anything shorter than a quarter of the
        // skeleton is a foot split into joints, not a leg, and silently walking on it would give
        // a figure that twitched its toes and stood still.
        var reach = Math.Max(rest[left[0]].Z - rest[left[^1]].Z, rest[right[0]].Z - rest[right[^1]].Z);
        if (reach < span * 0.25f)
            throw new InvalidDataException(
                $"The lowest joints either side of the donor's skeleton span only "
              + $"{reach / span:P0} of it, which is a foot rather than a leg.");

        return (left, right);
    }

    /// <summary>
    /// What the legs are doing at a moment: a unit direction for each segment of each leg, and
    /// how far the hips have risen, as a fraction of the donor's own hip height.
    /// </summary>
    internal (Vector3[] Left, Vector3[] Right, float HipRise) Moment(double seconds)
    {
        var at = ToModelSpace(_rig.JointGlobals(_skin, _clip, seconds));
        var left = Directions(at, _left);
        var right = Directions(at, _right);
        var rise = _restHipUp > 1e-4f ? (at[_left[0]].Z - _restHipUp) / _restHipUp : 0f;
        return (left, right, rise);
    }

    /// <summary>The rest directions, which a borrowed leg is rotated away from.</summary>
    internal (Vector3[] Left, Vector3[] Right) RestDirections() =>
        (Spans(_restLeft), Spans(_restRight));

    internal int SegmentCount => _restLeft.Length - 1;

    private static Vector3[] Directions(Vector3[] at, int[] chain)
    {
        var dirs = new Vector3[chain.Length - 1];
        for (var i = 0; i < dirs.Length; i++)
        {
            var d = at[chain[i + 1]] - at[chain[i]];
            dirs[i] = d.LengthSquared() > 1e-12f ? Vector3.Normalize(d) : -Vector3.UnitZ;
        }
        return dirs;
    }

    private static Vector3[] Spans(Vector3[] chain)
    {
        var dirs = new Vector3[chain.Length - 1];
        for (var i = 0; i < dirs.Length; i++)
        {
            var d = chain[i + 1] - chain[i];
            dirs[i] = d.LengthSquared() > 1e-12f ? Vector3.Normalize(d) : -Vector3.UnitZ;
        }
        return dirs;
    }

    public override string ToString() =>
        $"walk '{ClipName ?? "(unnamed)"}': {DurationSeconds:F2}s, "
      + $"{SegmentCount} segments a leg, step {FootTravelPerHeight:F2} of hip height";
}
