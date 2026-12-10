namespace Headroom.Core.Tweaks;

/// <summary>
/// Every change Headroom can make. Each entry reads its state, captures the exact prior value, applies,
/// and restores. Nothing here touches security settings (Defender, VBS, mitigations), drivers, services or firmware updates.
/// </summary>
public sealed class TweakCatalog(Platform platform)
{
    private const string GameBarKey = @"Software\Microsoft\GameBar";
    private const string GameDvrKey = @"Software\Microsoft\Windows\CurrentVersion\GameDVR";
    private const string GpuPrefsKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
    private const string MmcssKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
    private const string IfeoKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";

    public const string GpuPreferenceId = "gpu-preference-high-performance";
    public const string FullscreenOptId = "fullscreen-optimizations-off";
    public const string CpuPriorityId = "game-cpu-priority-high";

    // NVIDIA DRS setting ids (NvApiDriverSettings.h).
    public const uint NvPowerMgmt = 0x1057EB71, NvPrerender = 0x007BA09E, NvTexQuality = 0x00CE2691, NvThreaded = 0x20C1221E;

    public IReadOnlyList<Tweak> Global()
    {
        var reg = platform.Registry;
        var list = new List<Tweak>
        {
            new PowerModeTweak(platform.Power),

            new StringFieldTweak(
                "windowed-game-optimizations", "Optimizations for windowed games",
                "Windows 11 setting that upgrades older DirectX 10/11 games running in borderless or windowed mode to the modern " +
                "flip presentation model. Same as Settings → Display → Graphics → Optimizations for windowed games.",
                "Lower input latency and smoother frame pacing in borderless/windowed DX10/11 games; enables VRR and Auto HDR there. No effect in exclusive fullscreen or DX12.",
                reg, RegHive.CurrentUser, GpuPrefsKey, "DirectXUserGlobalSettings", "SwapEffectUpgradeEnable", "1", category: "Display"),

            new RegistryDwordTweak(
                "background-recording-off", "Background recording off",
                "Turns off \"Record what happened\", which continuously encodes your last few minutes of gameplay. " +
                "Same as Settings → Gaming → Captures. You can still record manually with Win+Alt+R.",
                "Frees the GPU video encoder and a little GPU time and VRAM. Typically 1–5%.",
                reg, RegHive.CurrentUser, GameDvrKey, "HistoricalCaptureEnabled", desired: 0, windowsDefault: 0,
                v => v == 0 ? "Off" : "On", category: "Background"),

            new RegistryDwordTweak(
                "game-mode-on", "Game Mode on",
                "Windows Game Mode deprioritizes background work and blocks Windows Update driver installs and restart prompts while a game runs. " +
                "Same as Settings → Gaming → Game Mode.",
                "Small on average; mainly prevents background hitches.",
                reg, RegHive.CurrentUser, GameBarKey, "AutoGameModeEnabled", desired: 1, windowsDefault: 1,
                v => v == 0 ? "Off" : "On"),
        };

        foreach (var device in platform.Display.Devices())
            list.Add(new DisplayRefreshTweak(platform.Display, device));

        return list;
    }

