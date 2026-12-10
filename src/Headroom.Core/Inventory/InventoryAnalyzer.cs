namespace Headroom.Core.Inventory;

/// <summary>
/// Turns a raw inventory into findings: configuration that is very likely costing performance.
/// Pure function of its input — no I/O — so every rule is unit-testable.
/// Phase 1 only reports; nothing is changed.
/// </summary>
public static class InventoryAnalyzer
{
    private const ulong GiB = 1UL << 30;

    public static IReadOnlyList<Finding> Analyze(SystemInventory inv)
    {
        var f = new List<Finding>();

        // Display -------------------------------------------------------------
        foreach (var d in inv.Displays.Where(d => d.MaxHzAtResolution > d.CurrentHz + 1))
        {
            f.Add(new(Severity.Warning,
                $"Display running at {d.CurrentHz} Hz — it supports {d.MaxHzAtResolution} Hz",
                $"{d.Device} ({d.Width}×{d.Height}). You are seeing at most {d.CurrentHz} frames per second no matter what the game renders. " +
                "Settings → System → Display → Advanced display → Choose a refresh rate."));
        }

        // Power ---------------------------------------------------------------
        if (inv.Os.IsLaptop && inv.Power.OnAc == false)
        {
            f.Add(new(Severity.Warning, "Running on battery",
                "Laptop GPUs and CPUs are heavily power-limited on battery — often less than half their plugged-in performance. Plug in before gaming or benchmarking."));
        }
        if (inv.Power.PowerMode is { } mode && mode != "Best performance" && inv.Power.OnAc != false)
        {
            f.Add(new(Severity.Suggestion, $"Windows power mode is \"{mode}\"",
                "Settings → System → Power & battery → Power mode → Best performance, while plugged in. " +
                (inv.Os.IsLaptop ? "Also check your laptop vendor's control app (performance/turbo profile) — it usually matters more than Windows' setting." : "")));
        }
        if (inv.Power.PlanName.Contains("saver", StringComparison.OrdinalIgnoreCase))
        {
            f.Add(new(Severity.Warning, $"Power plan is \"{inv.Power.PlanName}\"",
                "Power saver caps CPU clocks. Switch to Balanced or High performance."));
        }

        // Memory --------------------------------------------------------------
        var mods = inv.Memory.Modules;
        if (mods.Count == 1)
        {
            f.Add(new(Severity.Warning, "Only one memory module detected — likely single-channel",
                "Single-channel RAM halves memory bandwidth and can cost 10–30% FPS in CPU-bound games and on integrated graphics. " +
                "If your system has a free slot, a matching second module is one of the best upgrades for the money."));
        }
        var slow = mods.Where(m => m.RatedMts > 0 && m.ConfiguredMts > 0 && m.ConfiguredMts < m.RatedMts * 0.95).ToList();
        if (slow.Count > 0)
        {
            var m = slow[0];
            f.Add(new(Severity.Suggestion, $"RAM running at {m.ConfiguredMts} MT/s, rated {m.RatedMts} MT/s",
                inv.Os.IsLaptop
                    ? "On laptops memory speed is usually fixed by the vendor; check for a BIOS update or vendor performance mode."
                    : "Enable the XMP (Intel) or EXPO (AMD) memory profile in BIOS. Headroom will never change BIOS settings for you."));
        }
        if (inv.Memory.TotalBytes > 0 && inv.Memory.TotalBytes < 15 * GiB)
        {
            f.Add(new(Severity.Suggestion, $"{inv.Memory.TotalBytes / (double)GiB:F0} GB of RAM",
                "Many current games want 16 GB. Close browsers and launchers before playing, or watch for paging stutter."));
        }

        // GPU -----------------------------------------------------------------
        var discrete = inv.Gpus.Where(g => !g.IsIntegrated).ToList();
        var integrated = inv.Gpus.Where(g => g.IsIntegrated).ToList();

        foreach (var g in discrete.Where(g => g.Vendor == "NVIDIA" && g.Bar1Bytes is { } bar && g.VramBytes is { } vram
                                              && vram >= 4 * GiB && bar < 1 * GiB))
        {
            f.Add(new(Severity.Suggestion, "Resizable BAR appears to be off",
                $"{g.Name}: BAR1 is {g.Bar1Bytes!.Value / (1 << 20)} MB instead of covering all VRAM. " +
                "If your BIOS has \"Above 4G Decoding\" and \"Re-Size BAR Support\", enabling both gives a few % in many games. " +
                "Many laptops don't expose it — that's fine."));
        }

        if (discrete.Count > 0 && integrated.Count > 0)
        {
            f.Add(new(Severity.Info, "Hybrid graphics detected",
                $"{integrated[0].Name} + {discrete[0].Name}. Make sure games run on the {discrete[0].Vendor} GPU: " +
                "Settings → System → Display → Graphics → pick the game → High performance. " +
                (inv.Os.IsLaptop ? "If your laptop has a MUX switch / \"dGPU only\" mode in its vendor app, it removes the iGPU copy overhead (typically 5–15%)." : "")));
        }

        foreach (var g in discrete.Where(g => g.PcieMaxWidth is > 0 and < 8))
        {
            f.Add(new(Severity.Info, $"GPU link is PCIe x{g.PcieMaxWidth}",
                $"{g.Name} supports at most PCIe Gen{g.PcieMaxGen} x{g.PcieMaxWidth}. Normal for many laptop GPUs; it makes VRAM overflow hurt more, so keep texture settings within VRAM."));
        }

        // Windows gaming settings ---------------------------------------------
        if (inv.Gaming.HardwareGpuScheduling == false)
        {
            f.Add(new(Severity.Suggestion, "Hardware-accelerated GPU scheduling is off",
                "Required for DLSS Frame Generation. Settings → System → Display → Graphics → Advanced. Reboot needed. Measure before/after — effect varies by game."));
        }
        if (!inv.Gaming.GameModeOn)
        {
            f.Add(new(Severity.Suggestion, "Game Mode is off",
                "Game Mode deprioritizes background work and blocks Windows Update restarts while gaming. Settings → Gaming → Game Mode."));
        }
        if (inv.Gaming.BackgroundRecording == true)
        {
            f.Add(new(Severity.Suggestion, "Background recording (\"Record what happened\") is on",
                "Continuously encodes your gameplay. Turn it off in Settings → Gaming → Captures unless you use it."));
        }
        if (inv.Gaming.MemoryIntegrityRunning == true)
        {
            f.Add(new(Severity.Info, "Memory Integrity (HVCI) is on",
                "This is a security protection. It can cost a few % in some games. Headroom reports it and will not change it."));
        }

        // Storage -------------------------------------------------------------
        if (inv.Disks.Any(d => d.Media == "HDD"))
        {
            f.Add(new(Severity.Info, "Hard disk drive present",
                "Install games on an SSD. HDDs cause long loads and streaming stutter in open-world games."));
        }

        return f.OrderByDescending(x => x.Severity).ToList();
    }
}
