using Headroom.Core.Inventory;

namespace Headroom.Tests;

public class InventoryAnalyzerTests
{
    private const ulong GiB = 1UL << 30;

    private static SystemInventory Healthy(bool laptop = false) => new(
        new CpuInfo("Test CPU", 8, 16, 3000),
        new MemoryInfo(32 * GiB, [
            new MemoryModule("DIMM1", 16 * GiB, 6000, 6000, "DDR5"),
            new MemoryModule("DIMM2", 16 * GiB, 6000, 6000, "DDR5")]),
        [new GpuInfo("Test RTX", "NVIDIA", "600.00", false, 8 * GiB, 8 * GiB, 4, 16, 2500)],
        [new DiskInfo("NVMe SSD", "SSD", "NVMe", 1000 * GiB)],
        [new DisplayInfo(@"\\.\DISPLAY1", "Test RTX", true, 2560, 1440, 165, 165)],
        new OsInfo("Windows 11", "26100", "Vendor", "1.0", laptop),
        new PowerInfo(true, null, "Balanced", "Best performance"),
        new GamingSettings(true, true, false, false, false),
        []);

    [Fact]
    public void Healthy_system_has_no_findings()
    {
        Assert.Empty(InventoryAnalyzer.Analyze(Healthy()));
    }

    [Fact]
    public void Flags_display_below_max_refresh()
    {
        var inv = Healthy() with { Displays = [new DisplayInfo(@"\\.\DISPLAY1", "x", true, 1920, 1080, 60, 144)] };
        var f = Assert.Single(InventoryAnalyzer.Analyze(inv));
        Assert.Equal(Severity.Warning, f.Severity);
        Assert.Contains("144", f.Title);
    }

    [Fact]
    public void Flags_laptop_on_battery()
    {
        var inv = Healthy(laptop: true) with { Power = new PowerInfo(false, 60, "Balanced", "Best performance") };
        Assert.Contains(InventoryAnalyzer.Analyze(inv), f => f.Title == "Running on battery");
    }

    [Fact]
    public void Battery_is_not_flagged_on_desktop()
    {
        var inv = Healthy(laptop: false) with { Power = new PowerInfo(false, null, "Balanced", "Best performance") };
        Assert.DoesNotContain(InventoryAnalyzer.Analyze(inv), f => f.Title == "Running on battery");
    }

    [Fact]
    public void Flags_single_channel_memory()
    {
        var inv = Healthy() with { Memory = new MemoryInfo(16 * GiB, [new MemoryModule("DIMM1", 16 * GiB, 3200, 3200, "DDR4")]) };
        Assert.Contains(InventoryAnalyzer.Analyze(inv), f => f.Title.Contains("single-channel"));
    }

    [Fact]
    public void Flags_ram_below_rated_speed()
    {
        var inv = Healthy() with
        {
            Memory = new MemoryInfo(32 * GiB, [
                new MemoryModule("A", 16 * GiB, 6000, 4800, "DDR5"),
                new MemoryModule("B", 16 * GiB, 6000, 4800, "DDR5")]),
        };
        var f = Assert.Single(InventoryAnalyzer.Analyze(inv));
        Assert.Contains("XMP", f.Detail);
    }

    [Fact]
    public void Flags_rebar_off_only_when_bar_is_small()
    {
        var off = Healthy() with { Gpus = [new GpuInfo("RTX", "NVIDIA", "1", false, 8 * GiB, 256UL << 20, 4, 16, 2500)] };
        Assert.Contains(InventoryAnalyzer.Analyze(off), f => f.Title.Contains("Resizable BAR"));
    }

    [Fact]
    public void Hybrid_graphics_is_info_only()
    {
        var inv = Healthy() with
        {
            Gpus = [new GpuInfo("Intel(R) Graphics", "Intel", "1", true),
                    new GpuInfo("RTX 4050 Laptop", "NVIDIA", "1", false, 6 * GiB, 8 * GiB, 4, 8, 2500)],
        };
        var f = Assert.Single(InventoryAnalyzer.Analyze(inv));
        Assert.Equal(Severity.Info, f.Severity);
    }

    [Fact]
    public void Warnings_sort_before_suggestions_and_info()
    {
        var inv = Healthy(laptop: true) with
        {
            Power = new PowerInfo(false, 50, "Balanced", "Balanced"),
            Gaming = new GamingSettings(false, true, true, true, true),
        };
        var findings = InventoryAnalyzer.Analyze(inv);
        Assert.Equal(Severity.Warning, findings[0].Severity);
        Assert.Equal(Severity.Info, findings[^1].Severity);
    }
}