    /// <summary>
    /// Deep tier: the changes that actually move clocks, scheduling and the driver. Several need administrator rights;
    /// tweaks for hardware this PC doesn't have are simply not listed.
    /// </summary>
    public IReadOnlyList<Tweak> Deep()
    {
        var reg = platform.Registry;
        var list = new List<Tweak>();

        if (platform.Plans is { } plans) list.Add(new GamingPowerPlanTweak(plans));
        if (platform.Vendor is { } vendor) list.Add(new VendorPerformanceTweak(vendor));

        list.Add(new RegistrySetTweak(
            "mmcss-games", "Game thread scheduling (MMCSS)",
            "Tells the Multimedia Class Scheduler to reserve only 10% of CPU time for background work (instead of 20%) and to run " +
            "games' registered threads at high scheduling, GPU and I/O priority.",
            "Fewer stutters when something in the background wakes up. Takes effect after a restart.",
            "CPU", reg, RegHive.LocalMachine,
            [
                (MmcssKey, "SystemResponsiveness", RegValue.Dword(10)),
                (MmcssKey + @"\Tasks\Games", "GPU Priority", RegValue.Dword(8)),
                (MmcssKey + @"\Tasks\Games", "Priority", RegValue.Dword(6)),
                (MmcssKey + @"\Tasks\Games", "Scheduling Category", RegValue.Str("High")),
                (MmcssKey + @"\Tasks\Games", "SFIO Priority", RegValue.Str("High")),
            ],
            tier: TweakTier.NeedsReboot));

        list.Add(new RegistryDwordTweak(
            "foreground-boost", "Foreground priority boost",
            "Gives the window you're using (your game) longer and stronger CPU time slices than background programs. " +
            "Win32PrioritySeparation = 0x26: short, variable quanta with a 3× foreground boost.",
            "Smoother frame times when background apps compete for the CPU. Applies immediately.",
            reg, RegHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\PriorityControl", "Win32PrioritySeparation",
            desired: 0x26, windowsDefault: 2, v => v == 0x26 ? "Gaming (0x26)" : v == 2 ? "Windows default" : $"0x{v:X}",
            category: "CPU", admin: true));

        if (platform.Nvidia is { } nv)
        {
            list.Add(new NvidiaSettingTweak(nv, "nv-power-max", "NVIDIA: prefer maximum performance",
                "Stops the GPU from dropping its clocks between frames. Global 3D setting \"Power management mode\".",
                "Removes clock ramp-up stutter, especially in lighter or esports games. More GPU power draw at idle in games.",
                NvPowerMgmt, 1, v => v switch { 1 => "Prefer maximum performance", 0 => "Adaptive", 5 => "Optimal", null => "Driver default", _ => $"Value {v}" }));
            list.Add(new NvidiaSettingTweak(nv, "nv-low-latency", "NVIDIA: low latency mode",
                "Limits the CPU to one frame queued ahead of the GPU. Global 3D setting \"Low Latency Mode\" = On.",
                "Lower input latency when GPU-bound. Can cost a little FPS when CPU-bound.",
                NvPrerender, 1, v => v switch { 1 => "On (1 frame)", null => "Driver default (app decides)", _ => $"{v} frames" }));
            list.Add(new NvidiaSettingTweak(nv, "nv-texture-performance", "NVIDIA: texture filtering → high performance",
                "Lets the driver use cheaper texture filtering shortcuts. Global 3D setting \"Texture filtering - Quality\".",
                "1–3% more FPS; textures at steep angles can look slightly softer.",
                NvTexQuality, 0x14, v => v switch { 0x14 => "High performance", 0x0A => "Performance", 0 => "Quality", 0xFFFFFFF6 => "High quality", null => "Driver default", _ => $"0x{v:X}" }));
            list.Add(new NvidiaSettingTweak(nv, "nv-threaded-opt", "NVIDIA: threaded optimization on",
                "Lets the driver spread its own work across CPU cores. Global 3D setting \"Threaded optimization\" = On.",
                "Helps OpenGL and older DX11 games that are CPU-limited.",
                NvThreaded, 1, v => v switch { 1 => "On", 0 => "Off", null => "Auto (driver default)", _ => $"Value {v}" }));
        }

        if (platform.Input is { } input) list.Add(new MouseAccelerationTweak(input));

        list.Add(new RegistryDwordTweak(
            "transparency-off", "Transparency effects off",
            "Turns off the blur/acrylic effects in the taskbar, Start and Windows apps. Same as Settings → Personalization → Colors.",
            "Less GPU work for the desktop compositor; helps on laptops and integrated graphics, and with overlays open.",
            reg, RegHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency",
            desired: 0, windowsDefault: 1, v => v == 0 ? "Off" : "On"));

        list.Add(new RegistryDwordTweak(
            "background-apps-off", "Store apps can't run in the background",
            "Stops Microsoft Store apps (Mail, Photos, Your Phone, …) from running when you aren't using them.",
            "Less background CPU, RAM and network use while you play.",
            reg, RegHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled",
            desired: 1, windowsDefault: 0, v => v == 1 ? "Blocked" : "Allowed", category: "Background"));

        list.Add(new RegistrySetTweak(
            "game-dvr-off", "Game DVR capture off",
            "Turns off Xbox Game Bar's capture hooks entirely (not just background recording), so nothing is injected into the game for capture.",
            "Removes a capture layer from every game; small FPS and latency gain. Win+Alt+R recording stops working.",
            "Background", reg, RegHive.CurrentUser,
            [
                (@"System\GameConfigStore", "GameDVR_Enabled", RegValue.Dword(0)),
                (GameDvrKey, "AppCaptureEnabled", RegValue.Dword(0)),
            ]));

        return list;
    }

    /// <summary>Programs that start with Windows, each as a disable-able tweak.</summary>
    public IReadOnlyList<Tweak> StartupItems()
        => StartupApps.List(platform.Registry).Select(i => (Tweak)new StartupItemTweak(platform.Registry, i)).ToList();

    /// <summary>Per-game: run this exe on the high-performance (discrete) GPU.</summary>
    public Tweak GpuPreference(string exePath) => new StringFieldTweak(
        GpuPreferenceId, "Use the high-performance GPU",
        "Tells Windows to run this game on the discrete NVIDIA/AMD GPU instead of integrated graphics. " +
        "Same as Settings → Display → Graphics → (game) → High performance.",
        "Large if the game was running on integrated graphics; none if it already used the discrete GPU.",
        platform.Registry, RegHive.CurrentUser, GpuPrefsKey, exePath, "GpuPreference", "2",
        target: exePath, targetLabel: Path.GetFileName(exePath), category: "Game");

