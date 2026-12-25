using System.Numerics;
using TileRidge.Scene;

namespace TileRidge.ModelFiles;

/// <summary>
/// What a standing human figure measures, read off the mesh itself.
///
/// <para>Nothing in a model file says where a figure's knees are. These come from the shape of
/// the thing: a pair of legs is two lobes with a gap between them, and the gap closes at the
/// crotch, so scanning up the figure and watching the gap close finds it. Everything else is
/// placed relative to that and to the figure's own height, so a short figure gets short legs and
/// a tall one long ones without being told.</para>
/// </summary>
public sealed record HumanoidMeasure
{
    /// <summary>How tall it is, in metres.</summary>
    public required float HeightMetres { get; init; }

    /// <summary>The height the two legs stop being two legs, in metres above its feet.</summary>
    public required float CrotchMetres { get; init; }

    /// <summary>Where the leg turns, in metres above its feet.</summary>
    public required float HipMetres { get; init; }

    /// <inheritdoc cref="HipMetres"/>
    public required float KneeMetres { get; init; }

    /// <inheritdoc cref="HipMetres"/>
    public required float AnkleMetres { get; init; }

    /// <summary>How far a leg's centre is from the figure's own centre line, in metres.</summary>
    public required float LegSpreadMetres { get; init; }

    /// <summary>
    /// Which way the toes point, as a unit vector on the ground.
    ///
    /// Read from the sole rather than assumed, because a figure facing the wrong way walks
    /// backwards and nothing else about it looks wrong. A foot is longer in front of the ankle
    /// than behind it, so the lowest slice of the figure leans the way it faces.
    /// </summary>
    public required Vector2 Facing { get; init; }

    public override string ToString() =>
        $"{HeightMetres:F2} m tall, crotch {CrotchMetres:F2}, hip {HipMetres:F2}, "
      + $"knee {KneeMetres:F2}, ankle {AnkleMetres:F2}, legs {LegSpreadMetres:F2} apart, "
      + $"facing {Facing.X:+0.00;-0.00} east {Facing.Y:+0.00;-0.00} north";
}

/// <summary>
/// Fits a leg rig to a static figure and bends it, so a mesh with no skeleton can be lent one.
/// </summary>
internal static class HumanoidWalk
{
    /// <summary>
    /// How much of the figure, as a fraction of its height, the leg fades into the body over.
    ///
    /// Wide on purpose. The thing that makes a borrowed rig look wrong is not a leg in slightly
    /// the wrong place, it is a seam: a band of vertices that swing while the ones next to them
    /// stand still. Fading over a tenth of the figure's height puts the whole hip into the
    /// transition, which bulges a little and tears not at all.
    /// </summary>
    private const float Blend = 0.055f;

    /// <summary>Measures a figure, in the model space a <see cref="ModelMesh"/> is already in.</summary>
    public static HumanoidMeasure Measure(ModelMesh figure)
    {
        var points = Points(figure);
        if (points.Count < 64)
            throw new InvalidDataException(
                $"A figure of {points.Count} vertices is too coarse to fit a walk to.");

        var floor = figure.Min.Z;
        var height = figure.Max.Z - floor;
        if (height <= 0.2f)
            throw new InvalidDataException(
                $"This model is {height:F2} m tall, which is not a person.");

        // Where the gap between the legs closes. Scanned from the shins up: at the shins there
        // are plainly two of them, and somewhere below the waist there is one body.
        var gapAtShin = GapAt(points, floor, height, 0.20f);
        var crotch = height * 0.42f;
        if (gapAtShin > height * 0.01f)
        {
            // The last slice still showing daylight between the legs.
            for (var t = 0.20f; t <= 0.52f; t += 0.01f)
            {
                if (GapAt(points, floor, height, t) < height * 0.012f) break;
                crotch = height * t;
            }
        }
        crotch = Math.Clamp(crotch, height * 0.33f, height * 0.50f);

        // The leg turns a little above where the legs part: the top of the thigh swings too, and
        // a figure hinged at the crotch itself bends where nobody bends.
        var hip = crotch + height * 0.045f;
        var ankle = height * 0.055f;
        // Halfway down the leg, which on a person is the knee to within a centimetre or two and
        // needs no number of its own. Measuring the narrowest point of the leg instead was tried
        // and gave the same answer either side of the kneecap.
        var knee = (hip + ankle) * 0.5f;

        // How far apart the legs stand, taken at the shins where they are plainly separate.
        var shinBand = Band(points, floor + height * 0.20f, height * 0.02f);
        var spread = shinBand.Count > 0
            ? shinBand.Where(p => p.X > 0).DefaultIfEmpty(Vector3.Zero).Average(p => p.X)
            : height * 0.07f;
        if (spread <= 1e-3f) spread = height * 0.07f;

        return new HumanoidMeasure
        {
            HeightMetres = height,
            CrotchMetres = crotch,
            HipMetres = hip,
            KneeMetres = knee,
            AnkleMetres = ankle,
            LegSpreadMetres = spread,
            Facing = FacingOf(points, floor, height),
        };
    }

