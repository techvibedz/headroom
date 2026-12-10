namespace Headroom.Core.Tweaks;

public sealed record TweakResult(bool Ok, string Message);

/// <summary>Creates a Windows System Restore point. Returns (created, explanation).</summary>
public interface IRestorePoints
{
    (bool Ok, string Message) TryCreate(string description);
}

/// <summary>
/// Applies and reverts tweaks through the journal. Guarantees:
///  • the prior state is on disk before anything changes;
///  • a change that doesn't verify is rolled back immediately;
///  • one active change per setting (no stacking, so revert is always exact);
///  • Safe tweaks need nothing; NeedsReboot tweaks need admin and get a System Restore point first (when Windows allows);
///  • GuidanceOnly tweaks are never applied.
/// </summary>
public sealed class TweakEngine(
    TweakJournal journal,
    Func<string, string?, Tweak?> resolve,
    Func<DateTime>? clock = null,
    Func<bool>? isElevated = null,
    IRestorePoints? restorePoints = null)
{
    private readonly Func<DateTime> _now = clock ?? (() => DateTime.UtcNow);
    private readonly Func<bool> _elevated = isElevated ?? (() => Frames.FrameCapture.IsElevated);

    public TweakJournal Journal => journal;

    public IReadOnlyList<ActiveTweak> Active() => journal.Active();

    public ActiveTweak? ActiveFor(Tweak t) => journal.Active().FirstOrDefault(a => a.Key == t.Key);

    public TweakResult Apply(Tweak t, string? source = null)
    {
        if (t.Tier == TweakTier.GuidanceOnly)
            return new(false, "This is guidance only — Headroom never changes it for you.");
        if (t.RequiresAdmin && !_elevated())
            return new(false, "Needs administrator rights. Use \"Relaunch as admin\" at the top.");
        if (ActiveFor(t) != null)
            return new(false, "Headroom already applied this. Revert it first.");

        TweakState state;
        try { state = t.Read(); }
        catch (Exception e) { return new(false, "Couldn't read the current setting: " + e.Message); }

        if (state.Status == TweakStatus.NotApplicable) return new(false, state.Reason ?? "Not applicable on this PC.");
        if (state.Status == TweakStatus.Applied) return new(true, "Already set — nothing to change.");

        Snapshot before;
        try { before = t.Capture(); }
        catch (Exception e) { return new(false, "Couldn't record the current setting, so nothing was changed: " + e.Message); }

        var restoreNote = "";
        if (t.Tier == TweakTier.NeedsReboot && restorePoints != null)
        {
            var (ok, msg) = restorePoints.TryCreate($"Headroom: {t.Title}");
            restoreNote = ok ? " System Restore point created first." : $" (No restore point: {msg} The journal can still undo this.)";
        }

        var entry = new JournalEntry(Guid.NewGuid(), _now(), JournalOp.Apply, t.Id, t.Target, Describe(t), before, Source: source);
        journal.Append(entry); // write-ahead

        try
        {
            t.Apply();
            var after = t.Read();
            if (after.Status != TweakStatus.Applied)
                throw new InvalidOperationException($"The change didn't take effect (now: {after.Current}).");
            var reboot = t.Tier == TweakTier.NeedsReboot ? " Restart Windows for it to take effect." : "";
            return new(true, $"Applied. Now: {after.Current}.{reboot}{restoreNote}");
        }
        catch (Exception e)
        {
            string rollback;
            try { t.Restore(before); rollback = "rolled back"; }
            catch (Exception re) { rollback = "rollback also failed: " + re.Message; }
            journal.Append(new JournalEntry(Guid.NewGuid(), _now(), JournalOp.Failed, t.Id, t.Target, Describe(t),
                RefersTo: entry.Id, Detail: $"{e.Message} ({rollback})"));
            return new(false, $"{e.Message} Nothing was left changed ({rollback}).");
        }
    }

    public TweakResult Revert(ActiveTweak a)
    {
        var t = resolve(a.TweakId, a.Target);
        if (t == null) return new(false, $"Don't know how to revert \"{a.Title}\" — this version of Headroom doesn't include that tweak.");
        if (t.RequiresAdmin && !_elevated())
            return new(false, $"Reverting \"{a.Title}\" needs administrator rights. Use \"Relaunch as admin\".");
        try
        {
            t.Restore(a.Before);
        }
        catch (Exception e)
        {
            return new(false, $"Revert of \"{a.Title}\" failed: {e.Message} It is still listed as applied.");
        }
        journal.Append(new JournalEntry(Guid.NewGuid(), _now(), JournalOp.Reverted, a.TweakId, a.Target, a.Title, RefersTo: a.ApplyId));
        return new(true, $"Reverted \"{a.Title}\"." + (t.Tier == TweakTier.NeedsReboot ? " Restart Windows for it to take effect." : ""));
    }

    /// <summary>Reverts every active change, newest first.</summary>
    public IReadOnlyList<TweakResult> RevertAll()
        => journal.Active().OrderByDescending(a => a.AppliedUtc).Select(Revert).ToList();

    private static string Describe(Tweak t) => t.TargetLabel is { } l ? $"{t.Title} — {l}" : t.Title;
}
