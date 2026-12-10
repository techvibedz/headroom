using Headroom.Core.Analysis;
using Headroom.Core.Gpu;

namespace Headroom.Tests;

public class CaptureStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "headroom-test-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string MakeCapture(string name, string sensorsCsv, string? context = null)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "frames.csv"), "t_ms,frametime_ms\n16.700,16.700\n33.400,16.700\n");
        File.WriteAllText(Path.Combine(dir, "sensors.csv"), sensorsCsv);
        File.WriteAllText(Path.Combine(dir, "summary.json"), """{ "ProcessName": "Cyber Game" }""");
        if (context != null) File.WriteAllText(Path.Combine(dir, "context.json"), context);
        return dir;
    }

    [Fact]
    public void Loads_current_format()
    {
        var dir = MakeCapture("20261210-120000_CyberGame",
            "t_ms,cpu_pct,busiest_thread_pct,cpu_mhz,ram_used_gb,ram_total_gb,gpu_pct,gpu_temp_c,gpu_power_w,gpu_power_limit_w,gpu_core_mhz,vram_used_gb,vram_total_gb,gpu_limit_bits,gpu_limiters,disk_busy_pct,on_ac\n" +
            "500,41.5,88.0,4200,11.80,15.60,97,76,51.2,52.1,2505,4.10,6.00,4,\"Power limit\",3.0,True\n",
            """{ "IsLaptop": true, "SingleChannelRam": true, "DisplayHz": 144 }""");

        var input = CaptureStore.Load(dir);

        Assert.Equal("Cyber Game", input.ProcessName);
        Assert.Equal(2, input.Frames.Count);
        var s = Assert.Single(input.Samples);
        Assert.Equal(500, s.TMs);
        Assert.Equal(88.0, s.BusiestThreadPct);
        Assert.Equal(15.6, s.RamTotalGb);
        Assert.Equal(6.0, s.VramTotalGb);
        Assert.Equal(GpuLimitReasons.SwPowerCap, s.GpuLimitBits);
        Assert.True(s.OnAc);
        Assert.Equal(new SystemContext(true, true, 144), input.Context);
    }

    [Fact]
    public void Loads_phase1_format_without_new_columns()
    {
        var dir = MakeCapture("20261210-110000_old",
            "t_ms,cpu_pct,busiest_thread_pct,cpu_mhz,ram_used_gb,gpu_pct,gpu_temp_c,gpu_power_w,gpu_power_limit_w,gpu_core_mhz,vram_used_gb,gpu_limiters,disk_busy_pct,on_ac\n" +
            "500,41.5,88.0,4200,11.80,97,76,51.2,52.1,2505,4.10,\"Power limit|Thermal\",3.0,False\n");

        var s = Assert.Single(CaptureStore.Load(dir).Samples);

        Assert.True(double.IsNaN(s.VramTotalGb));
        Assert.True(double.IsNaN(s.RamTotalGb));
        Assert.Equal(GpuLimitReasons.SwPowerCap | GpuLimitReasons.SwThermal, s.GpuLimitBits);
        Assert.False(s.OnAc);
    }

    [Fact]
    public void Lists_newest_first_and_skips_incomplete_folders()
    {
        MakeCapture("a_first", "t_ms\n");
        Thread.Sleep(20);
        MakeCapture("b_second", "t_ms\n");
        Directory.CreateDirectory(Path.Combine(_root, "c_broken"));

        var list = CaptureStore.List(_root);

        Assert.Equal(["second", "first"], list.Select(c => c.ProcessName));
    }
}
