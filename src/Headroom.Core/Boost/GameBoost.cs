using System.Text.Json;
using Headroom.Core.Tweaks;

namespace Headroom.Core.Boost;

public sealed record ProcInfo(int Pid, string Name, long StartTicks);

/// <summary>Everything Game Boost does to the live system, behind one interface so the engine is testable.</summary>
public interface IBoostPlatform
{
    IReadOnlyList<ProcInfo> Processes();
    string? PathOf(int pid);
    bool IsAlive(int pid, long startTicks);
    int? ForegroundPid();
    /// <summary>Win32 priority class (0x20 normal, 0x80 high, 0x4000 below normal …), or null if access denied.</summary>
    int? GetPriority(int pid);
    bool SetPriority(int pid, int priorityClass);
    /// <summary>true = EcoQoS (efficiency cores, low clocks); false = never throttle; null = let Windows decide.</summary>
    bool SetThrottling(int pid, bool? throttle);
    bool IsServiceRunning(string name);
    bool StopService(string name);
    bool StartService(string name);
    bool PurgeStandbyList();
}

public static class PriorityClass
{
    public const int Idle = 0x40, BelowNormal = 0x4000, Normal = 0x20, AboveNormal = 0x8000, High = 0x80;

    public static string Name(int c) => c switch
    {
        Idle => "Idle", BelowNormal => "Below normal", Normal => "Normal", AboveNormal => "Above normal", High => "High", 0x100 => "Realtime", _ => $"0x{c:X}",
    };
}

public sealed class BoostOptions
{
    /// <summary>Game: High priority, never power-throttled.</summary>
    public bool PrioritizeGame { get; set; } = true;
    /// <summary>Browsers, launchers, sync and chat apps: Below normal + EcoQoS.</summary>
    public bool ThrottleBackground { get; set; } = true;
    /// <summary>Pause Windows Search indexing and Delivery Optimization (admin).</summary>
    public bool PauseServices { get; set; } = true;
    /// <summary>Free cached memory pages before the game loads more (admin).</summary>
    public bool PurgeStandby { get; set; } = true;
    /// <summary>Switch to the Headroom Gaming (or High performance) plan while playing.</summary>
    public bool SwitchPowerPlan { get; set; } = true;
    /// <summary>Laptop firmware Performance mode while playing (admin).</summary>
    public bool VendorPerformance { get; set; } = true;
}

/// <summary>What was changed for one boost, persisted so a crash can be undone on the next start.</summary>
public sealed class BoostSession
{
    public sealed record ProcChange(int Pid, string Name, long StartTicks, int? PrevPriority, bool Throttled);

    public int GamePid { get; set; }
    public string GameName { get; set; } = "";
    public long GameStart { get; set; }
    public DateTime Started { get; set; }
    public List<ProcChange> Processes { get; set; } = [];
    public List<string> StoppedServices { get; set; } = [];
    public string? PreviousPlan { get; set; }
    public int? PreviousVendorMode { get; set; }
}

public sealed record BoostEvent(bool Started, string Message);

