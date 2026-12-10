using Headroom.Core.Analysis;
using Headroom.Core.Frames;

namespace Headroom.Core.Benchmark;

public enum Outcome { Better, Worse, NoDifference, Inconclusive, Mixed }

/// <summary>One metric, baseline vs change. Delta and CI are in % (or absolute units when <see cref="DeltaIsPercent"/> is false).</summary>
public sealed record MetricComparison(
    string Name,
    string Unit,
    bool HigherIsBetter,
    double Baseline,
    double Change,
    double Delta,
    double CiLow,
    double CiHigh,
    bool DeltaIsPercent,
    Outcome Outcome,
    bool CountsTowardVerdict,
    string Note = "");

/// <summary>One recorded run: its frametimes (ms, in order) and sensor samples.</summary>
public sealed record RunData(string Label, IReadOnlyList<double> Frametimes, IReadOnlyList<SamplePoint> Samples)
{
    public static RunData From(string label, AnalysisInput input)
        => new(label, input.Frames.Select(f => f.FtMs).ToArray(), input.Samples);
}

public sealed record ComparisonResult(
    Outcome Overall,
    string Headline,
    IReadOnlyList<MetricComparison> Metrics,
    IReadOnlyList<string> Warnings,
    int BaselineRuns,
    int ChangeRuns,
    int BaselineFrames,
    int ChangeFrames);

/// <summary>
/// Compares baseline runs against change runs with a local block bootstrap
/// (Paparoditis &amp; Politis, 2002 — block bootstrap for non-stationary series).
///
/// Why blocks: consecutive frametimes are strongly correlated (a heavy scene lasts seconds, not one frame).
/// Resampling single frames would pretend there is far more independent evidence than there is and
/// produce falsely tight intervals.
///
/// Why local: a benchmark replays the same route, so second 10 is always the same heavy scene. Plain block
/// resampling shuffles heavy and light seconds freely and reports scene variation as if it were uncertainty
/// (falsely wide intervals). Here, the block at second k is only ever replaced by a block from seconds
/// k±<see cref="NeighbourBlocks"/> of any run on the same side — route structure stays fixed, and only genuine
/// run-to-run and moment-to-moment variation is resampled.
///
/// A result is only called Better/Worse when the 95% interval excludes zero AND the effect is big enough
/// to matter (the "practical floor"). Real-but-tiny effects are reported as no meaningful difference.
/// Deterministic for a given seed.
/// </summary>
public static class BenchmarkComparer
{
    public const int Iterations = 1000;
    public const double BlockMs = 1000;
    public const int NeighbourBlocks = 2;
    public const int MinFramesPerRun = 600;
    public const int FramesForReliablePointOneLow = 20_000;

    public const double AvgFloorPct = 2;
    public const double LowFloorPct = 3;
    public const double PointOneFloorPct = 5;
    public const double StutterFloorPerMin = 0.5;
    public const double StutterFloorFraction = 0.2; // or 20% of the baseline rate, whichever is larger

    private sealed record M(double AvgFps, double Low1, double Low01, double StuttersPerMin);

    public static ComparisonResult Compare(IReadOnlyList<RunData> baseline, IReadOnlyList<RunData> change, int seed = 1234)
    {
        var warnings = new List<string>();
        var a = baseline.Where(r => r.Frametimes.Count >= 2).ToList();
        var b = change.Where(r => r.Frametimes.Count >= 2).ToList();
        var aFrames = a.Sum(r => r.Frametimes.Count);
        var bFrames = b.Sum(r => r.Frametimes.Count);

        if (a.Count == 0 || b.Count == 0)
        {
            return new ComparisonResult(Outcome.Inconclusive,
                "Not enough frame data to compare — at least one side has no recorded frames.",
                [], ["Make sure the game is in front and actually rendering while recording."],
                baseline.Count, change.Count, aFrames, bFrames);
        }

        AddWarnings(a, b, warnings);

        var pooledA = a.SelectMany(r => r.Frametimes).ToArray();
        var pooledB = b.SelectMany(r => r.Frametimes).ToArray();
        var pointA = Measure(pooledA);
        var pointB = Measure(pooledB);

        var blocksA = a.Select(r => Blocks(r.Frametimes)).ToList();
        var blocksB = b.Select(r => Blocks(r.Frametimes)).ToList();
        var rng = new Random(seed);
        var dAvg = new double[Iterations];
        var dLow = new double[Iterations];
        var dLow01 = new double[Iterations];
        var dStut = new double[Iterations];
        var bufA = new List<double>(pooledA.Length + 512);
        var bufB = new List<double>(pooledB.Length + 512);

        for (var i = 0; i < Iterations; i++)
        {
            var ma = Measure(Resample(blocksA, rng, bufA));
            var mb = Measure(Resample(blocksB, rng, bufB));
            dAvg[i] = Pct(ma.AvgFps, mb.AvgFps);
            dLow[i] = Pct(ma.Low1, mb.Low1);
            dLow01[i] = Pct(ma.Low01, mb.Low01);
            dStut[i] = mb.StuttersPerMin - ma.StuttersPerMin;
        }

        var reliable01 = Math.Min(aFrames, bFrames) >= FramesForReliablePointOneLow;
        var metrics = new List<MetricComparison>
        {
            Metric("Average FPS", "fps", true, pointA.AvgFps, pointB.AvgFps, Pct(pointA.AvgFps, pointB.AvgFps), dAvg, true, AvgFloorPct, true),
            Metric("1% low FPS", "fps", true, pointA.Low1, pointB.Low1, Pct(pointA.Low1, pointB.Low1), dLow, true, LowFloorPct, true),
            Metric("0.1% low FPS", "fps", true, pointA.Low01, pointB.Low01, Pct(pointA.Low01, pointB.Low01), dLow01, true, PointOneFloorPct, false,
                reliable01 ? "" : $"Needs ~{FramesForReliablePointOneLow:N0} frames per side to be reliable; shown for reference only."),
            Metric("Stutters per minute", "/min", false, pointA.StuttersPerMin, pointB.StuttersPerMin,
                pointB.StuttersPerMin - pointA.StuttersPerMin, dStut, false,
                Math.Max(StutterFloorPerMin, pointA.StuttersPerMin * StutterFloorFraction), true),
        };

        var overall = Overall(metrics.Where(m => m.CountsTowardVerdict).Select(m => m.Outcome).ToList());
        return new ComparisonResult(overall, Headline(overall, metrics), metrics, warnings,
            baseline.Count, change.Count, aFrames, bFrames);
    }