    /// <summary>Per-game: disable fullscreen optimizations (true exclusive fullscreen for older DX9/11 games).</summary>
    public Tweak FullscreenOptimizations(string exePath) => new CompatFlagTweak(
        FullscreenOptId, "Disable fullscreen optimizations",
        "Makes this game use true exclusive fullscreen instead of Windows' borderless-flip emulation. Same as the exe's " +
        "Properties → Compatibility → Disable fullscreen optimizations.",
        "Helps some older DX9/DX11 games with stutter or input lag in fullscreen. No effect on DX12/Vulkan or borderless.",
        platform.Registry, exePath, "DISABLEDXMAXIMIZEDWINDOWEDMODE");

    /// <summary>Per-game: Windows always starts this exe at High CPU priority.</summary>
    public Tweak CpuPriority(string exePath)
    {
        var exe = Path.GetFileName(exePath);
        return new RegistryDwordTweak(
            CpuPriorityId, "Always run at high CPU priority",
            $"Windows starts {exe} at High priority every time (Image File Execution Options → PerfOptions), so background programs can't take CPU time from it.",
            "Fewer stutters when the CPU is busy with other programs. No effect if the CPU is idle.",
            platform.Registry, RegHive.LocalMachine, $@"{IfeoKey}\{exe}\PerfOptions", "CpuPriorityClass",
            desired: 3, windowsDefault: null, v => v == 3 ? "High" : v == 6 ? "Above normal" : v == 2 ? "Normal" : $"Class {v}",
            category: "Game", admin: true, target: exePath, targetLabel: exe);
    }

    /// <summary>Every per-game tweak for one exe.</summary>
    public IReadOnlyList<Tweak> ForGame(string exePath) => [GpuPreference(exePath), CpuPriority(exePath), FullscreenOptimizations(exePath)];

    /// <summary>
    /// Advanced tier: machine-wide settings that need administrator rights and a restart.
    /// A System Restore point is created first when Windows allows it; the journal undoes them either way.
    /// </summary>
    public IReadOnlyList<Tweak> Advanced()
    {
        var reg = platform.Registry;
        return
        [
            new RegistryDwordTweak(
                "hags-on", "Hardware-accelerated GPU scheduling",
                "Lets the GPU manage its own work queue instead of Windows. Required for DLSS Frame Generation. " +
                "Same as Settings → Display → Graphics → Change default graphics settings.",
                "Usually small (0–3%); slightly lower latency on some systems. Required for Frame Generation.",
                reg, RegHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode",
                desired: 2, windowsDefault: null, v => v == 2 ? "On" : v == 1 ? "Off" : $"Value {v}",
                tier: TweakTier.NeedsReboot, category: "GPU"),

            new RegistryDwordTweak(
                "mpo-off", "Disable multiplane overlay (troubleshooting)",
                "Turns off a display-composition feature that causes flicker, black flashes or stutter in borderless games " +
                "on some NVIDIA setups (often with multiple monitors). Only use it if you have those symptoms.",
                "None if you don't have the problem. Fixes flicker/stutter if you do.",
                reg, RegHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\Dwm", "OverlayTestMode",
                desired: 5, windowsDefault: null, v => v == 5 ? "MPO disabled" : $"Value {v}",
                tier: TweakTier.NeedsReboot, recommended: false, category: "Display"),
        ];
    }

    /// <summary>Global + deep + advanced: what "Optimize everything" considers.</summary>
    public IReadOnlyList<Tweak> All() => Global().Concat(Deep()).Concat(Advanced()).ToList();

    /// <summary>Rebuilds the tweak a journal entry refers to, so it can be reverted after a restart.</summary>
    public Tweak? Resolve(string id, string? target)
    {
        switch (id)
        {
            case GpuPreferenceId: return target is null ? null : GpuPreference(target);
            case FullscreenOptId: return target is null ? null : FullscreenOptimizations(target);
            case CpuPriorityId: return target is null ? null : CpuPriority(target);
            case "display-max-refresh": return target is null ? null : new DisplayRefreshTweak(platform.Display, target);
            case StartupItemTweak.IdValue:
                return target is not null && StartupApps.Find(platform.Registry, target) is { } item ? new StartupItemTweak(platform.Registry, item) : null;
        }
        return All().FirstOrDefault(t => t.Id == id && t.Target == target);
    }

    /// <summary>Tweaks a game profile may switch on while the game runs: global, Safe, no admin, no target.</summary>
    public IReadOnlyList<Tweak> ProfileCandidates() => Global().Where(t => t.Tier == TweakTier.Safe && t.Target == null && !t.RequiresAdmin).ToList();
}
