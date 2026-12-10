using Headroom.Core.Analysis;
using Headroom.Core.Frames;
using Headroom.Core.Gpu;

namespace Headroom.Tests;

public class BottleneckAnalyzerTests
{
    private static readonly SystemContext Laptop = new(IsLaptop: true, SingleChannelRam: false, DisplayHz: 144);
    private static readonly SystemContext Desktop = new(IsLaptop: false, SingleChannelRam: false, DisplayHz: 144);

    /// <summary>40 samples at 2 Hz (20 s). Override fields per sample index.</summary>
    private static List<SamplePoint> Samples(Func<int, SamplePoint, SamplePoint>? tweak = null, int n = 40)
    {
        var list = new List<SamplePoint>();
        for (var i = 0; i < n; i++)
        {
            var s = new SamplePoint(
                TMs: i * 500, CpuPct: 40, BusiestThreadPct: 60, RamUsedGb: 8, RamTotalGb: 16,
                GpuPct: 70, GpuTempC: 70, GpuPowerW: 40, GpuPowerLimitW: 80, GpuCoreMhz: 2400,
                VramUsedGb: 3, VramTotalGb: 6, GpuLimitBits: 0, DiskBusyPct: 5, OnAc: true);
            list.Add(tweak?.Invoke(i, s) ?? s);
        }
        return list;
    }

    /// <summary>Frames spanning 20 s at a target frametime, with optional jitter and stutters.</summary>
    private static List<FramePoint> Frames(double ftMs, double jitter = 0.3, Func<int, double, double>? tweak = null)
    {
        var list = new List<FramePoint>();
        var rng = new Random(42);
        double t = 0;
        for (var i = 0; t < 20_000; i++)
        {
            var ft = ftMs * (1 + (rng.NextDouble() - 0.5) * jitter);
            ft = tweak?.Invoke(i, ft) ?? ft;
            t += ft;
            list.Add(new FramePoint(t, ft));
        }
        return list;
    }

    private static Diagnosis Run(List<SamplePoint> s, List<FramePoint>? f = null, SystemContext? ctx = null)
        => BottleneckAnalyzer.Analyze(new AnalysisInput("game", f ?? [], s, ctx ?? Desktop));

    [Fact]
    public void Gpu_pinned_is_gpu_bound()
    {
        var d = Run(Samples((_, s) => s with { GpuPct = 99 }), Frames(14));
        Assert.Equal(BottleneckKind.Gpu, d.Primary!.Kind);
        Assert.True(d.Primary.Confidence >= 0.9);
        Assert.DoesNotContain(d.Verdicts, v => v.Kind is BottleneckKind.CpuSingleThread or BottleneckKind.CpuAllCores);
    }

    [Fact]
    public void Pinned_thread_with_idle_gpu_is_single_thread_cpu_bound()
    {
        var d = Run(Samples((_, s) => s with { BusiestThreadPct = 98, CpuPct = 35, GpuPct = 55 }), Frames(14));
        Assert.Equal(BottleneckKind.CpuSingleThread, d.Primary!.Kind);
        Assert.True(d.Primary.Confidence >= 0.9);
    }

    [Fact]
    public void All_cores_busy_is_all_core_cpu_bound()
    {
        var d = Run(Samples((_, s) => s with { BusiestThreadPct = 100, CpuPct = 96, GpuPct = 60 }), Frames(14));
        Assert.Equal(BottleneckKind.CpuAllCores, d.Primary!.Kind);
    }

    [Fact]
    public void Single_channel_ram_is_called_out_when_cpu_bound()
    {
        var ctx = Desktop with { SingleChannelRam = true };
        var d = Run(Samples((_, s) => s with { BusiestThreadPct = 98, GpuPct = 55 }), Frames(14), ctx);
        Assert.Contains(d.Primary!.Actions, a => a.Contains("second RAM module"));
    }

    [Fact]
    public void Steady_frames_at_display_rate_with_headroom_is_a_cap()
    {
        var d = Run(Samples((_, s) => s with { GpuPct = 60, BusiestThreadPct = 50 }), Frames(1000.0 / 144, jitter: 0.05));
        Assert.Equal(BottleneckKind.FrameCap, d.Primary!.Kind);
        Assert.Contains("144", d.Primary.Title);
        Assert.DoesNotContain(d.Verdicts, v => v.Kind == BottleneckKind.Undetermined);
    }

    [Fact]
    public void Battery_ranks_first_even_when_gpu_bound()
    {
        var d = Run(Samples((_, s) => s with { GpuPct = 99, OnAc = false }), Frames(14), Laptop);
        Assert.Equal(BottleneckKind.Battery, d.Primary!.Kind);
        Assert.Contains(d.Verdicts, v => v.Kind == BottleneckKind.Gpu);
    }

    [Fact]
    public void Laptop_at_power_limit_is_reported_as_normal()
    {
        var d = Run(Samples((_, s) => s with { GpuPct = 99, GpuPowerW = 79.5, GpuLimitBits = GpuLimitReasons.SwPowerCap }), Frames(14), Laptop);
        var v = Assert.Single(d.Verdicts, x => x.Kind == BottleneckKind.GpuPowerLimit);
        Assert.Contains("normal for laptops", v.Title);
    }

