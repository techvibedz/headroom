namespace Headroom.Core.Tweaks;

/// <summary>Exact capture/restore of one registry value, including "it didn't exist".</summary>
internal static class RegSnap
{
    public static Snapshot Capture(IRegistryStore reg, RegHive hive, string key, string name)
    {
        var v = reg.Get(hive, key, name);
        return v is null
            ? Snapshot.Of(("exists", "0"))
            : Snapshot.Of(("exists", "1"), ("kind", v.Kind.ToString()), ("data", v.Data));
    }

    public static void Restore(IRegistryStore reg, RegHive hive, string key, string name, Snapshot s)
    {
        if (s["exists"] == "1")
            reg.Set(hive, key, name, new RegValue(Enum.Parse<RegKind>(s["kind"]!), s["data"]!));
        else
            reg.Delete(hive, key, name);
    }
}

/// <summary>Sets one DWORD registry value.</summary>
public sealed class RegistryDwordTweak(
    string id, string title, string description, string impact,
    IRegistryStore reg, RegHive hive, string key, string name,
    uint desired, uint? windowsDefault, Func<uint, string> describe,
    TweakTier tier = TweakTier.Safe, bool recommended = true,
    string category = "Windows", bool admin = false, string? target = null, string? targetLabel = null) : Tweak
{
    public override TweakTier Tier => tier;
    public override bool Recommended => recommended;
    public override string Category => category;
    public override bool RequiresAdmin => admin || tier == TweakTier.NeedsReboot;
    public override string? Target => target;
    public override string? TargetLabel => targetLabel ?? target;
    public override string Id => id;
    public override string Title => title;
    public override string Description => description;
    public override string ExpectedImpact => impact;

    public override TweakState Read()
    {
        var v = reg.Get(hive, key, name);
        if (v is { Kind: not RegKind.Dword })
            return new(TweakStatus.NotApplicable, "Unexpected value type", "The setting exists with a type Headroom doesn't manage; left untouched.");
        if (v is null)
        {
            if (windowsDefault is not { } d) return new(TweakStatus.NotApplied, "Not set");
            return new(d == desired ? TweakStatus.Applied : TweakStatus.NotApplied, $"{describe(d)} (Windows default)");
        }
        return new(v.AsDword == desired ? TweakStatus.Applied : TweakStatus.NotApplied, describe(v.AsDword));
    }

    public override Snapshot Capture() => RegSnap.Capture(reg, hive, key, name);
    public override void Apply() => reg.Set(hive, key, name, RegValue.Dword(desired));
    public override void Restore(Snapshot before) => RegSnap.Restore(reg, hive, key, name, before);
}

/// <summary>
/// Sets one field inside a "Key=Value;Key=Value;" registry string (the format DirectX user settings use),
/// preserving every other field.
/// </summary>
public sealed class StringFieldTweak(
    string id, string title, string description, string impact,
    IRegistryStore reg, RegHive hive, string key, string name,
    string field, string desired, string? target = null, string? targetLabel = null, string category = "Windows") : Tweak
{
    public override string Category => category;
    public override string Id => id;
    public override string Title => title;
    public override string Description => description;
    public override string ExpectedImpact => impact;
    public override string? Target => target;
    public override string? TargetLabel => targetLabel ?? target;

    public override TweakState Read()
    {
        var v = reg.Get(hive, key, name);
        if (v is { Kind: not RegKind.String })
            return new(TweakStatus.NotApplicable, "Unexpected value type", "The setting exists with a type Headroom doesn't manage; left untouched.");
        var fields = Parse(v?.Data);
        if (!fields.TryGetValue(field, out var cur)) return new(TweakStatus.NotApplied, "Not set (Windows default)");
        return new(cur == desired ? TweakStatus.Applied : TweakStatus.NotApplied, $"{field}={cur}");
    }

    public override Snapshot Capture() => RegSnap.Capture(reg, hive, key, name);

    public override void Apply()
    {
        var fields = Parse(reg.Get(hive, key, name)?.Data);
        fields[field] = desired;
        reg.Set(hive, key, name, RegValue.Str(Format(fields)));
    }

    public override void Restore(Snapshot before) => RegSnap.Restore(reg, hive, key, name, before);

    internal static Dictionary<string, string> Parse(string? s)
    {
        // Keep insertion order so untouched fields are written back where they were.
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(s)) return d;
        foreach (var part in s.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0) d[part[..eq].Trim()] = part[(eq + 1)..].Trim();
        }
        return d;
    }

    internal static string Format(Dictionary<string, string> d) => string.Concat(d.Select(kv => $"{kv.Key}={kv.Value};"));
}

