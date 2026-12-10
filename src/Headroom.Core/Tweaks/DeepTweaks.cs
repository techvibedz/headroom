using System.Globalization;

namespace Headroom.Core.Tweaks;

/// <summary>Several registry values that only make sense together (all applied, all restored).</summary>
public sealed class RegistrySetTweak(
    string id, string title, string description, string impact, string category,
    IRegistryStore reg, RegHive hive, IReadOnlyList<(string Key, string Name, RegValue Desired)> values,
    TweakTier tier = TweakTier.Safe, bool admin = false, bool recommended = true,
    string? target = null, string? targetLabel = null) : Tweak
{
    public override string Id => id;
    public override string Title => title;
    public override string Description => description;
    public override string ExpectedImpact => impact;
    public override string Category => category;
    public override TweakTier Tier => tier;
    public override bool RequiresAdmin => admin || tier == TweakTier.NeedsReboot;
    public override bool Recommended => recommended;
    public override string? Target => target;
    public override string? TargetLabel => targetLabel ?? target;

    public override TweakState Read()
    {
        var off = 0;
        foreach (var (k, n, want) in values)
        {
            var v = reg.Get(hive, k, n);
            if (v is null || v.Kind != want.Kind || !string.Equals(v.Data, want.Data, StringComparison.OrdinalIgnoreCase)) off++;
        }
        return off == 0
            ? new(TweakStatus.Applied, "Set")
            : new(TweakStatus.NotApplied, off == values.Count ? "Windows default" : $"{values.Count - off} of {values.Count} set");
    }

    public override Snapshot Capture()
    {
        var d = new Dictionary<string, string?>();
        for (var i = 0; i < values.Count; i++)
        {
            var v = reg.Get(hive, values[i].Key, values[i].Name);
            d[$"{i}.exists"] = v is null ? "0" : "1";
            if (v != null) { d[$"{i}.kind"] = v.Kind.ToString(); d[$"{i}.data"] = v.Data; }
        }
        return new Snapshot(d);
    }

    public override void Apply()
    {
        foreach (var (k, n, want) in values) reg.Set(hive, k, n, want);
    }

    public override void Restore(Snapshot before)
    {
        for (var i = 0; i < values.Count; i++)
        {
            var (k, n, _) = values[i];
            if (before[$"{i}.exists"] == "1")
                reg.Set(hive, k, n, new RegValue(Enum.Parse<RegKind>(before[$"{i}.kind"]!), before[$"{i}.data"]!));
            else
                reg.Delete(hive, k, n);
        }
    }
}

/// <summary>
/// "Headroom Gaming" power plan: a copy of High performance with the CPU allowed to boost hard and never park
/// cores, and PCIe / USB link power saving off. Only AC (plugged-in) values are touched. Revert switches back
/// to your previous plan and deletes this one.
/// </summary>
public sealed class GamingPowerPlanTweak(IPowerPlanApi plans) : Tweak
{
    public static readonly Guid PlanId = new("4f8c2d1e-7a3b-4e5f-9c1d-2b6a8e0f1d33");
    public static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    public static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");

    private static readonly Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid SubPcie = new("501a4d13-42af-4429-9fd1-a8218c268e20");
    private static readonly Guid SubUsb = new("2a737441-1930-4402-8d77-b2bebba308a3");