    // ---- metrics ------------------------------------------------------------------------------

    private static M Measure(double[] frametimes)
    {
        var sorted = (double[])frametimes.Clone();
        Array.Sort(sorted);
        return MeasureSorted(sorted, frametimes.Sum());
    }

    private static M Measure(List<double> buf)
    {
        var arr = buf.ToArray();
        var sum = 0.0;
        foreach (var x in arr) sum += x;
        Array.Sort(arr);
        return MeasureSorted(arr, sum);
    }

    private static M MeasureSorted(double[] sorted, double sum)
    {
        var n = sorted.Length;
        var median = FrameStats.Percentile(sorted, 50);
        var threshold = FrameStats.StutterFactor * median;
        var firstAbove = UpperBound(sorted, threshold);
        var minutes = sum / 60_000.0;
        return new M(
            1000.0 * n / sum,
            1000.0 / FrameStats.Percentile(sorted, 99),
            1000.0 / FrameStats.Percentile(sorted, 99.9),
            minutes > 0 ? (n - firstAbove) / minutes : 0);
    }

    private static int UpperBound(double[] sorted, double value)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (sorted[mid] <= value) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private static double Pct(double from, double to) => from == 0 ? 0 : (to - from) / from * 100.0;

    // ---- bootstrap ----------------------------------------------------------------------------

    /// <summary>Splits one run into consecutive ~1 s blocks; block index ≈ seconds into the run.</summary>
    private static List<double[]> Blocks(IReadOnlyList<double> frametimes)
    {
        var blocks = new List<double[]>();
        var cur = new List<double>();
        double acc = 0;
        foreach (var ft in frametimes)
        {
            cur.Add(ft);
            acc += ft;
            if (acc >= BlockMs) { blocks.Add(cur.ToArray()); cur.Clear(); acc = 0; }
        }
        if (cur.Count > 0) blocks.Add(cur.ToArray());
        return blocks;
    }

    /// <summary>
    /// Builds one synthetic copy of a side: same number of runs, same length; block k of each run is drawn
    /// from positions k±NeighbourBlocks of a randomly chosen run of that side.
    /// </summary>
    private static List<double> Resample(List<List<double[]>> runs, Random rng, List<double> buf)
    {
        buf.Clear();
        foreach (var run in runs)
        {
            for (var k = 0; k < run.Count; k++)
            {
                var donor = runs[rng.Next(runs.Count)];
                var lo = Math.Max(0, Math.Min(k, donor.Count - 1) - NeighbourBlocks);
                var hi = Math.Min(donor.Count - 1, k + NeighbourBlocks);
                if (lo > hi) lo = hi;
                buf.AddRange(donor[rng.Next(lo, hi + 1)]);
            }
        }
        return buf;
    }

    // ---- verdicts -----------------------------------------------------------------------------

    private static MetricComparison Metric(string name, string unit, bool higherIsBetter, double baseVal, double changeVal,
        double delta, double[] boot, bool pct, double floor, bool counts, string note = "")
    {
        var sorted = (double[])boot.Clone();
        Array.Sort(sorted);
        var lo = FrameStats.Percentile(sorted, 2.5);
        var hi = FrameStats.Percentile(sorted, 97.5);
        return new MetricComparison(name, unit, higherIsBetter, baseVal, changeVal, delta, lo, hi, pct,
            Classify(delta, lo, hi, higherIsBetter, floor), counts, note);
    }

