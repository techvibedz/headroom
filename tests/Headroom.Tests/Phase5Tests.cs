using Headroom.Core.Analysis;
using Headroom.Core.Guidance;
using Headroom.Core.Inventory;
using Headroom.Core.Profiles;
using Headroom.Core.Tweaks;

namespace Headroom.Tests;

internal sealed class FakeProbe : IProcessProbe
{
    public readonly HashSet<string> RunningPaths = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> Running(IEnumerable<string> exePaths) => exePaths.Where(RunningPaths.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
}

internal sealed class FakeRestorePoints(bool ok = true) : IRestorePoints
{
    public readonly List<string> Created = [];
    public (bool Ok, string Message) TryCreate(string description)
    {
        Created.Add(description);
        return ok ? (true, "ok") : (false, "System Protection is turned off for drive C:.");
    }
}

public class ProfileRunnerTests : IDisposable
{
    private const string DvrKey = @"Software\Microsoft\Windows\CurrentVersion\GameDVR";
    private const string GameA = @"C:\Games\A\a.exe";
    private const string GameB = @"C:\Games\B\b.exe";

    private readonly string _journalPath = Path.Combine(Path.GetTempPath(), $"headroom-p5-{Guid.NewGuid():N}.jsonl");
    private readonly FakeRegistry _reg = new();
    private readonly FakePower _power = new();
    private readonly FakeDisplay _display = new() { Hz = 144 };
    private readonly FakeProbe _probe = new();
    private readonly TweakCatalog _catalog;
    private DateTime _now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    public ProfileRunnerTests() => _catalog = new TweakCatalog(new Platform(_reg, _power, _display));

    public void Dispose() => File.Delete(_journalPath);

    private TweakEngine Engine() => new(new TweakJournal(_journalPath), _catalog.Resolve, () => _now = _now.AddSeconds(1), () => false);
    private ProfileRunner Runner(TweakEngine e) => new(e, _catalog, _probe);

    private static GameProfile Profile(string exe, params string[] ids) => new() { ExePath = exe, TweakIds = [.. ids] };

    [Fact]
    public void Applies_when_game_starts_and_reverts_when_it_exits()
    {
        _reg.Values[(RegHive.CurrentUser, DvrKey, "HistoricalCaptureEnabled")] = RegValue.Dword(1);
        var e = Engine();
        var profiles = new[] { Profile(GameA, "background-recording-off", PowerModeTweakId) };

        Assert.Empty(Runner(e).Tick(profiles)); // not running: nothing

        _probe.RunningPaths.Add(GameA);
        var started = Runner(e).Tick(profiles);
        Assert.Equal(2, started.Count);
        Assert.All(started, c => Assert.True(c.Applied));
        Assert.Equal(0u, _reg.Get(RegHive.CurrentUser, DvrKey, "HistoricalCaptureEnabled")!.AsDword);
        Assert.Equal(PowerModeTweak.BestPerformance, _power.Overlay);
        Assert.All(e.Active(), a => Assert.Equal("profile:a.exe", a.Source));

        Assert.Empty(Runner(e).Tick(profiles)); // steady state: idempotent

        _probe.RunningPaths.Clear();
        var stopped = Runner(e).Tick(profiles);
        Assert.Equal(2, stopped.Count);
        Assert.Empty(e.Active());
        Assert.Equal(1u, _reg.Get(RegHive.CurrentUser, DvrKey, "HistoricalCaptureEnabled")!.AsDword);
        Assert.Equal(Guid.Empty, _power.Overlay);
    }

    private const string PowerModeTweakId = "power-mode-best-performance";

    [Fact]
    public void Never_touches_changes_the_user_made_by_hand()
    {
        var e = Engine();
        Assert.True(e.Apply(_catalog.Global().Single(t => t.Id == PowerModeTweakId)).Ok); // manual
        var profiles = new[] { Profile(GameA, PowerModeTweakId) };

        _probe.RunningPaths.Add(GameA);
        Assert.Empty(Runner(e).Tick(profiles)); // already active → nothing to do
        _probe.RunningPaths.Clear();
        Assert.Empty(Runner(e).Tick(profiles)); // manual entry is not profile-owned → kept

        var a = Assert.Single(e.Active());
        Assert.Null(a.Source);
        Assert.Equal(PowerModeTweak.BestPerformance, _power.Overlay);
    }

    [Fact]
    public void Skips_settings_that_are_already_correct()
    {
        _power.Overlay = PowerModeTweak.BestPerformance;
        var e = Engine();
        _probe.RunningPaths.Add(GameA);
        Assert.Empty(Runner(e).Tick([Profile(GameA, PowerModeTweakId)]));
        Assert.Empty(e.Active());
    }

