using System.Globalization;
using Headroom.Core.Analysis;
using Headroom.Core.Benchmark;

namespace Headroom.Tests;

public class BenchmarkComparerTests
{
    /// <summary>
    /// A realistic run along a fixed route: scene load swings ±25% over ~25 s (same route → same phase),
    /// ±10% per-frame jitter, and rare 4× hitches. <paramref name="scale"/> multiplies frametimes (0.9 ≈ +11% FPS).
    /// </summary>
    internal static RunData Run(string label, int seed, double scale = 1.0, double seconds = 60,
        bool battery = false, double gpuTemp = 70, double baseFt = 10)
    {
        var rng = new Random(seed);
        var ft = new List<double>();
        double t = 0;
        while (t < seconds * 1000)
        {
            var scene = 1 + 0.25 * Math.Sin(t / 4000.0);
            var f = baseFt * scene * scale * (1 + (rng.NextDouble() - 0.5) * 0.2);
            if (rng.NextDouble() < 0.002) f *= 4;
            ft.Add(f);
            t += f;
        }
        var samples = Enumerable.Range(0, (int)(seconds * 2)).Select(i => new SamplePoint(
            i * 500, 40, 60, 8, 16, 95, gpuTemp, 50, 55, 2400, 3, 6, 0, 5, !battery)).ToList();
        return new RunData(label, ft, samples);
    }

    internal static string Dump(ComparisonResult r) => $"{r.Overall}: " + string.Join(" | ", r.Metrics.Select(m =>
        $"{m.Name} {m.Baseline:F2}->{m.Change:F2} d={m.Delta:F2} [{m.CiLow:F2},{m.CiHigh:F2}] {m.Outcome}"));

    [Fact]
    public void Same_route_same_settings_is_no_difference()
    {
        var r = BenchmarkComparer.Compare([Run("A1", 1), Run("A2", 2)], [Run("B1", 3), Run("B2", 4)]);
        Assert.True(r.Overall == Outcome.NoDifference, Dump(r));
        Assert.Contains("No meaningful difference", r.Headline);
    }

    [Fact]
    public void Noise_alone_does_not_produce_false_wins_or_losses()
    {
        var falseCalls = 0;
        for (var i = 0; i < 12; i++)
        {
            var r = BenchmarkComparer.Compare([Run("A1", 100 + i), Run("A2", 200 + i)], [Run("B1", 300 + i), Run("B2", 400 + i)], seed: i);
            if (r.Overall is Outcome.Better or Outcome.Worse or Outcome.Mixed) falseCalls++;
        }
        Assert.True(falseCalls <= 1, $"{falseCalls} of 12 identical comparisons were called a real difference");
    }

    [Fact]
    public void Ten_percent_faster_is_detected_with_an_interval_that_excludes_zero()
    {
        var r = BenchmarkComparer.Compare([Run("A1", 1), Run("A2", 2)], [Run("B1", 3, scale: 0.9), Run("B2", 4, scale: 0.9)]);
        Assert.Equal(Outcome.Better, r.Overall);
        var avg = r.Metrics[0];
        Assert.InRange(avg.Delta, 9, 13);
        Assert.True(avg.CiLow > 0, $"CI low {avg.CiLow}");
        Assert.True(avg.CiLow <= avg.Delta && avg.Delta <= avg.CiHigh);
    }

    [Fact]
    public void Ten_percent_slower_is_worse()
    {
        var r = BenchmarkComparer.Compare([Run("A1", 1), Run("A2", 2)], [Run("B1", 3, scale: 1.1), Run("B2", 4, scale: 1.1)]);
        Assert.Equal(Outcome.Worse, r.Overall);
        Assert.True(r.Metrics[0].CiHigh < 0);
    }

    [Fact]
    public void More_hitches_show_up_as_worse_stutters_even_when_average_is_flat()
    {
        RunData Hitchy(string label, int seed)
        {
            var b = Run(label, seed);
            var ft = b.Frametimes.Select((f, i) => i % 150 == 0 ? f * 5 : f).ToList();
            return b with { Frametimes = ft };
        }
        var r = BenchmarkComparer.Compare([Run("A1", 1), Run("A2", 2)], [Hitchy("B1", 3), Hitchy("B2", 4)]);
        var stutter = r.Metrics.Single(m => m.Name == "Stutters per minute");
        Assert.Equal(Outcome.Worse, stutter.Outcome);
        Assert.Contains(r.Overall, new[] { Outcome.Worse, Outcome.Mixed });
    }

    [Fact]
    public void Short_noisy_runs_with_a_small_shift_are_inconclusive_or_no_difference_never_a_win()
    {
        var r = BenchmarkComparer.Compare([Run("A1", 1, seconds: 8)], [Run("B1", 2, scale: 0.97, seconds: 8)]);
        Assert.DoesNotContain(r.Overall, new[] { Outcome.Better, Outcome.Worse });
        Assert.Contains(r.Warnings, w => w.Contains("Only one run"));
    }

    [Fact]
    public void Is_deterministic_for_a_seed()
    {
        var a = BenchmarkComparer.Compare([Run("A", 1)], [Run("B", 2, scale: 0.95)], seed: 7);
        var b = BenchmarkComparer.Compare([Run("A", 1)], [Run("B", 2, scale: 0.95)], seed: 7);
        Assert.Equal(a.Metrics[0].CiLow, b.Metrics[0].CiLow);
        Assert.Equal(a.Metrics[0].CiHigh, b.Metrics[0].CiHigh);
    }