    /// <summary>Exposed for tests. Orients everything so that positive = good, then applies CI + practical floor.</summary>
    public static Outcome Classify(double delta, double ciLow, double ciHigh, bool higherIsBetter, double floor)
    {
        var g = higherIsBetter ? delta : -delta;
        var gLo = higherIsBetter ? ciLow : -ciHigh;
        var gHi = higherIsBetter ? ciHigh : -ciLow;

        if (gLo > 0 && g >= floor) return Outcome.Better;
        if (gHi < 0 && -g >= floor) return Outcome.Worse;
        if (gLo >= -floor && gHi <= floor) return Outcome.NoDifference;      // whole interval inside "doesn't matter"
        if ((gLo > 0 || gHi < 0) && Math.Abs(g) < floor) return Outcome.NoDifference; // real but negligible
        return Outcome.Inconclusive;
    }

    /// <summary>
    /// Any decisive metric can make the result Better / Worse / Mixed. "No difference" only needs the
    /// primary metrics (the first <paramref name="primaryCount"/>: average FPS and 1% lows) to agree — a noisy
    /// secondary metric such as stutter count shouldn't turn a clear "no difference" into "inconclusive".
    /// </summary>
    public static Outcome Overall(IReadOnlyList<Outcome> outcomes, int primaryCount = 2)
    {
        var better = outcomes.Contains(Outcome.Better);
        var worse = outcomes.Contains(Outcome.Worse);
        if (better && worse) return Outcome.Mixed;
        if (better) return Outcome.Better;
        if (worse) return Outcome.Worse;
        var primary = outcomes.Take(primaryCount).ToList();
        if (primary.Count > 0 && primary.All(o => o == Outcome.NoDifference)) return Outcome.NoDifference;
        return Outcome.Inconclusive;
    }

    public static string FormatDelta(MetricComparison m)
        => m.DeltaIsPercent ? $"{m.Delta:+0.0;-0.0;0.0}%" : $"{m.Delta:+0.0;-0.0;0.0}{m.Unit}";

    public static string FormatCi(MetricComparison m)
        => m.DeltaIsPercent ? $"{m.CiLow:+0.0;-0.0;0.0}% to {m.CiHigh:+0.0;-0.0;0.0}%" : $"{m.CiLow:+0.0;-0.0;0.0} to {m.CiHigh:+0.0;-0.0;0.0}{m.Unit}";

    private static string Headline(Outcome overall, IReadOnlyList<MetricComparison> metrics)
    {
        var avg = metrics[0];
        var low = metrics[1];
        var core = $"average FPS {FormatDelta(avg)}, 1% lows {FormatDelta(low)}";
        return overall switch
        {
            Outcome.Better => $"The change helped: {core}.",
            Outcome.Worse => $"The change made things worse: {core}.",
            Outcome.NoDifference => $"No meaningful difference ({core}) — within run-to-run noise. Not worth keeping for performance.",
            Outcome.Mixed => $"Mixed result: {string.Join(", ", metrics.Where(m => m.CountsTowardVerdict && m.Outcome == Outcome.Better).Select(m => m.Name + " better"))}; " +
                             $"{string.Join(", ", metrics.Where(m => m.CountsTowardVerdict && m.Outcome == Outcome.Worse).Select(m => m.Name + " worse"))}.",
            _ => $"Not enough evidence either way ({core}). Record more or longer runs per side.",
        };
    }

    private static void AddWarnings(List<RunData> a, List<RunData> b, List<string> warnings)
    {
        foreach (var r in a.Concat(b))
        {
            if (r.Samples.Any(s => s.OnAc == false))
                warnings.Add($"{r.Label} was recorded partly on battery — its numbers aren't comparable. Re-record it plugged in.");
            if (r.Frametimes.Count < MinFramesPerRun)
                warnings.Add($"{r.Label} has only {r.Frametimes.Count} frames — too short to be reliable.");
        }

        if (a.Count == 1 || b.Count == 1)
            warnings.Add("Only one run on at least one side, so run-to-run variation can't be measured. Two or more runs per side is much more trustworthy.");

        foreach (var (side, runs) in new[] { ("Baseline", a), ("With-change", b) })
        {
            if (runs.Count < 2) continue;
            var fps = runs.Select(r => 1000.0 * r.Frametimes.Count / r.Frametimes.Sum()).ToList();
            var spread = (fps.Max() - fps.Min()) / fps.Average() * 100;
            if (spread > 5)
                warnings.Add($"{side} runs differ from each other by {spread:F0}% in average FPS — the route or scene probably wasn't the same each time. Differences smaller than that aren't trustworthy.");
        }

        static double MeanTemp(IEnumerable<RunData> runs)
        {
            var t = runs.SelectMany(r => r.Samples).Select(s => s.GpuTempC).Where(x => !double.IsNaN(x)).ToList();
            return t.Count == 0 ? double.NaN : t.Average();
        }
        var ta = MeanTemp(a);
        var tb = MeanTemp(b);
        if (!double.IsNaN(ta) && !double.IsNaN(tb) && Math.Abs(ta - tb) >= 8)
            warnings.Add($"The GPU ran {Math.Abs(ta - tb):F0} °C {(tb > ta ? "hotter" : "cooler")} during the with-change runs. Heat lowers clocks, so part of the difference may be temperature. Warm the game up for a few minutes before benchmarking.");
    }
}