    [Fact]
    public void Recovers_after_a_crash_by_reverting_orphaned_profile_changes()
    {
        var e = Engine();
        _probe.RunningPaths.Add(GameA);
        Runner(e).Tick([Profile(GameA, PowerModeTweakId)]);
        Assert.Equal(PowerModeTweak.BestPerformance, _power.Overlay);

        // Headroom "crashes", game is gone when it comes back; a fresh engine reads the same journal.
        _probe.RunningPaths.Clear();
        var fresh = Engine();
        var changes = Runner(fresh).Tick([Profile(GameA, PowerModeTweakId)]);
        Assert.Single(changes);
        Assert.Empty(fresh.Active());
        Assert.Equal(Guid.Empty, _power.Overlay);
    }

    [Fact]
    public void Removing_or_disabling_a_profile_reverts_its_changes()
    {
        var e = Engine();
        _probe.RunningPaths.Add(GameA);
        var p = Profile(GameA, PowerModeTweakId);
        Runner(e).Tick([p]);
        p.Enabled = false;
        Runner(e).Tick([p]);
        Assert.Empty(e.Active());
        Assert.Equal(Guid.Empty, _power.Overlay);
    }

    [Fact]
    public void Overlapping_profiles_keep_a_shared_tweak_until_the_last_game_exits()
    {
        var e = Engine();
        var profiles = new[] { Profile(GameA, PowerModeTweakId), Profile(GameB, PowerModeTweakId) };
        _probe.RunningPaths.Add(GameA);
        _probe.RunningPaths.Add(GameB);
        Runner(e).Tick(profiles);
        Assert.Single(e.Active());

        _probe.RunningPaths.Remove(GameA); // A exits, B still running and wants it
        Assert.Empty(Runner(e).Tick(profiles));
        Assert.Equal(PowerModeTweak.BestPerformance, _power.Overlay);

        _probe.RunningPaths.Remove(GameB);
        Runner(e).Tick(profiles);
        Assert.Equal(Guid.Empty, _power.Overlay);
    }

    [Fact]
    public void Profiles_cannot_drive_advanced_or_per_target_tweaks()
    {
        var e = Engine();
        _probe.RunningPaths.Add(GameA);
        Assert.Empty(Runner(e).Tick([Profile(GameA, "hags-on", "mpo-off", "display-max-refresh", "unknown-id")]));
        Assert.Empty(e.Active());
        Assert.DoesNotContain(_catalog.ProfileCandidates(), t => t.Tier != TweakTier.Safe || t.Target != null);
    }

    [Fact]
    public void Profile_store_round_trips_and_tolerates_corruption()
    {
        var path = Path.Combine(Path.GetTempPath(), $"headroom-profiles-{Guid.NewGuid():N}.json");
        try
        {
            var store = new ProfileStore(path);
            Assert.Empty(store.Load());
            store.Save([Profile(GameA, PowerModeTweakId)]);
            var back = Assert.Single(store.Load());
            Assert.Equal(GameA, back.ExePath);
            Assert.Equal([PowerModeTweakId], back.TweakIds);
            File.WriteAllText(path, "{not json");
            Assert.Empty(store.Load());
        }
        finally { File.Delete(path); }
    }
}

public class AdvancedTierTests : IDisposable
{
    private const string GfxKey = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
    private readonly string _journalPath = Path.Combine(Path.GetTempPath(), $"headroom-adv-{Guid.NewGuid():N}.jsonl");
    private readonly FakeRegistry _reg = new();
    private readonly TweakCatalog _catalog;

    public AdvancedTierTests() => _catalog = new TweakCatalog(new Platform(_reg, new FakePower(), new FakeDisplay()));
    public void Dispose() => File.Delete(_journalPath);

    private Tweak Hags => _catalog.Advanced().Single(t => t.Id == "hags-on");

    [Fact]
    public void Refuses_without_admin_and_changes_nothing()
    {
        var rp = new FakeRestorePoints();
        var e = new TweakEngine(new TweakJournal(_journalPath), _catalog.Resolve, isElevated: () => false, restorePoints: rp);
        var r = e.Apply(Hags);
        Assert.False(r.Ok);
        Assert.Contains("administrator", r.Message);
        Assert.Empty(_reg.Values);
        Assert.Empty(rp.Created);
        Assert.Empty(e.Active());
    }

    [Fact]
    public void With_admin_creates_restore_point_first_and_reverts_exactly()
    {
        _reg.Values[(RegHive.LocalMachine, GfxKey, "HwSchMode")] = RegValue.Dword(1);
        var rp = new FakeRestorePoints();
        var e = new TweakEngine(new TweakJournal(_journalPath), _catalog.Resolve, isElevated: () => true, restorePoints: rp);

        var r = e.Apply(Hags);
        Assert.True(r.Ok, r.Message);
        Assert.Single(rp.Created);
        Assert.Contains("Restart Windows", r.Message);
        Assert.Contains("restore point", r.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2u, _reg.Get(RegHive.LocalMachine, GfxKey, "HwSchMode")!.AsDword);

        Assert.True(e.Revert(Assert.Single(e.Active())).Ok);
        Assert.Equal(1u, _reg.Get(RegHive.LocalMachine, GfxKey, "HwSchMode")!.AsDword);
    }

