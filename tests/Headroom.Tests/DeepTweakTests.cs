using Headroom.Core.Boost;
using Headroom.Core.Tweaks;
using Xunit;

namespace Headroom.Tests;

internal sealed class FakePlans : IPowerPlanApi
{
    public Guid? ActiveId = GamingPowerPlanTweak.Balanced;
    public readonly HashSet<Guid> Plans = [GamingPowerPlanTweak.Balanced, GamingPowerPlanTweak.HighPerformance];
    public readonly Dictionary<(Guid, Guid), uint> Ac = new();
    public Guid? CopiedFrom;

    public Guid? Active() => ActiveId;
    public void SetActive(Guid s) { if (!Plans.Contains(s)) throw new InvalidOperationException("no plan"); ActiveId = s; }
    public bool Exists(Guid s) => Plans.Contains(s);
    public void Duplicate(Guid source, Guid newId, string name) { Plans.Add(newId); CopiedFrom = source; }
    public void Delete(Guid s) { if (ActiveId == s) throw new InvalidOperationException("active"); Plans.Remove(s); }
    public uint? ReadAc(Guid scheme, Guid sub, Guid setting) => Ac.TryGetValue((scheme, setting), out var v) ? v : null;
    public void WriteAc(Guid scheme, Guid sub, Guid setting, uint value) => Ac[(scheme, setting)] = value;
}

internal sealed class FakeNvidia : INvidiaSettings
{
    public readonly Dictionary<uint, uint> Values = new();
    public bool Present = true;
    public bool Available(out string? reason) { reason = Present ? null : "no driver"; return Present; }
    public uint? Get(uint id) => Values.TryGetValue(id, out var v) ? v : null;
    public void Set(uint id, uint value) => Values[id] = value;
    public void Reset(uint id) => Values.Remove(id);
}

internal sealed class FakeVendor : IVendorPerformance
{
    public int? Mode = 0;
    public string Vendor => "ASUS";
    public IReadOnlyList<(int Value, string Name)> Modes { get; } = [(2, "Silent"), (0, "Standard"), (1, "Performance")];
    public int PerformanceValue => 1;
    public int? Get() => Mode;
    public void Set(int mode) => Mode = mode;
}

internal sealed class FakeInput : IInputApi
{
    public (int, int, int) Mouse = (6, 10, 1);
    public (int T1, int T2, int Accel) GetMouse() => Mouse;
    public void SetMouse(int t1, int t2, int accel) => Mouse = (t1, t2, accel);
}

public sealed class DeepTweakTests : IDisposable
{
    private readonly FakeRegistry _reg = new();
    private readonly FakePlans _plans = new();
    private readonly FakeNvidia _nv = new();
    private readonly FakeVendor _vendor = new();
    private readonly FakeInput _input = new();
    private readonly TweakCatalog _catalog;
    private readonly string _journalPath = Path.Combine(Path.GetTempPath(), $"hr-deep-{Guid.NewGuid():N}.jsonl");

    public DeepTweakTests() =>
        _catalog = new TweakCatalog(new Platform(_reg, new FakePower(), new FakeDisplay(), _plans, _nv, _vendor, _input));

    public void Dispose() { try { File.Delete(_journalPath); } catch { } }

    private TweakEngine Engine(bool elevated = true) => new(new TweakJournal(_journalPath), _catalog.Resolve, isElevated: () => elevated);

    private Tweak Deep(string id) => _catalog.Deep().Single(t => t.Id == id);