    /// <summary>(subgroup, setting, AC value, label)</summary>
    public static readonly IReadOnlyList<(Guid Sub, Guid Setting, uint Value, string Label)> Settings =
    [
        (SubProcessor, new("0cc5b647-c1df-4637-891a-dec35c318583"), 100, "core parking off"),           // CPMINCORES
        (SubProcessor, new("be337238-0d82-4146-a960-4f3749d470c7"), 2, "aggressive turbo boost"),        // PERFBOOSTMODE
        (SubProcessor, new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863"), 0, "energy preference: performance"),// PERFEPP
        (SubPcie, new("ee12f906-d277-404b-b6da-e5fa1a576df5"), 0, "PCIe link power saving off"),         // ASPM
        (SubUsb, new("48e6b7a6-50f5-4782-a5d4-53bb8f07e226"), 0, "USB selective suspend off"),
    ];

    public override string Id => "power-plan-gaming";
    public override string Title => "Headroom Gaming power plan";
    public override string Category => "Power";
    public override string Description =>
        "Creates and activates a power plan tuned for games: CPU cores never park, turbo boost is aggressive and the CPU's " +
        "energy preference is set to performance, PCIe and USB power saving are off. Plugged-in settings only; battery behaviour is unchanged.";
    public override string ExpectedImpact => "Higher, steadier CPU clocks: fewer frame-time spikes in CPU-heavy games. More heat on laptops.";

    public override TweakState Read()
    {
        var active = plans.Active();
        if (active is null) return new(TweakStatus.NotApplicable, "Unknown", "Couldn't read the active power plan.");
        if (active == PlanId && plans.Exists(PlanId)) return new(TweakStatus.Applied, "Headroom Gaming (active)");
        return new(TweakStatus.NotApplied, active == HighPerformance ? "High performance" : active == Balanced ? "Balanced" : "Another plan");
    }

    public override Snapshot Capture() => Snapshot.Of(
        ("active", plans.Active()?.ToString()),
        ("existed", plans.Exists(PlanId) ? "1" : "0"));

    public override void Apply()
    {
        if (!plans.Exists(PlanId))
            plans.Duplicate(plans.Exists(HighPerformance) ? HighPerformance : Balanced, PlanId, "Headroom Gaming");
        foreach (var (sub, setting, value, _) in Settings)
        {
            try { plans.WriteAc(PlanId, sub, setting, value); }
            catch (InvalidOperationException) { /* setting absent on this platform; others still apply */ }
        }
        plans.SetActive(PlanId);
    }

    public override void Restore(Snapshot before)
    {
        if (Guid.TryParse(before["active"], out var prev) && plans.Exists(prev)) plans.SetActive(prev);
        else if (plans.Active() == PlanId) plans.SetActive(Balanced);
        if (before["existed"] == "0" && plans.Exists(PlanId) && plans.Active() != PlanId) plans.Delete(PlanId);
    }
}

/// <summary>One NVIDIA global 3D setting.</summary>
public sealed class NvidiaSettingTweak(
    INvidiaSettings nv, string id, string title, string description, string impact,
    uint settingId, uint desired, Func<uint?, string> describe, bool recommended = true) : Tweak
{
    public override string Id => id;
    public override string Title => title;
    public override string Description => description;
    public override string ExpectedImpact => impact;
    public override string Category => "GPU";
    public override bool RequiresAdmin => true;
    public override bool Recommended => recommended;
    public uint SettingId => settingId;

    public override TweakState Read()
    {
        if (!nv.Available(out var why)) return new(TweakStatus.NotApplicable, "No NVIDIA driver", why);
        var v = nv.Get(settingId);
        return new(v == desired ? TweakStatus.Applied : TweakStatus.NotApplied, describe(v));
    }

    public override Snapshot Capture() => Snapshot.Of(("value", nv.Get(settingId)?.ToString(CultureInfo.InvariantCulture)));
    public override void Apply() => nv.Set(settingId, desired);

    public override void Restore(Snapshot before)
    {
        if (uint.TryParse(before["value"], NumberStyles.None, CultureInfo.InvariantCulture, out var v)) nv.Set(settingId, v);
        else nv.Reset(settingId);
    }
}

/// <summary>Switches the laptop firmware's fan/power profile to its performance mode.</summary>
public sealed class VendorPerformanceTweak(IVendorPerformance vendor) : Tweak
{
    public override string Id => "vendor-performance-mode";
    public override string Title => $"{vendor.Vendor} performance mode";
    public override string Category => "Laptop";
    public override bool RequiresAdmin => true;
    public override string Description =>
        $"Sets the laptop's firmware fan profile to {Name(vendor.PerformanceValue)}, the same switch as in {vendor.Vendor}'s control app. " +
        "It raises the CPU and GPU power limits and runs the fans harder. Windows' own power settings can't do this.";
    public override string ExpectedImpact => "Often the biggest single gain on a laptop: 10–30% in demanding games. Louder fans.";

