using System.Diagnostics;
using System.Text.Json;
using Headroom.Core.Tweaks;

namespace Headroom.Core.Profiles;

/// <summary>"While this game runs, apply these Safe tweaks; when it exits, undo them."</summary>
public sealed class GameProfile
{
    public string ExePath { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public List<string> TweakIds { get; set; } = [];

    public string Name => Path.GetFileName(ExePath);
}

public sealed class ProfileStore(string path)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Headroom", "profiles.json");

    public List<GameProfile> Load()
    {
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<List<GameProfile>>(File.ReadAllText(path), Json) ?? []; }
        catch (JsonException) { return []; }
    }

    public void Save(IEnumerable<GameProfile> profiles)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(profiles.ToList(), Json));
        File.Move(tmp, path, overwrite: true);
    }
}

public interface IProcessProbe
{
    /// <summary>Which of these exe paths are running right now (case-insensitive full-path match).</summary>
    IReadOnlySet<string> Running(IEnumerable<string> exePaths);
}

public sealed class WindowsProcessProbe : IProcessProbe
{
    public IReadOnlySet<string> Running(IEnumerable<string> exePaths)
    {
        var wanted = exePaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Cheap name match first; only resolve full paths for the few processes whose name matches.
        foreach (var byName in wanted.GroupBy(p => Path.GetFileNameWithoutExtension(p), StringComparer.OrdinalIgnoreCase))
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(byName.Key); } catch { continue; }
            foreach (var p in procs)
            {
                using (p)
                {
                    var path = Native.Win32.ProcessImagePath(p.Id);
                    if (path != null && wanted.Contains(path)) result.Add(path);
                }
            }
        }
        return result;
    }
}

public sealed record ProfileChange(bool Applied, string Game, string Message);

/// <summary>
/// Keeps the system in the state the running games' profiles ask for. Stateless by design: the journal is the
/// state. Each tick computes the set of tweaks any running, enabled profile wants; applies missing ones
/// (tagged as profile-owned) and reverts profile-owned ones no running profile wants any more.
/// So a crash or reboot mid-game self-heals on the next tick, and changes the user made by hand are never touched.
/// </summary>
public sealed class ProfileRunner(TweakEngine engine, TweakCatalog catalog, IProcessProbe probe)
{
    public const string SourcePrefix = "profile:";

    public IReadOnlyList<ProfileChange> Tick(IReadOnlyList<GameProfile> profiles)
    {
        var changes = new List<ProfileChange>();
        var enabled = profiles.Where(p => p.Enabled && p.ExePath.Length > 0).ToList();
        var running = enabled.Count == 0 ? new HashSet<string>() : probe.Running(enabled.Select(p => p.ExePath));
        var live = enabled.Where(p => running.Contains(p.ExePath)).ToList();

        // tweak id → first running game that wants it
        var wanted = new Dictionary<string, GameProfile>();
        foreach (var p in live)
            foreach (var id in p.TweakIds)
                wanted.TryAdd(id, p);

        // 1. Undo profile-owned changes nobody needs any more (game exited, profile disabled/removed, or crash recovery).
        foreach (var a in engine.Active().Where(a => a.Source?.StartsWith(SourcePrefix, StringComparison.Ordinal) == true))
        {
            if (wanted.ContainsKey(a.TweakId)) continue;
            var game = a.Source![SourcePrefix.Length..];
            var r = engine.Revert(a);
            changes.Add(new ProfileChange(false, game, r.Ok ? $"{game} closed — undid \"{a.Title}\"." : r.Message));
        }

        // 2. Apply what running games want and isn't already in place.
        foreach (var (id, profile) in wanted)
        {
            var t = catalog.Resolve(id, null);
            if (t is null || t.Tier != TweakTier.Safe || t.Target != null) continue; // profiles only drive global Safe tweaks
            if (engine.ActiveFor(t) != null) continue;                                // already applied (by user or another profile)
            TweakStatus status;
            try { status = t.Read().Status; } catch { continue; }
            if (status != TweakStatus.NotApplied) continue;                          // already set, or n/a

            var r = engine.Apply(t, SourcePrefix + profile.Name);
            changes.Add(new ProfileChange(true, profile.Name, r.Ok ? $"{profile.Name} started — applied \"{t.Title}\"." : $"{profile.Name}: {r.Message}"));
        }
        return changes;
    }
}