    [Fact]
    public void Power_plan_is_created_tuned_activated_and_fully_removed_on_revert()
    {
        var e = Engine();
        var t = Deep("power-plan-gaming");
        Assert.True(e.Apply(t).Ok);
        Assert.Equal(GamingPowerPlanTweak.PlanId, _plans.ActiveId);
        Assert.Equal(GamingPowerPlanTweak.HighPerformance, _plans.CopiedFrom);
        foreach (var (_, setting, value, _) in GamingPowerPlanTweak.Settings)
            Assert.Equal(value, _plans.Ac[(GamingPowerPlanTweak.PlanId, setting)]);

        Assert.All(e.RevertAll(), r => Assert.True(r.Ok, r.Message));
        Assert.Equal(GamingPowerPlanTweak.Balanced, _plans.ActiveId);
        Assert.DoesNotContain(GamingPowerPlanTweak.PlanId, _plans.Plans);
    }

    [Fact]
    public void Power_plan_falls_back_to_balanced_when_high_performance_is_missing()
    {
        _plans.Plans.Remove(GamingPowerPlanTweak.HighPerformance);
        Assert.True(Engine().Apply(Deep("power-plan-gaming")).Ok);
        Assert.Equal(GamingPowerPlanTweak.Balanced, _plans.CopiedFrom);
    }

    [Fact]
    public void Nvidia_restores_driver_default_when_it_was_not_overridden()
    {
        var e = Engine();
        var t = Deep("nv-power-max");
        Assert.True(e.Apply(t).Ok);
        Assert.Equal(1u, _nv.Values[TweakCatalog.NvPowerMgmt]);
        e.RevertAll();
        Assert.False(_nv.Values.ContainsKey(TweakCatalog.NvPowerMgmt));
    }

    [Fact]
    public void Nvidia_restores_a_previous_explicit_value()
    {
        _nv.Values[TweakCatalog.NvTexQuality] = 0;
        var e = Engine();
        Assert.True(e.Apply(Deep("nv-texture-performance")).Ok);
        Assert.Equal(0x14u, _nv.Values[TweakCatalog.NvTexQuality]);
        e.RevertAll();
        Assert.Equal(0u, _nv.Values[TweakCatalog.NvTexQuality]);
    }

    [Fact]
    public void Nvidia_tweaks_are_not_applicable_without_the_driver()
    {
        _nv.Present = false;
        Assert.Equal(TweakStatus.NotApplicable, Deep("nv-low-latency").Read().Status);
    }

    [Fact]
    public void Deep_tweaks_needing_admin_are_refused_without_it()
    {
        var r = Engine(elevated: false).Apply(Deep("nv-power-max"));
        Assert.False(r.Ok);
        Assert.False(_nv.Values.ContainsKey(TweakCatalog.NvPowerMgmt));
    }

    [Fact]
    public void Vendor_mode_goes_to_performance_and_back()
    {
        _vendor.Mode = 2;
        var e = Engine();
        Assert.True(e.Apply(Deep("vendor-performance-mode")).Ok);
        Assert.Equal(1, _vendor.Mode);
        e.RevertAll();
        Assert.Equal(2, _vendor.Mode);
    }

    [Fact]
    public void Mouse_acceleration_restores_exact_thresholds()
    {
        var e = Engine();
        Assert.True(e.Apply(Deep("mouse-acceleration-off")).Ok);
        Assert.Equal((0, 0, 0), _input.Mouse);
        e.RevertAll();
        Assert.Equal((6, 10, 1), _input.Mouse);
    }

    [Fact]
    public void Mmcss_sets_every_value_and_restores_missing_ones_as_missing()
    {
        const string key = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
        _reg.Set(RegHive.LocalMachine, key, "SystemResponsiveness", RegValue.Dword(20));
        var e = Engine();
        var t = Deep("mmcss-games");
        Assert.Equal(TweakStatus.NotApplied, t.Read().Status);
        Assert.True(e.Apply(t).Ok);
        Assert.Equal("10", _reg.Get(RegHive.LocalMachine, key, "SystemResponsiveness")!.Data);
        Assert.Equal("High", _reg.Get(RegHive.LocalMachine, key + @"\Tasks\Games", "Scheduling Category")!.Data);

        e.RevertAll();
        Assert.Equal("20", _reg.Get(RegHive.LocalMachine, key, "SystemResponsiveness")!.Data);
        Assert.Null(_reg.Get(RegHive.LocalMachine, key + @"\Tasks\Games", "GPU Priority"));
    }