    private string Name(int v) => vendor.Modes.FirstOrDefault(m => m.Value == v).Name ?? $"mode {v}";

    public override TweakState Read()
    {
        var m = vendor.Get();
        if (m is null) return new(TweakStatus.NotApplicable, "Unknown", "Couldn't read the firmware mode.");
        return new(m == vendor.PerformanceValue ? TweakStatus.Applied : TweakStatus.NotApplied, Name(m.Value));
    }

    public override Snapshot Capture() => Snapshot.Of(("mode", vendor.Get()?.ToString(CultureInfo.InvariantCulture)));
    public override void Apply() => vendor.Set(vendor.PerformanceValue);

    public override void Restore(Snapshot before)
    {
        if (int.TryParse(before["mode"], out var m)) vendor.Set(m);
    }
}

/// <summary>"Enhance pointer precision" off: raw, 1:1 mouse movement for aiming.</summary>
public sealed class MouseAccelerationTweak(IInputApi input) : Tweak
{
    public override string Id => "mouse-acceleration-off";
    public override string Title => "Mouse acceleration off";
    public override string Category => "Input";
    public override string Description =>
        "Turns off \"Enhance pointer precision\", so the cursor moves the same distance for the same hand movement no matter how fast you flick. " +
        "Same as Settings → Bluetooth & devices → Mouse → Additional mouse settings.";
    public override string ExpectedImpact => "Consistent aim and muscle memory in games that use the Windows cursor. No FPS change.";

    public override TweakState Read()
    {
        var (t1, t2, a) = input.GetMouse();
        return a == 0 ? new(TweakStatus.Applied, "Off") : new(TweakStatus.NotApplied, $"On (thresholds {t1}/{t2})");
    }

    public override Snapshot Capture()
    {
        var (t1, t2, a) = input.GetMouse();
        return Snapshot.Of(("t1", t1.ToString(CultureInfo.InvariantCulture)), ("t2", t2.ToString(CultureInfo.InvariantCulture)), ("a", a.ToString(CultureInfo.InvariantCulture)));
    }

    public override void Apply() => input.SetMouse(0, 0, 0);

    public override void Restore(Snapshot before)
        => input.SetMouse(int.Parse(before["t1"]!, CultureInfo.InvariantCulture), int.Parse(before["t2"]!, CultureInfo.InvariantCulture), int.Parse(before["a"]!, CultureInfo.InvariantCulture));
}

/// <summary>
/// Disables a program that starts with Windows, exactly like Task Manager → Startup apps → Disable
/// (StartupApproved flag; the program's own Run entry is left in place).
/// </summary>
public sealed class StartupItemTweak(IRegistryStore reg, StartupItem item) : Tweak
{
    public const string IdValue = "startup-disable";

    public override string Id => IdValue;
    public override string? Target => item.Target;
    public override string? TargetLabel => item.Name;
    public override string Title => $"Don't start {item.Name} with Windows";
    public override string Category => "Startup";
    public override bool RequiresAdmin => item.Hive == RegHive.LocalMachine;
    public override bool Recommended => false; // the user decides which apps they need
    public override string Description => item.Command;
    public override string ExpectedImpact => "Less background CPU, RAM and disk use while you play; faster sign-in.";

    public override TweakState Read() => StartupApps.IsEnabled(reg, item)
        ? new(TweakStatus.NotApplied, "Starts with Windows")
        : new(TweakStatus.Applied, "Disabled");

    public override Snapshot Capture() => RegSnap.Capture(reg, item.Hive, item.ApprovedKey, item.Name);

    public override void Apply()
    {
        // Byte 0: 02 = enabled, 03 = disabled; bytes 4-11: FILETIME it was disabled (Task Manager shows it).
        var b = new byte[12];
        b[0] = 0x03;
        BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(b, 4);
        reg.Set(item.Hive, item.ApprovedKey, item.Name, RegValue.Bin(b));
    }