    [Fact]
    public void Power_flags_at_idle_are_ignored()
    {
        var d = Run(Samples((_, s) => s with { GpuPct = 5, GpuLimitBits = GpuLimitReasons.SwPowerCap | GpuLimitReasons.SwThermal, BusiestThreadPct = 20, CpuPct = 5 }));
        Assert.DoesNotContain(d.Verdicts, v => v.Kind is BottleneckKind.GpuPowerLimit or BottleneckKind.GpuThermal);
    }

    [Fact]
    public void Clock_decay_under_load_is_thermal_throttling()
    {
        // Core clock falls from 2400 to 1900 MHz across the capture (−21%), temperature stays below the hot threshold.
        var d = Run(Samples((i, s) => s with { GpuPct = 99, GpuCoreMhz = 2400 - i * 12.5, GpuTempC = 84 }), Frames(14));
        var v = Assert.Single(d.Verdicts, x => x.Kind == BottleneckKind.GpuThermal);
        Assert.Contains(v.Evidence, e => e.Contains("heat soak"));
    }

    [Fact]
    public void Hot_gpu_is_thermal_throttling()
    {
        var d = Run(Samples((_, s) => s with { GpuPct = 99, GpuTempC = 90 }), Frames(14));
        Assert.Contains(d.Verdicts, v => v.Kind == BottleneckKind.GpuThermal);
    }

    [Fact]
    public void Full_vram_is_reported()
    {
        var d = Run(Samples((_, s) => s with { GpuPct = 99, VramUsedGb = 5.9 }), Frames(14));
        Assert.Contains(d.Verdicts, v => v.Kind == BottleneckKind.Vram);
    }

    [Fact]
    public void Full_system_ram_is_reported()
    {
        var d = Run(Samples((_, s) => s with { RamUsedGb = 15.2 }), Frames(14));
        Assert.Contains(d.Verdicts, v => v.Kind == BottleneckKind.SystemRam);
    }

    [Fact]
    public void Stutters_during_disk_activity_are_attributed_to_disk()
    {
        // Disk saturated for samples 8–20 (4–10 s); six hitches land around 5–7.5 s, well inside that window.
        var samples = Samples((i, s) => s with { GpuPct = 99, DiskBusyPct = i is >= 8 and <= 20 ? 100 : 5 });
        var frames = Frames(14, tweak: (i, ft) => i is > 360 and < 500 && i % 20 == 0 ? 120 : ft);
        var d = Run(samples, frames);

        Assert.NotNull(d.Stutters);
        Assert.True(d.Stutters!.Total >= 5);
        Assert.Equal(d.Stutters.Total, d.Stutters.NearDiskActivity);
        Assert.Contains(d.Verdicts, v => v.Kind == BottleneckKind.Disk);
    }

    [Fact]
    public void Unexplained_stutters_get_a_note_not_a_verdict()
    {
        var frames = Frames(14, tweak: (i, ft) => i % 100 == 50 ? 120 : ft);
        var d = Run(Samples((_, s) => s with { GpuPct = 99 }), frames);
        Assert.DoesNotContain(d.Verdicts, v => v.Kind == BottleneckKind.Disk);
        Assert.Contains(d.Notes, n => n.Contains("shader compilation"));
    }

    [Fact]
    public void Middling_load_is_undetermined()
    {
        var d = Run(Samples((_, s) => s with { GpuPct = 75, BusiestThreadPct = 70 }), Frames(14, jitter: 0.6));
        Assert.Equal(BottleneckKind.Undetermined, d.Primary!.Kind);
    }

    [Fact]
    public void Idle_system_returns_note_and_no_verdicts()
    {
        var d = Run(Samples((_, s) => s with { GpuPct = 3, CpuPct = 5, BusiestThreadPct = 20 }));
        Assert.Empty(d.Verdicts);
        Assert.Contains(d.Notes, n => n.Contains("idle"));
    }

    [Fact]
    public void Too_few_samples_returns_note()
    {
        var d = Run(Samples(n: 3));
        Assert.Empty(d.Verdicts);
        Assert.Contains(d.Notes, n => n.Contains("Not enough"));
    }

    [Fact]
    public void Missing_gpu_data_skips_gpu_verdicts_but_still_finds_cpu_limit()
    {
        var d = Run(Samples((_, s) => s with { GpuPct = double.NaN, VramUsedGb = double.NaN, BusiestThreadPct = 99 }), Frames(14));
        Assert.Contains(d.Notes, n => n.Contains("No NVIDIA GPU data"));
        Assert.Equal(BottleneckKind.CpuSingleThread, d.Primary!.Kind);
    }

    [Fact]
    public void Nearest_respects_window()
    {
        var s = Samples();
        Assert.Equal(1000, BottleneckAnalyzer.Nearest(s, 1100, 750)!.TMs);
        Assert.Null(BottleneckAnalyzer.Nearest(s, 50_000, 750));
        Assert.Null(BottleneckAnalyzer.Nearest([], 0, 750));
    }
}
