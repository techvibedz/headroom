using Headroom.Core.Inventory;

namespace Headroom.Core.Guidance;

public enum GuideKind { VendorApp, Memory, Cooling, Gpu, Firmware }

/// <summary>Something only the user can do (vendor app, BIOS, hardware). Headroom never does these itself.</summary>
public sealed record GuideItem(GuideKind Kind, string Title, string Detail, string Impact, bool Relevant);

/// <summary>
/// Hardware / firmware / vendor-tool guidance tailored to this machine's inventory.
/// Pure function; ordering puts what applies to this PC first.
/// </summary>
public static class HardwareGuide
{
    private const ulong GiB = 1UL << 30;

    public static IReadOnlyList<GuideItem> For(SystemInventory inv)
    {
        var items = new List<GuideItem>();
        var maker = Normalize(inv.Os.Manufacturer.Length > 0 ? inv.Os.Manufacturer : inv.Os.BiosVendor);
        var laptop = inv.Os.IsLaptop;
        var nvidia = inv.Gpus.Any(g => !g.IsIntegrated && g.Vendor.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
        var hybrid = inv.Gpus.Any(g => g.IsIntegrated) && inv.Gpus.Any(g => !g.IsIntegrated);

        // Vendor performance profile --------------------------------------------------------------
        if (laptop)
        {
            var (app, how) = VendorApp(maker);
            items.Add(new(GuideKind.VendorApp, $"Laptop performance profile ({app})",
                how + " This sets the CPU/GPU power limits and fan curve in firmware — Windows' power mode can't raise them.",
                "Often the largest single gain on a laptop: 10–30% when it was on Balanced/Silent.", true));
        }

        // Memory ------------------------------------------------------------------------------------
        var mods = inv.Memory.Modules;
        if (mods.Count == 1)
        {
            var m = mods[0];
            var gb = m.CapacityBytes / GiB;
            items.Add(new(GuideKind.Memory, "Add a second RAM module (dual-channel)",
                $"You have one {gb} GB {m.Type} module, so memory runs single-channel (half the bandwidth). " +
                $"Add an identical {gb} GB {m.Type}" + (m.RatedMts > 0 ? $"-{m.RatedMts}" : "") + " module in the empty slot" +
                (laptop ? " (check your model's manual — some laptops have one soldered + one slot, or only one slot)." : "."),
                "10–25% in CPU-bound games, better 1% lows; also helps integrated graphics a lot.", true));
        }
        if (inv.Memory.TotalBytes < 15 * GiB)
            items.Add(new(GuideKind.Memory, "16 GB or more of RAM",
                $"You have {inv.Memory.TotalBytes / (double)GiB:0.#} GB. Modern games plus a browser routinely exceed that.",
                "Removes paging hitches.", true));
        var underclocked = mods.Where(x => x.RatedMts > 0 && x.ConfiguredMts > 0 && x.ConfiguredMts < x.RatedMts - 100).ToList();
        if (underclocked.Count > 0 && !laptop)
            items.Add(new(GuideKind.Firmware, "Enable XMP / EXPO in BIOS",
                $"RAM is rated {underclocked[0].RatedMts} MT/s but runs at {underclocked[0].ConfiguredMts}. Enable the XMP/EXPO profile in BIOS.",
                "5–15% in CPU-bound games.", true));

        // Cooling ------------------------------------------------------------------------------------
        items.Add(new(GuideKind.Cooling, laptop ? "Cooling: airflow and dust" : "Cooling: case airflow",
            laptop
                ? "Use it on a hard surface, raise the rear 1–2 cm, and clean the fan intakes/exhausts every few months. A cooling pad helps only if it blows into the intakes."
                : "Make sure intake fans aren't blocked and the CPU cooler is seated; clean filters.",
            "Prevents thermal throttling; matters if Diagnose ever reports a thermal limit.", laptop));

        // GPU ----------------------------------------------------------------------------------------
        if (nvidia)
            items.Add(new(GuideKind.Gpu, "GPU undervolt (MSI Afterburner curve editor)",
                "Lock a lower voltage at the same clock (Ctrl+F in Afterburner, flatten the curve after your chosen point). " +
                "Test each step for stability before keeping it; revert with the reset button.",
                laptop ? "Same FPS at 10–25% less power and heat — or higher sustained clocks when power-limited." : "Lower heat and noise at the same FPS.",
                laptop));
        if (laptop && hybrid)
            items.Add(new(GuideKind.Firmware, "MUX switch / dGPU-only mode",
                "If your laptop has a MUX switch (often called 'Ultimate', 'dGPU mode' or 'Discrete only' in the vendor app), " +
                "it connects the display directly to the NVIDIA/AMD GPU and skips the copy through integrated graphics. Needs a restart.",
                "5–15% in many games, lower latency. Costs battery life.", true));
        if (laptop)
            items.Add(new(GuideKind.Firmware, "CPU undervolting",
                "Most recent laptops lock CPU undervolting in firmware (Plundervolt mitigation). Don't flash modified BIOS to unlock it — use the vendor performance profile instead.",
                "Usually not available.", false));
        if (inv.Gpus.Any(g => !g.IsIntegrated && g.Bar1Bytes is { } b && b <= 256UL * 1024 * 1024))
            items.Add(new(GuideKind.Firmware, "Resizable BAR is off",
                "Enable 'Above 4G decoding' and 'Re-Size BAR' in BIOS (desktops), or update the laptop BIOS — some vendors enable it in updates.",
                "0–10%, game-dependent.", true));

        items.Add(new(GuideKind.Firmware, "Keep BIOS and GPU driver current",
            $"BIOS: {inv.Os.BiosVersion}. Check {VendorSupport(maker)} for BIOS/EC updates — they often change power and fan behaviour. " +
            "GPU drivers: NVIDIA App or AMD Adrenalin.",
            "Occasionally large for new games.", true));

        return items.OrderByDescending(i => i.Relevant).ToList();
    }

    private static string Normalize(string s)
    {
        var u = s.ToUpperInvariant();
        foreach (var known in new[] { "ASUS", "LENOVO", "HP", "DELL", "ALIENWARE", "MSI", "MICRO-STAR", "ACER", "RAZER", "GIGABYTE", "AORUS" })
            if (u.Contains(known)) return known;
        return u.Contains("HEWLETT") ? "HP" : u;
    }

    internal static (string App, string How) VendorApp(string maker) => maker switch
    {
        "ASUS" => ("Armoury Crate / MyASUS", "Select Turbo or Performance in Armoury Crate (ROG/TUF) or MyASUS → Customization → Fan Profile. Fn+F cycles profiles on many models."),
        "LENOVO" => ("Lenovo Vantage / Legion Space", "Choose Performance mode. Fn+Q cycles modes on Legion/LOQ (red/white LED = performance)."),
        "HP" => ("OMEN Gaming Hub / HP Command Center", "Performance Control → Performance."),
        "DELL" or "ALIENWARE" => ("Alienware Command Center / Dell Power Manager", "Thermal mode → Performance."),
        "MSI" or "MICRO-STAR" => ("MSI Center", "User Scenario → Extreme Performance."),
        "ACER" => ("NitroSense / PredatorSense", "Choose Performance or Turbo. The NitroSense key opens it directly."),
        "RAZER" => ("Razer Synapse", "Performance → Balanced/Boost → Custom with CPU and GPU on High."),
        "GIGABYTE" or "AORUS" => ("Gigabyte Control Center", "Power mode → Turbo or Performance."),
        _ => ("your laptop maker's control app", "Find the performance/turbo profile in the maker's control app or BIOS."),
    };

    private static string VendorSupport(string maker) => maker switch
    {
        "ASUS" => "MyASUS → Customer Support → Live Update",
        "LENOVO" => "Lenovo Vantage → System Update",
        "HP" => "HP Support Assistant",
        "DELL" or "ALIENWARE" => "Dell SupportAssist",
        "MSI" or "MICRO-STAR" => "MSI Center → Support",
        _ => "the manufacturer's support page",
    };
}