    /// <summary>
    /// Bends a figure into one moment of a walk.
    ///
    /// <para>Every vertex belongs to the body, to a thigh, to a shin or to a foot, by smooth
    /// degrees rather than outright, and is carried by a blend of those four frames. Arms and
    /// head go with the body: these figures stand with their arms against their sides and there
    /// is no gap to find an arm by, so an arm picked out by guesswork would be a tear across the
    /// chest. What the upper body does instead is rise and fall with the hips and turn a few
    /// degrees against the stride, which is what carries an arm in a real walk anyway.</para>
    /// </summary>
    public static ModelMesh Pose(ModelMesh figure, HumanoidMeasure m, WalkCycle walk, double seconds)
    {
        var (left, right, _) = walk.Moment(seconds);
        var (restLeft, restRight) = walk.RestDirections();

        var floor = figure.Min.Z;

        // Across the stride: the hips turn towards whichever foot is forward. Read from the feet
        // rather than from a joint of the donor's, so a skeleton with no spine still gives one.
        var lead = Vector3.Dot(Ahead(left), new Vector3(m.Facing.X, m.Facing.Y, 0))
                 - Vector3.Dot(Ahead(right), new Vector3(m.Facing.X, m.Facing.Y, 0));
        var twist = (float)(lead * 0.09);          // radians; about four degrees at full stride

        var pelvis = new Vector3(0, 0, floor + m.HipMetres);
        var body =
            Matrix4x4.CreateTranslation(-pelvis)
            * Matrix4x4.CreateRotationZ(twist)
            * Matrix4x4.CreateTranslation(pelvis);

        var legL = Chain(m, +1, restLeft, left, floor);
        var legR = Chain(m, -1, restRight, right, floor);

        var parts = new List<ModelPart>(figure.Parts.Count);
        var lo = new Vector3(float.MaxValue);
        var hi = new Vector3(float.MinValue);
        foreach (var part in figure.Parts)
        {
            var src = part.Vertices;
            var dst = new float[src.Length];
            System.Array.Copy(src, dst, src.Length);
            var stride = MeshBuilder.Stride;
            for (var v = 0; v + stride <= src.Length; v += stride)
            {
                var p = new Vector3(src[v], src[v + 1], src[v + 2]);
                var n = new Vector3(src[v + 3], src[v + 4], src[v + 5]);
                var w = Weights(p, m, floor);

                var mat = Scale(body, w.Body);
                Add(ref mat, legL[0], w.LeftThigh);
                Add(ref mat, legL[1], w.LeftShin);
                Add(ref mat, legL[2], w.LeftFoot);
                Add(ref mat, legR[0], w.RightThigh);
                Add(ref mat, legR[1], w.RightShin);
                Add(ref mat, legR[2], w.RightFoot);

                var moved = Vector3.Transform(p, mat);
                var turned = Vector3.TransformNormal(n, mat);
                if (turned.LengthSquared() > 1e-12f) turned = Vector3.Normalize(turned);
                dst[v] = moved.X; dst[v + 1] = moved.Y; dst[v + 2] = moved.Z;
                dst[v + 3] = turned.X; dst[v + 4] = turned.Y; dst[v + 5] = turned.Z;
                lo = Vector3.Min(lo, moved);
                hi = Vector3.Max(hi, moved);
            }
            parts.Add(new ModelPart
            {
                Vertices = dst,
                Indices = part.Indices,
                Colour = part.Colour,
                MaterialName = part.MaterialName,
            });
        }

        // Put the lower foot back on the pavement.
        //
        // This is where the rise and fall of the hips comes from, and it is why the donor's own
        // hip channel is thrown away: borrowed legs are a different length, so a rise copied
        // across lifts a figure off the ground at one moment and buries it at the next. Measured
        // before this was done, with the donor's rise scaled across: the lowest point of a pose
        // wandered between 36 mm underground and 57 mm above the kerb. Hanging the figure off
        // whichever foot is lower costs one pass over the positions and cannot be wrong, because
        // in a walk one foot is always down.
        var drop = floor - lo.Z;
        if (Math.Abs(drop) > 1e-6f)
        {
            var stride = MeshBuilder.Stride;
            foreach (var part in parts)
                for (var v = 2; v < part.Vertices.Length; v += stride)
                    part.Vertices[v] += drop;
            lo.Z += drop;
            hi.Z += drop;
        }

        return new ModelMesh
        {
            Parts = parts,
            Min = lo,
            Max = hi,
            Name = figure.Name,
            Copyright = figure.Copyright,
            AppliedScale = figure.AppliedScale,
        };
    }

