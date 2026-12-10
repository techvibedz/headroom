namespace Headroom.Core.Tweaks;

/// <summary>
/// The Safe-tier catalog. Every entry: current-user or display/power API only, no admin, no reboot,
/// exact revert. Nothing here touches security settings, services, drivers or firmware.
/// </summary>
public sealed class TweakCatalog(Platform platform)
{
    private const string GameBarKey = @"Software\Microsoft\GameBar";
    private const string GameDvrKey = @"Software\Microsoft\Windows\CurrentVersion\GameDVR";
    private const string GpuPrefsKey = @"Software\Microsoft\DirectX\UserGpuPreferences";

    public const string GpuPreferenceId = "gpu-preference-high-performance";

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
                reg, RegHive.CurrentUser, GpuPrefsKey, "DirectXUserGlobalSettings", "SwapEffectUpgradeEnable", "1"),

            new RegistryDwordTweak(
                "background-recording-off", "Background recording off",
                "Turns off \"Record what happened\", which continuously encodes your last few minutes of gameplay. " +
                "Same as Settings → Gaming → Captures. You can still record manually with Win+Alt+R.",
                "Frees the GPU video encoder and a little GPU time and VRAM. Typically 1–5%.",
                reg, RegHive.CurrentUser, GameDvrKey, "HistoricalCaptureEnabled", desired: 0, windowsDefault: 0,
                v => v == 0 ? "Off" : "On"),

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

    /// <summary>Per-game: run this exe on the high-performance (discrete) GPU.</summary>
    public Tweak GpuPreference(string exePath) => new StringFieldTweak(
        GpuPreferenceId, "Use the high-performance GPU",
        "Tells Windows to run this game on the discrete NVIDIA/AMD GPU instead of integrated graphics. " +
        "Same as Settings → Display → Graphics → (game) → High performance.",
        "Large if the game was running on integrated graphics; none if it already used the discrete GPU.",
        platform.Registry, RegHive.CurrentUser, GpuPrefsKey, exePath, "GpuPreference", "2",
        target: exePath, targetLabel: Path.GetFileName(exePath));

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
                tier: TweakTier.NeedsReboot),

            new RegistryDwordTweak(
                "mpo-off", "Disable multiplane overlay (troubleshooting)",
                "Turns off a display-composition feature that causes flicker, black flashes or stutter in borderless games " +
                "on some NVIDIA setups (often with multiple monitors). Only use it if you have those symptoms.",
                "None if you don't have the problem. Fixes flicker/stutter if you do.",
                reg, RegHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\Dwm", "OverlayTestMode",
                desired: 5, windowsDefault: null, v => v == 5 ? "MPO disabled" : $"Value {v}",
                tier: TweakTier.NeedsReboot, recommended: false),
        ];
    }

    /// <summary>Rebuilds the tweak a journal entry refers to, so it can be reverted after a restart.</summary>
    public Tweak? Resolve(string id, string? target)
    {
        if (id == GpuPreferenceId) return target is null ? null : GpuPreference(target);
        if (id == "display-max-refresh") return target is null ? null : new DisplayRefreshTweak(platform.Display, target);
        return Global().Concat(Advanced()).FirstOrDefault(t => t.Id == id && t.Target == target);
    }

    /// <summary>Tweaks a game profile may switch on while the game runs: global, Safe, no target.</summary>
    public IReadOnlyList<Tweak> ProfileCandidates() => Global().Where(t => t.Tier == TweakTier.Safe && t.Target == null).ToList();
}