    [Fact]
    public void Proceeds_when_restore_point_is_unavailable_but_says_so()
    {
        var e = new TweakEngine(new TweakJournal(_journalPath), _catalog.Resolve, isElevated: () => true, restorePoints: new FakeRestorePoints(ok: false));
        var r = e.Apply(Hags);
        Assert.True(r.Ok);
        Assert.Contains("No restore point", r.Message);
    }

    [Fact]
    public void Revert_of_advanced_tweak_needs_admin()
    {
        var elevated = true;
        var e = new TweakEngine(new TweakJournal(_journalPath), _catalog.Resolve, isElevated: () => elevated);
        Assert.True(e.Apply(Hags).Ok);
        elevated = false;
        Assert.False(e.Revert(Assert.Single(e.Active())).Ok);
        Assert.Single(e.Active());
    }

    [Fact]
    public void Mpo_is_not_recommended_and_advanced_tweaks_resolve_for_revert()
    {
        Assert.False(_catalog.Advanced().Single(t => t.Id == "mpo-off").Recommended);
        Assert.NotNull(_catalog.Resolve("hags-on", null));
        Assert.NotNull(_catalog.Resolve("mpo-off", null));
    }
}

public class GuidanceTests
{
    private const ulong GiB = 1UL << 30;

    private static Diagnosis Diag(BottleneckKind k) => new("game.exe", null, 100, 60,
        [new Verdict(k, 0.9, "t", [], [])], null, []);

    [Theory]
    [InlineData(BottleneckKind.Gpu, "Upscaling")]
    [InlineData(BottleneckKind.GpuPowerLimit, "Upscaling")]
    [InlineData(BottleneckKind.Vram, "Texture quality")]
    [InlineData(BottleneckKind.CpuSingleThread, "Crowd / NPC density")]
    [InlineData(BottleneckKind.Disk, "Install location")]
    [InlineData(BottleneckKind.FrameCap, "V-Sync")]
    public void Advisor_ranks_the_right_first_step(BottleneckKind k, string first)
    {
        var plan = SettingsAdvisor.For(Diag(k));
        Assert.Equal(k, plan.Bottleneck);
        Assert.StartsWith(first, plan.Steps[0].Setting);
        Assert.Equal(Enumerable.Range(1, plan.Steps.Count), plan.Steps.Select(s => s.Rank));
        Assert.All(plan.Steps, s => Assert.StartsWith(s.Setting, s.TestLabel));
    }

    [Fact]
    public void Advisor_without_a_diagnosis_points_to_capture()
    {
        var plan = SettingsAdvisor.For(null);
        Assert.Null(plan.Bottleneck);
        Assert.Contains("Diagnose", plan.Headline);
        Assert.NotEmpty(plan.Steps);
    }

    [Fact]
    public void Cpu_advice_mentions_single_channel_ram_when_relevant()
    {
        var plan = SettingsAdvisor.For(Diag(BottleneckKind.CpuSingleThread), new SystemContext(true, true, 144));
        Assert.Contains("single-channel", plan.Summary);
        Assert.Contains("141", SettingsAdvisor.For(Diag(BottleneckKind.FrameCap), new SystemContext(true, false, 144)).Steps[1].Change);
    }

    private static SystemInventory Laptop(string maker, int modules) => new(
        new CpuInfo("CPU", 8, 12, 4000),
        new MemoryInfo((ulong)modules * 16 * GiB,
            Enumerable.Range(0, modules).Select(i => new MemoryModule($"S{i}", 16 * GiB, 5600, 5600, "DDR5")).ToList()),
        [new GpuInfo("Intel Graphics", "Intel", "1", true), new GpuInfo("RTX", "NVIDIA", "600", false, 6 * GiB, 8 * GiB)],
        [], [], new OsInfo("Windows 11", "26100", "ASUSTeK", "1.0", true, "ASUSTeK COMPUTER INC.", "Test Laptop"),
        new PowerInfo(true, 100, "Balanced", "Best performance"), new GamingSettings(true, true, false, false, false), []);

    [Fact]
    public void Hardware_guide_is_tailored_to_vendor_and_memory()
    {
        var items = HardwareGuide.For(Laptop("ASUS", 1));
        Assert.Contains(items, i => i.Kind == GuideKind.VendorApp && i.Title.Contains("MyASUS"));
        Assert.Contains(items, i => i.Title.Contains("dual-channel") && i.Detail.Contains("16 GB DDR5-5600"));
        Assert.Contains(items, i => i.Title.Contains("MUX"));
        Assert.DoesNotContain(items, i => i.Title.Contains("Resizable BAR")); // BAR1 8 GB = on
        // relevant items first
        Assert.True(items.SkipWhile(i => i.Relevant).All(i => !i.Relevant));

        Assert.DoesNotContain(HardwareGuide.For(Laptop("ASUS", 2)), i => i.Title.Contains("dual-channel"));
    }

    [Theory]
    [InlineData("LENOVO", "Vantage")]
    [InlineData("HP", "OMEN")]
    [InlineData("SOMEONE", "maker")]
    public void Vendor_app_mapping(string maker, string expect)
        => Assert.Contains(expect, HardwareGuide.VendorApp(maker).App);
}