    public override void Restore(Snapshot before) => RegSnap.Restore(reg, item.Hive, item.ApprovedKey, item.Name, before);
}

public sealed record StartupItem(RegHive Hive, string Name, string Command, string ApprovedKey)
{
    /// <summary>Unique, stable target for the journal.</summary>
    public string Target => $"{(Hive == RegHive.CurrentUser ? "HKCU" : "HKLM")}:{Name}";
}

public static class StartupApps
{
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ApprovedRunKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    public static IReadOnlyList<StartupItem> List(IRegistryStore reg)
    {
        var items = new List<StartupItem>();
        foreach (var hive in new[] { RegHive.CurrentUser, RegHive.LocalMachine })
        {
            IReadOnlyList<string> names;
            try { names = reg.ValueNames(hive, RunKey); } catch { continue; }
            foreach (var n in names)
            {
                if (n.Length == 0 || n.Equals("Headroom", StringComparison.OrdinalIgnoreCase)) continue;
                var cmd = reg.Get(hive, RunKey, n);
                if (cmd is not { Kind: RegKind.String } || IsProtected(n, cmd.Data)) continue;
                items.Add(new StartupItem(hive, n, cmd.Data, ApprovedRunKey));
            }
        }
        return items;
    }

    /// <summary>Windows' own and security components are never offered (Windows Security tray, Defender, system32 tools).</summary>
    public static bool IsProtected(string name, string command) =>
        name.Contains("SecurityHealth", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Defender", StringComparison.OrdinalIgnoreCase) ||
        command.Contains("%windir%", StringComparison.OrdinalIgnoreCase) ||
        command.Contains(@"\Windows\System32", StringComparison.OrdinalIgnoreCase) ||
        command.Contains(@"\Windows Defender", StringComparison.OrdinalIgnoreCase);

    public static bool IsEnabled(IRegistryStore reg, StartupItem item)
    {
        var v = reg.Get(item.Hive, item.ApprovedKey, item.Name);
        if (v is not { Kind: RegKind.Binary } || v.Data.Length < 2) return true;
        return (Convert.ToByte(v.Data[..2], 16) & 1) == 0; // even first byte (02, 06) = enabled
    }

    public static StartupItem? Find(IRegistryStore reg, string target)
        => List(reg).FirstOrDefault(i => i.Target == target);
}

/// <summary>
/// Adds one compatibility flag to a program's AppCompat "Layers" string (what the exe's Properties →
/// Compatibility tab writes), keeping any flags already there.
/// </summary>
public sealed class CompatFlagTweak(
    string id, string title, string description, string impact,
    IRegistryStore reg, string exePath, string flag) : Tweak
{
    public const string LayersKey = @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";

    public override string Id => id;
    public override string Title => title;
    public override string Description => description;
    public override string ExpectedImpact => impact;
    public override string Category => "Game";
    public override bool Recommended => false;
    public override string? Target => exePath;
    public override string? TargetLabel => Path.GetFileName(exePath);

    private static List<string> Flags(string? s) =>
        (s ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(f => f != "~").ToList();

    public override TweakState Read()
    {
        var v = reg.Get(RegHive.CurrentUser, LayersKey, exePath);
        return Flags(v?.Data).Contains(flag, StringComparer.OrdinalIgnoreCase)
            ? new(TweakStatus.Applied, "Set")
            : new(TweakStatus.NotApplied, "Windows default");
    }

    public override Snapshot Capture() => RegSnap.Capture(reg, RegHive.CurrentUser, LayersKey, exePath);

    public override void Apply()
    {
        var flags = Flags(reg.Get(RegHive.CurrentUser, LayersKey, exePath)?.Data);
        if (!flags.Contains(flag, StringComparer.OrdinalIgnoreCase)) flags.Add(flag);
        reg.Set(RegHive.CurrentUser, LayersKey, exePath, RegValue.Str("~ " + string.Join(' ', flags)));
    }

    public override void Restore(Snapshot before) => RegSnap.Restore(reg, RegHive.CurrentUser, LayersKey, exePath, before);
}