    /// <summary>The three matrices of one leg: thigh, shin and foot.</summary>
    private static Matrix4x4[] Chain(
        HumanoidMeasure m, float side, Vector3[] rest, Vector3[] posed, float floor)
    {
        var spread = m.LegSpreadMetres * side;
        var hip = new Vector3(spread, 0, floor + m.HipMetres);
        var knee = new Vector3(spread, 0, floor + m.KneeMetres);
        var ankle = new Vector3(spread, 0, floor + m.AnkleMetres);
        var pivots = new[] { hip, knee, ankle };
        var lengths = new[] { m.HipMetres - m.KneeMetres, m.KneeMetres - m.AnkleMetres, m.AnkleMetres };

        // The donor may have fewer segments than a leg has joints here, in which case the last
        // of its directions is reused: a toe that does not move is better than a foot that does
        // not exist.
        Vector3 Dir(Vector3[] d, int i) => d.Length == 0 ? -Vector3.UnitZ : d[Math.Min(i, d.Length - 1)];

        // What is taken from the donor is how far each segment has turned from its own rest, not
        // where it ended up pointing.
        //
        // The two are not the same and it matters. A donor rests with its knees a little bent
        // and its toes a little pointed - CesiumMan's resting thigh leans 10 degrees forward and
        // its foot hangs 26 degrees down - while a figure that has been standing still in a
        // model library rests straight. Handing over the donor's absolute directions would stand
        // every borrower permanently on its toes with its knees bent. Handing over the change
        // keeps the borrower's own rest and gives it the donor's motion, which is the whole
        // point of borrowing one.
        var frames = new Matrix4x4[3];
        var carried = Vector3.Zero;
        var standing = -Vector3.UnitZ;              // every segment of the fitted leg hangs down
        for (var i = 0; i < 3; i++)
        {
            var turn = Between(Dir(rest, i), Dir(posed, i));
            frames[i] =
                Matrix4x4.CreateTranslation(-pivots[i])
                * turn
                * Matrix4x4.CreateTranslation(pivots[i] + carried);
            // Where this segment's far end has ended up becomes the next one's pivot, so the
            // shin hangs off the knee rather than off the figure's rest pose. Taken through the
            // same turn the vertices went through, or the bones and the meat disagree and the
            // leg smears between them.
            var end = pivots[i] + carried + Vector3.TransformNormal(standing, turn) * lengths[i];
            carried = end - pivots[Math.Min(i + 1, 2)];
        }
        return frames;
    }

