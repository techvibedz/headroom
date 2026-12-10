using Headroom.Core.Tweaks;

namespace Headroom.Tests;

// ---- In-memory fakes: nothing in these tests touches the real machine. -------------------------

internal sealed class FakeRegistry : IRegistryStore
{
    public readonly Dictionary<(RegHive, string, string), RegValue> Values = new();
    public bool FailWrites;

    public RegValue? Get(RegHive h, string k, string n) => Values.TryGetValue((h, k, n), out var v) ? v : null;

    public void Set(RegHive h, string k, string n, RegValue v)
    {
        if (FailWrites) throw new UnauthorizedAccessException("write denied");
        Values[(h, k, n)] = v;
    }

    public void Delete(RegHive h, string k, string n) => Values.Remove((h, k, n));

    public IReadOnlyList<string> ValueNames(RegHive h, string k)
        => Values.Keys.Where(x => x.Item1 == h && string.Equals(x.Item2, k, StringComparison.OrdinalIgnoreCase)).Select(x => x.Item3).ToList();
}

internal sealed class FakePower : IPowerApi
{
    public Guid? Overlay = Guid.Empty; // Balanced
    public bool IgnoreWrites;
    public Guid? GetOverlay() => Overlay;
    public void SetOverlay(Guid g) { if (!IgnoreWrites) Overlay = g; }
}

internal sealed class FakeDisplay : IDisplayApi
{
    public int Hz = 60;
    public int Max = 144;
    public IReadOnlyList<string> Devices() => [@"\\.\DISPLAY1"];
    public DisplayMode? Current(string d) => new(1920, 1080, Hz);
    public int MaxHzAtCurrentResolution(string d) => Max;
    public void SetRefreshRate(string d, int hz) => Hz = hz;
}

public class TweakTests : IDisposable
{
    private const string DvrKey = @"Software\Microsoft\Windows\CurrentVersion\GameDVR";
    private const string GpuKey = @"Software\Microsoft\DirectX\UserGpuPreferences";

    private readonly string _journalPath = Path.Combine(Path.GetTempPath(), $"headroom-journal-{Guid.NewGuid():N}.jsonl");
    private readonly FakeRegistry _reg = new();
    private readonly FakePower _power = new();
    private readonly FakeDisplay _display = new();
    private readonly TweakCatalog _catalog;
    private readonly TweakEngine _engine;
    private DateTime _now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    public TweakTests()
    {
        _catalog = new TweakCatalog(new Platform(_reg, _power, _display));
        _engine = NewEngine();
    }

    private TweakEngine NewEngine() => new(new TweakJournal(_journalPath), _catalog.Resolve, () => _now = _now.AddSeconds(1));

    public void Dispose() => File.Delete(_journalPath);

    private Tweak Get(string id) => _catalog.Global().Single(t => t.Id == id);

    [Fact]
    public void Apply_then_revert_restores_a_value_that_did_not_exist_by_deleting_it()
    {
        _reg.Values[(RegHive.CurrentUser, DvrKey, "HistoricalCaptureEnabled")] = RegValue.Dword(1);
        var t = Get("background-recording-off");
        Assert.Equal(TweakStatus.NotApplied, t.Read().Status);

        Assert.True(_engine.Apply(t).Ok);
        Assert.Equal(0u, _reg.Get(RegHive.CurrentUser, DvrKey, "HistoricalCaptureEnabled")!.AsDword);

        Assert.True(_engine.Revert(Assert.Single(_engine.Active())).Ok);
        Assert.Equal(1u, _reg.Get(RegHive.CurrentUser, DvrKey, "HistoricalCaptureEnabled")!.AsDword);
        Assert.Empty(_engine.Active());
    }

    [Fact]
    public void String_field_tweak_preserves_other_fields_and_revert_removes_a_new_value()
    {
        var t = Get("windowed-game-optimizations");
        Assert.True(_engine.Apply(t).Ok);
        Assert.Equal("SwapEffectUpgradeEnable=1;", _reg.Get(RegHive.CurrentUser, GpuKey, "DirectXUserGlobalSettings")!.Data);

        _engine.Revert(_engine.Active()[0]);
        Assert.Null(_reg.Get(RegHive.CurrentUser, GpuKey, "DirectXUserGlobalSettings"));

        _reg.Values[(RegHive.CurrentUser, GpuKey, "DirectXUserGlobalSettings")] = RegValue.Str("VRROptimizeEnable=0;SwapEffectUpgradeEnable=0;AutoHDREnable=1;");
        Assert.True(_engine.Apply(t).Ok);
        Assert.Equal("VRROptimizeEnable=0;SwapEffectUpgradeEnable=1;AutoHDREnable=1;",
            _reg.Get(RegHive.CurrentUser, GpuKey, "DirectXUserGlobalSettings")!.Data);

        _engine.Revert(_engine.Active()[0]);
        Assert.Equal("VRROptimizeEnable=0;SwapEffectUpgradeEnable=0;AutoHDREnable=1;",
            _reg.Get(RegHive.CurrentUser, GpuKey, "DirectXUserGlobalSettings")!.Data);
    }

