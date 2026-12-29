namespace TileRidge.Scene;

/// <summary>
/// Where the time went building the tiles, accumulated across every build since the last reset.
///
/// <para>Worth having separately from <c>FramePhases</c>: a tile is built off the frame, so none
/// of this appears in the frame timings at all — and in the browser, where there is one thread,
/// "off the frame" means a build runs as a single macrotask that blocks drawing completely.
/// Measured over New York with everything on, the browser spent over 100% of a 14-second sample
/// inside long tasks whose median was 579 ms, while the frame timings reported 9 ms. The numbers
/// here are what make that visible.</para>
///
/// <para>Ticks rather than milliseconds, and interlocked, because builds run concurrently on the
/// desktop. <see cref="BuildingTileLayer.BuildStatistics"/> turns them into a snapshot.</para>
/// </summary>
internal sealed class BuildCounters
{
    public long Builds;
    public long BuildingTicks, TreeTicks, RoadTicks, WaterTicks, TotalTicks;
    public long WorstTicks;

    public void Worst(long ticks)
    {
        // A plain compare-and-set loop: two builds finishing together must not lose the larger.
        long seen;
        while ((seen = Interlocked.Read(ref WorstTicks)) < ticks)
            if (Interlocked.CompareExchange(ref WorstTicks, ticks, seen) == seen) break;
    }
}

/// <summary>What the tile builds cost, in milliseconds, since the counters were last reset.</summary>
public readonly record struct BuildStats(
    int Builds, double BuildingsMs, double TreesMs, double RoadsMs, double WaterMs,
    double TotalMs, double WorstMs, long RoadGroundSamples = 0, int Rebuilds = 0)
{
    /// <summary>The mean cost of one build, which is what a browser frame has to wait for.</summary>
    public double MeanMs => Builds > 0 ? TotalMs / Builds : 0;

    public override string ToString() =>
        $"builds {Builds} ({Rebuilds} re) tot {TotalMs:F0}ms mean {MeanMs:F0} worst {WorstMs:F0} | " +
        $"bld {BuildingsMs:F0} tree {TreesMs:F0} road {RoadsMs:F0} water {WaterMs:F0} | " +
        $"road samples {RoadGroundSamples}";
}