/// <summary>Windows 11 Settings → Power → Power mode, for the power source currently in use.</summary>
public sealed class PowerModeTweak(IPowerApi power) : Tweak
{
    public override string Category => "Power";
    public static readonly Guid BestPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");

    public override string Id => "power-mode-best-performance";
    public override string Title => "Power mode: Best performance";
    public override string Description =>
        "Switches Windows' power mode slider to Best performance, so the CPU boosts sooner and holds higher clocks. " +
        "Windows keeps a separate setting for battery and for plugged-in — apply this while plugged in.";
    public override string ExpectedImpact => "Typically 5–15% in CPU-limited games on laptops. More heat and fan noise.";

    public override TweakState Read()
    {
        var g = power.GetOverlay();
        if (g is null) return new(TweakStatus.NotApplicable, "Unsupported", "This PC doesn't expose Windows 11 power modes.");
        return new(g == BestPerformance ? TweakStatus.Applied : TweakStatus.NotApplied, Name(g.Value));
    }

    public override Snapshot Capture() => Snapshot.Of(("overlay", power.GetOverlay()?.ToString()));
    public override void Apply() => power.SetOverlay(BestPerformance);

    public override void Restore(Snapshot before)
    {
        if (Guid.TryParse(before["overlay"], out var g)) power.SetOverlay(g);
    }

    public static string Name(Guid g) => g.ToString().ToLowerInvariant() switch
    {
        "961cc777-2547-4f9d-8174-7d86181b8a7a" => "Best power efficiency",
        "3af9b8d9-7c97-431d-ad78-34a8bfea439f" => "Better battery",
        "00000000-0000-0000-0000-000000000000" => "Balanced",
        "ded574b5-45a0-4f42-8737-46345c09c238" => "Best performance",
        _ => "Custom",
    };
}

/// <summary>Sets a display to the highest refresh rate its driver offers at the current resolution.</summary>
public sealed class DisplayRefreshTweak(IDisplayApi display, string device) : Tweak
{
    public override string Category => "Display";
    public override string Id => "display-max-refresh";
    public override string? Target => device;
    public override string? TargetLabel => device.Replace(@"\\.\", "");
    public override string Title => $"Max refresh rate ({TargetLabel})";
    public override string Description =>
        "Runs the display at the highest refresh rate it supports at your current resolution. " +
        "The screen may go black for a second while it switches.";
    public override string ExpectedImpact => "The most visible change if it applies: you can see more frames per second.";

    public override TweakState Read()
    {
        var cur = display.Current(device);
        if (cur is null) return new(TweakStatus.NotApplicable, "Unknown", "Couldn't read this display's mode.");
        var max = display.MaxHzAtCurrentResolution(device);
        return max <= cur.Hz
            ? new(TweakStatus.Applied, $"{cur.Hz} Hz (maximum)")
            : new(TweakStatus.NotApplied, $"{cur.Hz} Hz — {max} Hz available");
    }

    public override Snapshot Capture() => Snapshot.Of(("hz", display.Current(device)?.Hz.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    public override void Apply() => display.SetRefreshRate(device, display.MaxHzAtCurrentResolution(device));

    public override void Restore(Snapshot before)
    {
        if (int.TryParse(before["hz"], out var hz) && display.Current(device)?.Hz != hz) display.SetRefreshRate(device, hz);
    }
}