    [Fact]
    public void Gpu_preference_is_per_game_and_reverts_exactly()
    {
        const string exe = @"C:\Games\Cyber\game.exe";
        _reg.Values[(RegHive.CurrentUser, GpuKey, exe)] = RegValue.Str("GpuPreference=1;");
        var t = _catalog.GpuPreference(exe);
        Assert.Equal("game.exe", t.TargetLabel);

        Assert.True(_engine.Apply(t).Ok);
        Assert.Equal("GpuPreference=2;", _reg.Get(RegHive.CurrentUser, GpuKey, exe)!.Data);

        _engine.Revert(_engine.Active()[0]);
        Assert.Equal("GpuPreference=1;", _reg.Get(RegHive.CurrentUser, GpuKey, exe)!.Data);
    }

    [Fact]
    public void Power_mode_and_display_apply_and_revert()
    {
        Assert.True(_engine.Apply(Get("power-mode-best-performance")).Ok);
        Assert.True(_engine.Apply(Get("display-max-refresh")).Ok);
        Assert.Equal(PowerModeTweak.BestPerformance, _power.Overlay);
        Assert.Equal(144, _display.Hz);

        var results = _engine.RevertAll();

        Assert.All(results, r => Assert.True(r.Ok));
        Assert.Equal(Guid.Empty, _power.Overlay);
        Assert.Equal(60, _display.Hz);
    }

    [Fact]
    public void Already_applied_settings_are_not_journaled()
    {
        // Game Mode is on by Windows default when the value is missing.
        var r = _engine.Apply(Get("game-mode-on"));
        Assert.True(r.Ok);
        Assert.Contains("Already set", r.Message);
        Assert.Empty(_engine.Journal.ReadAll());
    }

    [Fact]
    public void A_change_that_does_not_take_effect_is_rolled_back_and_marked_failed()
    {
        _power.IgnoreWrites = true;
        var r = _engine.Apply(Get("power-mode-best-performance"));

        Assert.False(r.Ok);
        Assert.Empty(_engine.Active());
        Assert.Equal([JournalOp.Apply, JournalOp.Failed], _engine.Journal.ReadAll().Select(e => e.Op));
    }

    [Fact]
    public void A_write_error_is_rolled_back_and_reported()
    {
        _reg.Values[(RegHive.CurrentUser, DvrKey, "HistoricalCaptureEnabled")] = RegValue.Dword(1);
        _reg.FailWrites = true;

        var r = _engine.Apply(Get("background-recording-off"));

        Assert.False(r.Ok);
        Assert.Contains("write denied", r.Message);
        Assert.Empty(_engine.Active());
    }

    [Fact]
    public void The_same_setting_cannot_be_applied_twice()
    {
        var t = Get("power-mode-best-performance");
        Assert.True(_engine.Apply(t).Ok);
        _power.Overlay = Guid.Empty; // user changed it back in Settings
        var second = _engine.Apply(t);
        Assert.False(second.Ok);
        Assert.Single(_engine.Active());
    }

    [Fact]
    public void Journal_survives_a_restart_and_a_torn_last_line()
    {
        _engine.Apply(Get("power-mode-best-performance"));
        File.AppendAllText(_journalPath, "{\"Id\":\"broken"); // simulated crash mid-write

        var restarted = NewEngine();
        var active = Assert.Single(restarted.Active());
        Assert.True(restarted.Revert(active).Ok);
        Assert.Equal(Guid.Empty, _power.Overlay);
    }

    [Fact]
    public void Crash_after_write_ahead_still_leaves_the_change_revertable()
    {
        // Simulate: journal entry written, change made, app died before anything else.
        var t = Get("power-mode-best-performance");
        var before = t.Capture();
        new TweakJournal(_journalPath).Append(new JournalEntry(Guid.NewGuid(), _now, JournalOp.Apply, t.Id, null, t.Title, before));
        t.Apply();

        var restarted = NewEngine();
        Assert.True(restarted.Revert(Assert.Single(restarted.Active())).Ok);
        Assert.Equal(Guid.Empty, _power.Overlay);
    }

    [Fact]
    public void Revert_all_goes_newest_first()
    {
        _reg.Values[(RegHive.CurrentUser, DvrKey, "HistoricalCaptureEnabled")] = RegValue.Dword(1);
        _engine.Apply(Get("background-recording-off"));
        _engine.Apply(Get("power-mode-best-performance"));

        var results = _engine.RevertAll();

        Assert.Equal(2, results.Count);
        Assert.Contains("Power mode", results[0].Message);
    }

    [Fact]
    public void Unexpected_value_type_is_left_untouched()
    {
        _reg.Values[(RegHive.CurrentUser, DvrKey, "HistoricalCaptureEnabled")] = RegValue.Str("weird");
        var r = _engine.Apply(Get("background-recording-off"));
        Assert.False(r.Ok);
        Assert.Equal("weird", _reg.Get(RegHive.CurrentUser, DvrKey, "HistoricalCaptureEnabled")!.Data);
        Assert.Empty(_engine.Journal.ReadAll());
    }

    [Fact]
    public void Display_already_at_max_is_applied()
    {
        _display.Hz = 144;
        Assert.Equal(TweakStatus.Applied, Get("display-max-refresh").Read().Status);
    }

    [Fact]
    public void Every_catalog_tweak_is_safe_tier_and_resolvable()
    {
        foreach (var t in _catalog.Global().Append(_catalog.GpuPreference(@"C:\g.exe")))
        {
            Assert.Equal(TweakTier.Safe, t.Tier);
            var resolved = _catalog.Resolve(t.Id, t.Target);
            Assert.NotNull(resolved);
            Assert.Equal(t.Key, resolved!.Key);
        }
    }
}