    [Fact]
    public void Point_one_percent_low_is_excluded_from_verdict_on_short_runs()
    {
        var r = BenchmarkComparer.Compare([Run("A", 1)], [Run("B", 2)]);
        var m = r.Metrics.Single(x => x.Name == "0.1% low FPS");
        Assert.False(m.CountsTowardVerdict);
        Assert.Contains("reference only", m.Note);
    }

    [Fact]
    public void Warns_about_battery_inconsistent_runs_and_temperature()
    {
        var r = BenchmarkComparer.Compare(
            [Run("A1", 1), Run("A2", 2, scale: 1.2)],
            [Run("B1", 3, battery: true, gpuTemp: 85), Run("B2", 4, gpuTemp: 85)]);
        Assert.Contains(r.Warnings, w => w.Contains("battery"));
        Assert.Contains(r.Warnings, w => w.Contains("Baseline runs differ"));
        Assert.Contains(r.Warnings, w => w.Contains("hotter"));
    }

    [Fact]
    public void Empty_side_is_inconclusive_with_a_reason()
    {
        var r = BenchmarkComparer.Compare([Run("A", 1)], [new RunData("B", [], [])]);
        Assert.Equal(Outcome.Inconclusive, r.Overall);
        Assert.Empty(r.Metrics);
    }

    [Theory]
    [InlineData(10, 6, 14, true, 2, Outcome.Better)]
    [InlineData(-10, -14, -6, true, 2, Outcome.Worse)]
    [InlineData(-10, -14, -6, false, 2, Outcome.Better)]       // e.g. stutters went down
    [InlineData(0.5, -1, 1.8, true, 2, Outcome.NoDifference)]  // interval inside the floor
    [InlineData(1, 0.4, 1.6, true, 2, Outcome.NoDifference)]   // real but negligible
    [InlineData(3, -2, 8, true, 2, Outcome.Inconclusive)]      // could be anything
    public void Classify_applies_interval_and_practical_floor(double d, double lo, double hi, bool higherBetter, double floor, Outcome expected)
        => Assert.Equal(expected, BenchmarkComparer.Classify(d, lo, hi, higherBetter, floor));

    [Fact]
    public void Overall_combines_metrics()
    {
        Assert.Equal(Outcome.Mixed, BenchmarkComparer.Overall([Outcome.Better, Outcome.Worse]));
        Assert.Equal(Outcome.Better, BenchmarkComparer.Overall([Outcome.Better, Outcome.NoDifference, Outcome.Inconclusive]));
        Assert.Equal(Outcome.NoDifference, BenchmarkComparer.Overall([Outcome.NoDifference, Outcome.NoDifference]));
        Assert.Equal(Outcome.NoDifference, BenchmarkComparer.Overall([Outcome.NoDifference, Outcome.NoDifference, Outcome.Inconclusive]));
        Assert.Equal(Outcome.Inconclusive, BenchmarkComparer.Overall([Outcome.NoDifference, Outcome.Inconclusive]));
    }
}

public class BenchmarkSessionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "headroom-bench-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(1, "BC")]
    [InlineData(2, "BCCB")]
    [InlineData(3, "BCCBBC")]
    public void Schedule_is_abba_so_drift_cancels(int perSide, string expected)
    {
        var s = string.Concat(BenchmarkSession.Schedule(perSide).Select(x => x == Side.Baseline ? 'B' : 'C'));
        Assert.Equal(expected, s);
    }

    [Fact]
    public void Session_persists_progress_and_reloads()
    {
        var s = BenchmarkSession.Create(_root, "game", "Power mode", "power-mode-best-performance", null, 2, 60);
        Assert.Equal(4, s.Runs.Count);
        Assert.Equal(Side.Baseline, s.Next!.Side);

        s.RecordNext(@"C:\captures\a", 100, 70);
        var reloaded = BenchmarkSession.Load(s.Directory);

        Assert.Equal(Side.Change, reloaded.Next!.Side);
        Assert.Equal(1, reloaded.Next.Index);
        Assert.Equal(100, reloaded.Runs[0].AvgFps);
        Assert.True(reloaded.IsTweak);
        Assert.False(reloaded.IsComplete);
        Assert.Single(BenchmarkSession.List(_root));
    }

    [Fact]
    public void Completed_session_compares_saved_captures_end_to_end()
    {
        var s = BenchmarkSession.Create(_root, "game", "Manual: shadows high → medium", null, null, 1, 60);
        foreach (var run in s.Runs.ToList())
        {
            var data = BenchmarkComparerTests.Run(run.Label, run.Index + 1, scale: run.Side == Side.Change ? 0.85 : 1.0);
            var dir = WriteCapture($"cap{run.Index}", data);
            s.RecordNext(dir, null, null);
        }

        Assert.True(s.IsComplete);
        var result = s.Compare();

        Assert.Equal(Outcome.Better, result.Overall);
        Assert.True(File.Exists(Path.Combine(s.Directory, "result.json")));
    }

    private string WriteCapture(string name, RunData data)
    {
        var dir = Path.Combine(_root, "captures", name);
        Directory.CreateDirectory(dir);
        var inv = CultureInfo.InvariantCulture;
        double t = 0;
        var frames = new List<string> { "t_ms,frametime_ms" };
        foreach (var ft in data.Frametimes) { t += ft; frames.Add(string.Create(inv, $"{t:F3},{ft:F3}")); }
        File.WriteAllLines(Path.Combine(dir, "frames.csv"), frames);
        var sensors = new List<string> { "t_ms,gpu_temp_c,on_ac" };
        sensors.AddRange(data.Samples.Select(s => string.Create(inv, $"{s.TMs:F0},{s.GpuTempC:F0},{s.OnAc}")));
        File.WriteAllLines(Path.Combine(dir, "sensors.csv"), sensors);
        return dir;
    }
}