/// <summary>
/// Game Boost: while a game runs, the game gets the CPU and everything else gets out of the way; when it exits,
/// every change is put back. All changes are live (priorities, EcoQoS, paused services, power plan) — nothing is
/// written to the registry, and the session file lets a crash be undone on the next start.
/// </summary>
public sealed class GameBoost(IBoostPlatform os, IPowerPlanApi? plans, IVendorPerformance? vendor, string sessionPath)
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Headroom", "boost-session.json");

    /// <summary>Background programs that never need full speed while you play. Voice chat (Discord) is deliberately absent.</summary>
    public static readonly IReadOnlySet<string> BackgroundApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "opera", "opera_gx", "brave", "vivaldi",
        "OneDrive", "Dropbox", "GoogleDriveFS", "Teams", "ms-teams", "Slack", "Zoom",
        "EpicGamesLauncher", "EpicWebHelper", "steamwebhelper", "EADesktop", "EABackgroundService", "upc", "UbisoftConnect",
        "Battle.net", "GalaxyClient", "RiotClientServices", "XboxPcApp",
        "Widgets", "WidgetService", "PhoneExperienceHost", "SearchApp", "SearchHost", "OfficeClickToRun", "Adobe Desktop Service", "CCXProcess",
        "AdobeIPCBroker", "AdobeCollabSync", "Creative Cloud",
    };

    /// <summary>Lowered in priority only (EcoQoS can make audio crackle).</summary>
    public static readonly IReadOnlySet<string> PriorityOnlyApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Spotify", "Music.UI", "vlc",
    };

    public static readonly IReadOnlyList<string> PausableServices = ["WSearch", "DoSvc"];

    private static readonly string[] LibraryMarkers =
    [
        @"\steamapps\common\", @"\Epic Games\", @"\XboxGames\", @"\Riot Games\", @"\GOG Games\", @"\GOG Galaxy\Games\",
        @"\EA Games\", @"\Electronic Arts\", @"\Ubisoft Game Launcher\games\", @"\Battle.net\", @"\Blizzard\",
        @"\Rockstar Games\", @"\Overwatch\", @"\Call of Duty\", @"\Minecraft\",
    ];

    private static readonly string[] NotGames =
    [
        "UnityCrashHandler64", "UnityCrashHandler32", "CrashReportClient", "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService",
        "steam", "steamwebhelper", "EpicGamesLauncher", "RiotClientServices", "Battle.net", "Agent", "vc_redist.x64", "dxsetup",
        "UE4PrereqSetup_x64", "UEPrereqSetup_x64", "launcher", "Launcher",
    ];

    private readonly object _gate = new();
    private BoostSession? _session;

    public BoostOptions Options { get; set; } = new();
    public bool Active => _session != null;
    public string? GameName => _session?.GameName;
    public DateTime? Since => _session?.Started;
    public int ChangedProcesses => _session?.Processes.Count ?? 0;
    public IReadOnlyList<string> PausedServices => _session?.StoppedServices ?? [];

    /// <summary>Does this exe look like a game? Profiles count; so do games in a known store library folder.</summary>
    public static bool LooksLikeGame(string? path, IEnumerable<string> profilePaths)
    {
        if (string.IsNullOrEmpty(path)) return false;
        if (profilePaths.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase))) return true;
        var name = Path.GetFileNameWithoutExtension(path);
        if (NotGames.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))) return false;
        if (name.Contains("crash", StringComparison.OrdinalIgnoreCase) || name.Contains("setup", StringComparison.OrdinalIgnoreCase)) return false;
        return LibraryMarkers.Any(m => path.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Call every couple of seconds. Starts a boost when a game is in the foreground (or <paramref name="presentingPid"/>
    /// is a game the frame tracker saw rendering), ends it when that game exits.
    /// </summary>
    public BoostEvent? Tick(IEnumerable<string> profilePaths, int? presentingPid = null)
    {
        lock (_gate)
        {
            if (_session is { } s)
            {
                if (os.IsAlive(s.GamePid, s.GameStart)) return null;
                var name = s.GameName;
                var restored = RestoreSession(s);
                return new BoostEvent(false, $"{name} closed — boost ended, {restored} restored.");
            }

            var profiles = profilePaths as IReadOnlyCollection<string> ?? profilePaths.ToList();
            foreach (var pid in new[] { os.ForegroundPid(), presentingPid }.OfType<int>().Distinct())
            {
                if (pid == Environment.ProcessId) continue;
                var path = os.PathOf(pid);
                if (!LooksLikeGame(path, profiles)) continue;
                var proc = os.Processes().FirstOrDefault(p => p.Pid == pid);
                if (proc is null) continue;
                return Start(proc);
            }
            return null;
        }
    }

    /// <summary>Boost a specific process now (the "Boost this game" button).</summary>
    public BoostEvent Start(ProcInfo game)
    {
        lock (_gate)
        {
            if (_session is { } cur) RestoreSession(cur);
            var s = new BoostSession { GamePid = game.Pid, GameName = game.Name, GameStart = game.StartTicks, Started = DateTime.Now };
            _session = s;
            Save(s); // write first: if anything below crashes, the next start still knows to look

            var notes = new List<string>();

            if (Options.PrioritizeGame)
            {
                var prev = os.GetPriority(game.Pid);
                var ok = os.SetPriority(game.Pid, PriorityClass.High);
                os.SetThrottling(game.Pid, false);
                s.Processes.Add(new(game.Pid, game.Name, game.StartTicks, ok ? prev : null, true));
                notes.Add(ok ? "game at High priority" : "game priority unchanged (access denied)");
            }

            if (Options.ThrottleBackground)
            {
                var n = 0;
                foreach (var p in os.Processes())
                {
                    if (p.Pid == game.Pid) continue;
                    var eco = BackgroundApps.Contains(p.Name);
                    if (!eco && !PriorityOnlyApps.Contains(p.Name)) continue;
                    var prev = os.GetPriority(p.Pid);
                    if (prev is null) continue;
                    var lowered = prev == PriorityClass.Normal && os.SetPriority(p.Pid, PriorityClass.BelowNormal);
                    var throttled = eco && os.SetThrottling(p.Pid, true);
                    if (lowered || throttled)
                    {
                        s.Processes.Add(new(p.Pid, p.Name, p.StartTicks, lowered ? prev : null, throttled));
                        n++;
                    }
                }
                if (n > 0) notes.Add($"{n} background processes slowed");
            }
            Save(s);

            if (Options.PauseServices)
            {
                foreach (var svc in PausableServices)
                    if (os.IsServiceRunning(svc) && os.StopService(svc)) s.StoppedServices.Add(svc);
                if (s.StoppedServices.Count > 0) notes.Add($"paused {string.Join(", ", s.StoppedServices)}");
                Save(s);
            }

            if (Options.SwitchPowerPlan && plans != null)
            {
                var target = plans.Exists(GamingPowerPlanTweak.PlanId) ? GamingPowerPlanTweak.PlanId
                           : plans.Exists(GamingPowerPlanTweak.HighPerformance) ? GamingPowerPlanTweak.HighPerformance : (Guid?)null;
                var active = plans.Active();
                if (target is { } t && active is { } a && a != t)
                {
                    try
                    {
                        plans.SetActive(t);
                        s.PreviousPlan = a.ToString();
                        notes.Add(t == GamingPowerPlanTweak.PlanId ? "Headroom Gaming plan" : "High performance plan");
                    }
                    catch (InvalidOperationException) { }
                }
                Save(s);
            }

            if (Options.VendorPerformance && vendor != null)
            {
                try
                {
                    var m = vendor.Get();
                    if (m is { } mode && mode != vendor.PerformanceValue)
                    {
                        vendor.Set(vendor.PerformanceValue);
                        s.PreviousVendorMode = mode;
                        notes.Add($"{vendor.Vendor} Performance mode");
                    }
                }
                catch (Exception) { }
                Save(s);
            }

            if (Options.PurgeStandby && os.PurgeStandbyList()) notes.Add("memory cache freed");

            return new BoostEvent(true, $"Boosting {game.Name}: " + (notes.Count == 0 ? "nothing to change." : string.Join(", ", notes) + "."));
        }
    }

    /// <summary>End the boost now and put everything back.</summary>
    public BoostEvent? Stop()
    {
        lock (_gate)
        {
            if (_session is not { } s) return null;
            var n = RestoreSession(s);
            return new BoostEvent(false, $"Boost ended — {n} restored.");
        }
    }

    /// <summary>Call once at startup: undo a boost that was running when Headroom (or Windows) stopped.</summary>
    public string? RecoverFromCrash()
    {
        lock (_gate)
        {
            if (_session != null || !File.Exists(sessionPath)) return null;
            BoostSession? s;
            try { s = JsonSerializer.Deserialize<BoostSession>(File.ReadAllText(sessionPath)); }
            catch { s = null; }
            if (s is null) { TryDelete(); return null; }
            var n = RestoreSession(s);
            return $"Undid an unfinished boost of {s.GameName} ({n} restored).";
        }
    }

    private string RestoreSession(BoostSession s)
    {
        var count = 0;
        foreach (var p in s.Processes)
        {
            if (!os.IsAlive(p.Pid, p.StartTicks)) continue; // gone, or the PID now belongs to something else
            if (p.PrevPriority is { } prev && os.SetPriority(p.Pid, prev)) count++;
            if (p.Throttled) os.SetThrottling(p.Pid, null);
        }
        foreach (var svc in s.StoppedServices)
            if (os.StartService(svc)) count++;
        if (s.PreviousPlan is { } plan && plans != null && Guid.TryParse(plan, out var g) && plans.Exists(g))
        {
            try { plans.SetActive(g); count++; } catch (InvalidOperationException) { }
        }
        if (s.PreviousVendorMode is { } mode && vendor != null)
        {
            try { vendor.Set(mode); count++; } catch (Exception) { }
        }
        _session = null;
        TryDelete();
        return count == 1 ? "1 change" : $"{count} changes";
    }

    private void Save(BoostSession s)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(sessionPath)!);
            var tmp = sessionPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s));
            File.Move(tmp, sessionPath, overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void TryDelete()
    {
        try { File.Delete(sessionPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