    /// <summary>The rotation that takes one direction to another, about their common axis.</summary>
    private static Matrix4x4 Between(Vector3 from, Vector3 to)
    {
        var d = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);
        if (d > 0.99999f) return Matrix4x4.Identity;
        var axis = Vector3.Cross(from, to);
        if (axis.LengthSquared() < 1e-12f)
        {
            // Turned right round. Any perpendicular axis will do; this picks one that exists.
            axis = Math.Abs(from.Z) < 0.9f ? Vector3.Cross(from, Vector3.UnitZ)
                                           : Vector3.Cross(from, Vector3.UnitX);
        }
        return Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(d));
    }

    private readonly record struct Share(
        float Body, float LeftThigh, float LeftShin, float LeftFoot,
        float RightThigh, float RightShin, float RightFoot);

    /// <summary>
    /// How much of each frame carries a vertex. The shares always sum to one, and every vertex
    /// has at least one, so nothing is left behind and nothing is counted twice.
    /// </summary>
    private static Share Weights(Vector3 p, HumanoidMeasure m, float floor)
    {
        var h = m.HeightMetres;
        var z = p.Z - floor;

        // Leg below, body above, blended across the crotch.
        var leg = Fade(z, m.CrotchMetres + h * Blend, m.CrotchMetres - h * Blend);
        if (leg <= 0) return new Share(1, 0, 0, 0, 0, 0, 0);

        // Which leg. The blend band is narrow because the legs really are two things, and it is
        // only the inner faces of the thighs that need to be shared at all.
        var sideBand = m.LegSpreadMetres * 0.6f;
        var east = Fade(p.X, -sideBand, sideBand);         // 1 for east of centre

        // Thigh, shin and foot, by height, each fading into the next.
        var band = h * 0.035f;
        var belowKnee = Fade(z, m.KneeMetres + band, m.KneeMetres - band);
        var belowAnkle = Fade(z, m.AnkleMetres + band * 0.6f, m.AnkleMetres - band * 0.6f);
        var thigh = 1 - belowKnee;
        var shin = Math.Max(0, belowKnee - belowAnkle);
        var foot = belowAnkle;

        return new Share(
            1 - leg,
            leg * east * thigh, leg * east * shin, leg * east * foot,
            leg * (1 - east) * thigh, leg * (1 - east) * shin, leg * (1 - east) * foot);
    }

    /// <summary>Smooth between two bounds: 1 at <paramref name="one"/>, 0 at <paramref name="zero"/>.</summary>
    private static float Fade(float v, float zero, float one)
    {
        if (Math.Abs(one - zero) < 1e-6f) return v >= one ? 1 : 0;
        var t = Math.Clamp((v - zero) / (one - zero), 0f, 1f);
        return t * t * (3 - 2 * t);
    }

    private static Matrix4x4 Scale(Matrix4x4 m, float w)
    {
        if (w == 1) return m;
        return new Matrix4x4(
            m.M11 * w, m.M12 * w, m.M13 * w, m.M14 * w,
            m.M21 * w, m.M22 * w, m.M23 * w, m.M24 * w,
            m.M31 * w, m.M32 * w, m.M33 * w, m.M34 * w,
            m.M41 * w, m.M42 * w, m.M43 * w, m.M44 * w);
    }

    private static void Add(ref Matrix4x4 into, Matrix4x4 m, float w)
    {
        if (w <= 0) return;
        into.M11 += m.M11 * w; into.M12 += m.M12 * w; into.M13 += m.M13 * w; into.M14 += m.M14 * w;
        into.M21 += m.M21 * w; into.M22 += m.M22 * w; into.M23 += m.M23 * w; into.M24 += m.M24 * w;
        into.M31 += m.M31 * w; into.M32 += m.M32 * w; into.M33 += m.M33 * w; into.M34 += m.M34 * w;
        into.M41 += m.M41 * w; into.M42 += m.M42 * w; into.M43 += m.M43 * w; into.M44 += m.M44 * w;
    }

    /// <summary>Where a leg's foot has got to, for reading which one is in front.</summary>
    private static Vector3 Ahead(Vector3[] dirs)
    {
        var at = Vector3.Zero;
        foreach (var d in dirs) at += d;
        return at;
    }

    private static List<Vector3> Points(ModelMesh figure)
    {
        var all = new List<Vector3>(figure.VertexCount);
        var stride = MeshBuilder.Stride;
        foreach (var part in figure.Parts)
            for (var v = 0; v + stride <= part.Vertices.Length; v += stride)
                all.Add(new Vector3(part.Vertices[v], part.Vertices[v + 1], part.Vertices[v + 2]));
        return all;
    }

    private static List<Vector3> Band(List<Vector3> points, float z, float half)
    {
        var band = new List<Vector3>();
        foreach (var p in points) if (Math.Abs(p.Z - z) <= half) band.Add(p);
        return band;
    }

    /// <summary>The widest daylight across the centre line at a height, in metres.</summary>
    private static float GapAt(List<Vector3> points, float floor, float height, float fraction)
    {
        var band = Band(points, floor + height * fraction, height * 0.012f);
        if (band.Count < 8) return 0;
        var xs = band.Select(p => p.X).OrderBy(x => x).ToArray();
        var gap = 0f;
        for (var i = 0; i + 1 < xs.Length; i++)
            if (xs[i] <= 0 && xs[i + 1] >= 0) gap = Math.Max(gap, xs[i + 1] - xs[i]);
        return gap;
    }

    /// <summary>
    /// Which way the figure faces, from the shape of its soles.
    ///
    /// The sole of a foot reaches further forward of the ankle than behind it, so the mean of the
    /// lowest slice sits forward of the figure's own centre. Measured on all three of the figures
    /// this was written for and on the donor, and all four agree with the importer's own rule
    /// that a model's front ends up facing north.
    /// </summary>
    private static Vector2 FacingOf(List<Vector3> points, float floor, float height)
    {
        var sole = Band(points, floor + height * 0.02f, height * 0.02f);
        if (sole.Count < 8) return new Vector2(0, 1);
        var centre = points.Average(p => p.Y);
        var toe = sole.Average(p => p.Y);
        var lean = toe - centre;
        return Math.Abs(lean) < height * 0.002f ? new Vector2(0, 1)
             : new Vector2(0, Math.Sign(lean));
    }
}
