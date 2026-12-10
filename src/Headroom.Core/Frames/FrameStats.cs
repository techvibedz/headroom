namespace Headroom.Core.Frames;

public sealed record FrameStatsResult(
    int Frames,
    double AvgFps,
    double OnePercentLowFps,
    double PointOnePercentLowFps,
    double MedianMs,
    double P99Ms,
    double MaxMs,
    int Stutters);

public static class FrameStats
{
    /// <summary>A frame counts as a stutter when it takes more than this multiple of the median frametime.</summary>
    public const double StutterFactor = 2.0;

    /// <summary>
    /// Avg FPS = 1000 / mean frametime (equivalent to frames ÷ elapsed time).
    /// 1% / 0.1% lows = 1000 / 99th / 99.9th percentile frametime.
    /// </summary>
    public static FrameStatsResult? Compute(IReadOnlyList<double> frametimesMs)
    {
        if (frametimesMs.Count < 2) return null;

        var sorted = frametimesMs.ToArray();
        Array.Sort(sorted);

        var mean = sorted.Average();
        var median = Percentile(sorted, 50);
        var p99 = Percentile(sorted, 99);
        var p999 = Percentile(sorted, 99.9);
        var stutters = frametimesMs.Count(f => f > StutterFactor * median);

        return new FrameStatsResult(
            sorted.Length,
            1000.0 / mean,
            1000.0 / p99,
            1000.0 / p999,
            median,
            p99,
            sorted[^1],
            stutters);
    }

    /// <summary>Linear-interpolated percentile of an ascending-sorted array.</summary>
    public static double Percentile(double[] sorted, double percentile)
    {
        if (sorted.Length == 0) return double.NaN;
        if (sorted.Length == 1) return sorted[0];
        var rank = Math.Clamp(percentile, 0, 100) / 100.0 * (sorted.Length - 1);
        var lo = (int)Math.Floor(rank);
        var hi = (int)Math.Ceiling(rank);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo);
    }
}
