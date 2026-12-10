namespace Headroom.Core.Tweaks;

/// <summary>
/// Safe: instant, exact revert (may still need admin, see <see cref="Tweak.RequiresAdmin"/>).
/// NeedsReboot: takes effect after a restart; a restore point is made first. GuidanceOnly: never applied.
/// </summary>
public enum TweakTier { Safe, NeedsReboot, GuidanceOnly }

public enum TweakStatus { NotApplied, Applied, NotApplicable }

/// <summary>What the system looks like right now for this tweak.</summary>
public sealed record TweakState(TweakStatus Status, string Current, string? Reason = null);

/// <summary>
/// Opaque, serializable record of the exact prior state, captured before a change.
/// Only the tweak that wrote it interprets it.
/// </summary>
public sealed record Snapshot(Dictionary<string, string?> Values)
{
    public static Snapshot Of(params (string key, string? value)[] pairs)
        => new(pairs.ToDictionary(p => p.key, p => p.value));

    public string? this[string key] => Values.TryGetValue(key, out var v) ? v : null;
}

/// <summary>
/// One reversible change. Every tweak must be able to read its state, capture the prior state,
/// apply itself, and restore exactly what it captured.
/// </summary>
public abstract class Tweak
{
    /// <summary>Stable identifier, stored in the journal. Never rename.</summary>
    public abstract string Id { get; }
    public abstract string Title { get; }
    public abstract string Description { get; }
    public abstract string ExpectedImpact { get; }
    public virtual TweakTier Tier => TweakTier.Safe;

    /// <summary>False for troubleshooting-only tweaks that most PCs should leave alone.</summary>
    public virtual bool Recommended => true;

    /// <summary>Machine-wide settings need administrator rights. NeedsReboot tweaks always do.</summary>
    public virtual bool RequiresAdmin => Tier == TweakTier.NeedsReboot;

    /// <summary>Group shown in the Optimize page (Power, CPU, GPU, Laptop, Input, Windows, Background, Startup).</summary>
    public virtual string Category => "Windows";

    /// <summary>For per-item tweaks (a game's exe path, a display device). Null for global tweaks.</summary>
    public virtual string? Target => null;

    /// <summary>Human-readable target (e.g. "game.exe"), for the UI.</summary>
    public virtual string? TargetLabel => Target;

    /// <summary>Identity of "this change": two tweaks with the same key touch the same setting.</summary>
    public string Key => Target is null ? Id : $"{Id}|{Target}";

    public abstract TweakState Read();
    public abstract Snapshot Capture();
    public abstract void Apply();
    public abstract void Restore(Snapshot before);
}