    [Fact]
    public void Startup_item_disable_and_enable_round_trips()
    {
        _reg.Set(RegHive.CurrentUser, StartupApps.RunKey, "Spotify", RegValue.Str(@"C:\Spotify.exe --autostart"));
        _reg.Set(RegHive.CurrentUser, StartupApps.RunKey, "Headroom", RegValue.Str(@"C:\Headroom.exe --tray"));
        var items = _catalog.StartupItems();
        var t = Assert.Single(items); // Headroom itself is never listed
        Assert.Equal("Spotify", t.TargetLabel);
        Assert.Equal(TweakStatus.NotApplied, t.Read().Status);

        var e = Engine(elevated: false); // HKCU: no admin needed
        Assert.True(e.Apply(t).Ok);
        Assert.Equal(TweakStatus.Applied, t.Read().Status);
        Assert.Equal(0x03, _reg.Get(RegHive.CurrentUser, StartupApps.ApprovedRunKey, "Spotify")!.AsBytes[0]);

        // Resolve after "restart" finds it again from the journal.
        Assert.NotNull(_catalog.Resolve(StartupItemTweak.IdValue, t.Target));
        e.RevertAll();
        Assert.Null(_reg.Get(RegHive.CurrentUser, StartupApps.ApprovedRunKey, "Spotify"));
        Assert.Equal(TweakStatus.NotApplied, t.Read().Status);
    }

    [Fact]
    public void Compat_flag_keeps_existing_flags()
    {
        const string exe = @"C:\Games\old.exe";
        _reg.Set(RegHive.CurrentUser, CompatFlagTweak.LayersKey, exe, RegValue.Str("~ RUNASADMIN"));
        var e = Engine();
        var t = _catalog.FullscreenOptimizations(exe);
        Assert.True(e.Apply(t).Ok);
        Assert.Equal("~ RUNASADMIN DISABLEDXMAXIMIZEDWINDOWEDMODE", _reg.Get(RegHive.CurrentUser, CompatFlagTweak.LayersKey, exe)!.Data);
        e.RevertAll();
        Assert.Equal("~ RUNASADMIN", _reg.Get(RegHive.CurrentUser, CompatFlagTweak.LayersKey, exe)!.Data);
    }

    [Fact]
    public void Every_tweak_resolves_from_its_id_and_target()
    {
        const string exe = @"C:\Games\game.exe";
        foreach (var t in _catalog.All().Concat(_catalog.ForGame(exe)))
        {
            var r = _catalog.Resolve(t.Id, t.Target);
            Assert.NotNull(r);
            Assert.Equal(t.Key, r!.Key);
        }
    }

    [Fact]
    public void Ids_are_unique()
    {
        var keys = _catalog.All().Select(t => t.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    [Fact]
    public void Missing_hardware_hides_its_tweaks()
    {
        var bare = new TweakCatalog(new Platform(_reg, new FakePower(), new FakeDisplay()));
        Assert.DoesNotContain(bare.Deep(), t => t.Category is "GPU" or "Laptop" or "Power" || t.Id.StartsWith("mouse"));
    }

    [Fact]
    public void Profiles_never_get_admin_tweaks()
    {
        Assert.All(_catalog.ProfileCandidates(), t => Assert.False(t.RequiresAdmin));
    }
}

internal sealed class FakeBoostOs : IBoostPlatform
{
    public readonly Dictionary<int, (string Name, string Path, int Priority, bool? Throttle)> Procs = new();
    public readonly HashSet<string> Running = ["WSearch", "DoSvc"];
    public int? Foreground;
    public int Purges;

    public void Add(int pid, string name, string path, int prio = PriorityClass.Normal) => Procs[pid] = (name, path, prio, null);

    public IReadOnlyList<ProcInfo> Processes() => Procs.Select(p => new ProcInfo(p.Key, p.Value.Name, p.Key * 10L)).ToList();
    public string? PathOf(int pid) => Procs.TryGetValue(pid, out var p) ? p.Path : null;
    public bool IsAlive(int pid, long start) => Procs.ContainsKey(pid) && (start == 0 || start == pid * 10L);
    public int? ForegroundPid() => Foreground;
    public int? GetPriority(int pid) => Procs.TryGetValue(pid, out var p) ? p.Priority : null;
    public bool SetPriority(int pid, int c) { if (!Procs.TryGetValue(pid, out var p)) return false; Procs[pid] = p with { Priority = c }; return true; }
    public bool SetThrottling(int pid, bool? t) { if (!Procs.TryGetValue(pid, out var p)) return false; Procs[pid] = p with { Throttle = t }; return true; }
    public bool IsServiceRunning(string n) => Running.Contains(n);
    public bool StopService(string n) => Running.Remove(n);
    public bool StartService(string n) => Running.Add(n);
    public bool PurgeStandbyList() { Purges++; return true; }
}

public sealed class GameBoostTests : IDisposable
{
    private readonly FakeBoostOs _os = new();
    private readonly FakePlans _plans = new();
    private readonly FakeVendor _vendor = new();
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"hr-boost-{Guid.NewGuid():N}.json");

    public void Dispose() { try { File.Delete(_path); } catch { } }

    private GameBoost New() => new(_os, _plans, _vendor, _path);

    private void Setup()
    {
        _os.Add(100, "game", @"D:\SteamLibrary\steamapps\common\Game\game.exe");
        _os.Add(200, "chrome", @"C:\Program Files\Google\Chrome\chrome.exe");
        _os.Add(300, "Spotify", @"C:\Users\u\AppData\Roaming\Spotify\Spotify.exe");
        _os.Add(400, "notepad", @"C:\Windows\notepad.exe");
        _os.Add(500, "OneDrive", @"C:\OneDrive.exe", PriorityClass.AboveNormal);
    }

    [Theory]
    [InlineData(@"D:\SteamLibrary\steamapps\common\Game\game.exe", true)]
    [InlineData(@"C:\Program Files\Epic Games\Fortnite\FortniteClient-Win64-Shipping.exe", true)]
    [InlineData(@"C:\XboxGames\Forza\Content\forza.exe", true)]
    [InlineData(@"D:\SteamLibrary\steamapps\common\Game\UnityCrashHandler64.exe", false)]
    [InlineData(@"C:\Program Files (x86)\Steam\steam.exe", false)]
    [InlineData(@"C:\Windows\notepad.exe", false)]
    [InlineData(null, false)]
    public void Detects_games_by_library_folder(string? path, bool game) =>
        Assert.Equal(game, GameBoost.LooksLikeGame(path, []));

    [Fact]
    public void Profile_games_count_anywhere() =>
        Assert.True(GameBoost.LooksLikeGame(@"E:\Emu\emu.exe", [@"E:\Emu\emu.exe"]));

    [Fact]
    public void Boosts_when_a_game_is_in_front_and_restores_everything_when_it_exits()
    {
        Setup();
        var b = New();
        _os.Foreground = 400;
        Assert.Null(b.Tick([]));          // notepad: not a game
        Assert.False(b.Active);

        _os.Foreground = 100;
        var ev = b.Tick([]);
        Assert.True(ev!.Started);
        Assert.True(b.Active);
        Assert.Equal(PriorityClass.High, _os.Procs[100].Priority);
        Assert.False(_os.Procs[100].Throttle);
        Assert.Equal(PriorityClass.BelowNormal, _os.Procs[200].Priority);
        Assert.True(_os.Procs[200].Throttle);                       // browser: EcoQoS
        Assert.Equal(PriorityClass.BelowNormal, _os.Procs[300].Priority);
        Assert.Null(_os.Procs[300].Throttle);                       // music: priority only
        Assert.Equal(PriorityClass.Normal, _os.Procs[400].Priority); // unrelated: untouched
        Assert.Equal(PriorityClass.AboveNormal, _os.Procs[500].Priority); // non-normal priority is respected
        Assert.Empty(_os.Running);
        Assert.Equal(1, _os.Purges);
        Assert.Equal(GamingPowerPlanTweak.HighPerformance, _plans.ActiveId);
        Assert.Equal(1, _vendor.Mode);
        Assert.True(File.Exists(_path));

        Assert.Null(b.Tick([]));          // still running: nothing new
        _os.Procs.Remove(100);            // game exits
        ev = b.Tick([]);
        Assert.False(ev!.Started);
        Assert.False(b.Active);
        Assert.Equal(PriorityClass.Normal, _os.Procs[200].Priority);
        Assert.Null(_os.Procs[200].Throttle);
        Assert.Equal(PriorityClass.Normal, _os.Procs[300].Priority);
        Assert.Contains("WSearch", _os.Running);
        Assert.Contains("DoSvc", _os.Running);
        Assert.Equal(GamingPowerPlanTweak.Balanced, _plans.ActiveId);
        Assert.Equal(0, _vendor.Mode);
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void Prefers_the_headroom_plan_when_it_exists()
    {
        Setup();
        _plans.Plans.Add(GamingPowerPlanTweak.PlanId);
        _os.Foreground = 100;
        New().Tick([]);
        Assert.Equal(GamingPowerPlanTweak.PlanId, _plans.ActiveId);
    }

    [Fact]
    public void Crash_mid_boost_is_undone_on_next_start()
    {
        Setup();
        _os.Foreground = 100;
        New().Tick([]);                   // boost, then "crash": the instance is dropped
        Assert.Equal(PriorityClass.BelowNormal, _os.Procs[200].Priority);

        var msg = New().RecoverFromCrash();
        Assert.NotNull(msg);
        Assert.Equal(PriorityClass.Normal, _os.Procs[200].Priority);
        Assert.Equal(GamingPowerPlanTweak.Balanced, _plans.ActiveId);
        Assert.Contains("WSearch", _os.Running);
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void Reused_pid_is_not_touched_on_restore()
    {
        Setup();
        _os.Foreground = 100;
        var b = New();
        b.Tick([]);
        // chrome exits and its PID is reused by another process with a different start time
        _os.Procs.Remove(200);
        b.Stop();
        Assert.False(_os.Procs.ContainsKey(200));
    }

    [Fact]
    public void Options_turn_parts_off()
    {
        Setup();
        _os.Foreground = 100;
        var b = New();
        b.Options = new BoostOptions { ThrottleBackground = false, PauseServices = false, PurgeStandby = false, SwitchPowerPlan = false, VendorPerformance = false };
        b.Tick([]);
        Assert.Equal(PriorityClass.High, _os.Procs[100].Priority);
        Assert.Equal(PriorityClass.Normal, _os.Procs[200].Priority);
        Assert.Contains("WSearch", _os.Running);
        Assert.Equal(0, _os.Purges);
        Assert.Equal(GamingPowerPlanTweak.Balanced, _plans.ActiveId);
        Assert.Equal(0, _vendor.Mode);
    }
}

public sealed class StartupFilterTests
{
    [Theory]
    [InlineData("SecurityHealth", @"%windir%\system32\SecurityHealthSystray.exe", true)]
    [InlineData("WindowsDefender", @"""C:\Program Files\Windows Defender\MSASCuiL.exe""", true)]
    [InlineData("Spotify", @"C:\Users\u\AppData\Roaming\Spotify\Spotify.exe", false)]
    public void Security_and_system_entries_are_never_offered(string name, string cmd, bool hidden) =>
        Assert.Equal(hidden, StartupApps.IsProtected(name, cmd));
}
