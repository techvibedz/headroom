using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Headroom.Core.Analysis;
using Headroom.Core.Guidance;
using Headroom.Core.Inventory;
using Headroom.Core.Profiles;
using Headroom.Core.Tweaks;
using Microsoft.Win32;

namespace Headroom.App.ViewModels;

public sealed record AdviceVm(int Rank, string Setting, string Change, string Why, string Gain, ICommand Test);

public sealed record GuideVm(string Kind, string Title, string Detail, string Impact, Brush Brush);

public sealed class ProfileTweakChoice(string id, string title) : ObservableObject
{
    private bool _selected;
    public string Id { get; } = id;
    public string Title { get; } = title;
    public bool Selected { get => _selected; set => Set(ref _selected, value); }
}

public sealed record ProfileRowVm(string Name, string Detail, string State, Brush Brush, ICommand Edit, ICommand Toggle, string ToggleText, ICommand Remove);

/// <summary>App preferences. Kept apart from the journal: losing this file loses nothing important.</summary>
public sealed class AppSettings
{
    public bool KeepRunningInTray { get; set; }
    public bool AutoCheckUpdates { get; set; } = true;
    public bool GameBoost { get; set; } = true;
    public Headroom.Core.Boost.BoostOptions Boost { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public static string PathOf => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Headroom", "settings.json");

    public static AppSettings Load()
    {
        try { return File.Exists(PathOf) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(PathOf)) ?? new() : new(); }
        catch { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathOf)!);
        File.WriteAllText(PathOf, JsonSerializer.Serialize(this, Json));
    }
}

public sealed partial class MainViewModel
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "Headroom";

    private Diagnosis? _lastDiagnosis;
    private SystemInventory? _inventory;
    private readonly ProfileStore _profileStore = new(ProfileStore.DefaultPath);
    private List<GameProfile> _profiles = [];
    private ProfileRunner? _profileRunner;
    private DispatcherTimer? _profileTimer;
    private bool _tweakBusy;
    private readonly AppSettings _settings = AppSettings.Load();

    private void InitPhase5()
    {
        _profiles = _profileStore.Load();
        _profileRunner = new ProfileRunner(_tweaks, _catalog, new WindowsProcessProbe());
        foreach (var t in _catalog.ProfileCandidates())
            ProfileChoices.Add(new ProfileTweakChoice(t.Id, t.Title));

        AddProfileCommand = new RelayCommand(SaveProfile, () => _gameExe != null);
        RefreshAdviceCommand = new RelayCommand(RefreshAdvice);
        RestartNowCommand = new RelayCommand(() =>
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("shutdown.exe", "/r /t 30 /c \"Headroom: restarting to finish applying settings. Run 'shutdown /a' to cancel.\"")
            { UseShellExecute = false, CreateNoWindow = true }));

        RefreshProfiles();
        RefreshAdvice();

        _profileTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        _profileTimer.Tick += (_, _) => TickProfiles();
        _profileTimer.Start();
        TickProfiles();
    }

    // ---- Advisor ------------------------------------------------------------------

    public ObservableCollection<AdviceVm> Advice { get; } = [];
    public ObservableCollection<GuideVm> Guide { get; } = [];

    private string _adviceHeadline = "";
    public string AdviceHeadline { get => _adviceHeadline; private set => Set(ref _adviceHeadline, value); }

    private string _adviceSummary = "";
    public string AdviceSummary { get => _adviceSummary; private set => Set(ref _adviceSummary, value); }

    private string _adviceSource = "";
    public string AdviceSource { get => _adviceSource; private set => Set(ref _adviceSource, value); }

    public ICommand RefreshAdviceCommand { get; private set; } = null!;

    private void RefreshAdvice()
    {
        var plan = SettingsAdvisor.For(_lastDiagnosis, _context);
        AdviceHeadline = plan.Headline;
        AdviceSummary = plan.Summary;
        AdviceSource = _lastDiagnosis is { } d
            ? $"Based on the last diagnosis: {d.ProcessName}, {d.DurationSeconds:F0} s."
            : "No diagnosis yet — showing general advice.";

        Advice.Clear();
        foreach (var s in plan.Steps)
        {
            var label = s.TestLabel;
            Advice.Add(new AdviceVm(s.Rank, s.Setting, s.Change, s.Why, s.ExpectedGain, new RelayCommand(() => TestAdvice(label), () => BenchIdle)));
        }

        Guide.Clear();
        if (_inventory != null)
            foreach (var g in HardwareGuide.For(_inventory))
                Guide.Add(new GuideVm(g.Kind switch
                {
                    GuideKind.VendorApp => "VENDOR APP",
                    GuideKind.Memory => "MEMORY",
                    GuideKind.Cooling => "COOLING",
                    GuideKind.Gpu => "GPU",
                    _ => "FIRMWARE",
                }, g.Title, g.Detail, g.Impact, g.Relevant ? Hot : Neutral));
    }

    /// <summary>"Test it": pre-fill a manual A/B benchmark for this setting and jump to the Benchmark tab.</summary>
    private void TestAdvice(string label)
    {
        if (BenchActive) return;
        BenchChange = BenchChangeOptions.FirstOrDefault(o => o.Tweak == null);
        ManualChangeText = label;
        SelectedTab = Pages.Benchmark;
    }

    // ---- Advanced tier ------------------------------------------------------------

    public ObservableCollection<TweakVm> AdvancedTweaks { get; } = [];

    private string _rebootBanner = "";
    public string RebootBanner { get => _rebootBanner; private set { if (Set(ref _rebootBanner, value)) Raise(nameof(HasRebootBanner)); } }
    public bool HasRebootBanner => RebootBanner.Length > 0;
    public ICommand RestartNowCommand { get; private set; } = null!;

    private void RefreshAdvanced()
    {
        AdvancedTweaks.Clear();
        foreach (var t in _catalog.Advanced()) AdvancedTweaks.Add(ToVm(t));

        // Anything needing a reboot that changed after the last boot is still pending.
        var bootUtc = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        var rebootIds = _catalog.Advanced().Select(t => t.Id).ToHashSet();
        var pending = _tweaks.Journal.ReadAll()
            .Where(e => rebootIds.Contains(e.TweakId) && e.AtUtc > bootUtc && e.Op != JournalOp.Failed)
            .Select(e => e.Title).Distinct().ToList();
        RebootBanner = pending.Count == 0 ? "" : $"Restart Windows to finish: {string.Join(", ", pending)}.";
    }

    // ---- Game profiles --------------------------------------------------------------

    public ObservableCollection<ProfileTweakChoice> ProfileChoices { get; } = [];
    public ObservableCollection<ProfileRowVm> Profiles { get; } = [];
    public bool HasProfiles => Profiles.Count > 0;
    public ICommand AddProfileCommand { get; private set; } = null!;

    private string _profileStatus = "";
    public string ProfileStatus { get => _profileStatus; private set => Set(ref _profileStatus, value); }

    private void SaveProfile()
    {
        if (_gameExe is not { } exe) return;
        var ids = ProfileChoices.Where(c => c.Selected).Select(c => c.Id).ToList();
        if (ids.Count == 0) { ProfileStatus = "Tick at least one setting for the profile."; return; }

        var existing = _profiles.FirstOrDefault(p => string.Equals(p.ExePath, exe, StringComparison.OrdinalIgnoreCase));
        if (existing != null) existing.TweakIds = ids;
        else _profiles.Add(new GameProfile { ExePath = exe, TweakIds = ids });
        PersistProfiles($"Saved profile for {Path.GetFileName(exe)}. It applies automatically while the game runs.");
    }

    private void PersistProfiles(string message)
    {
        try { _profileStore.Save(_profiles); ProfileStatus = message; }
        catch (Exception e) { ProfileStatus = "Couldn't save profiles: " + e.Message; }
        RefreshProfiles();
        TickProfiles();
    }

    private void RefreshProfiles()
    {
        Profiles.Clear();
        var titles = ProfileChoices.ToDictionary(c => c.Id, c => c.Title);
        var owners = _tweaks.Active().Where(a => a.Source?.StartsWith(ProfileRunner.SourcePrefix) == true)
            .Select(a => a.Source![ProfileRunner.SourcePrefix.Length..]).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var p in _profiles)
        {
            var profile = p;
            var names = string.Join(", ", p.TweakIds.Select(id => titles.GetValueOrDefault(id, id)));
            var (state, brush) = !p.Enabled ? ("Off", Neutral) : owners.Contains(p.Name) ? ("Active — game running", Good) : ("Waiting for game", InfoBrush);
            Profiles.Add(new ProfileRowVm(p.Name, $"{names}\n{p.ExePath}", state, brush,
                new RelayCommand(() => EditProfile(profile)),
                new RelayCommand(() => { profile.Enabled = !profile.Enabled; PersistProfiles(profile.Enabled ? $"{profile.Name} profile on." : $"{profile.Name} profile off — its changes were undone."); }),
                p.Enabled ? "Turn off" : "Turn on",
                new RelayCommand(() => { _profiles.Remove(profile); PersistProfiles($"Removed {profile.Name} profile; any change it made was undone."); })));
        }
        Raise(nameof(HasProfiles));
        Raise(nameof(ProfilesText));
        Raise(nameof(ActiveTweaksText));
    }

    private void EditProfile(GameProfile p)
    {
        SetGameExe(p.ExePath);
        foreach (var c in ProfileChoices) c.Selected = p.TweakIds.Contains(c.Id);
        ProfileStatus = $"Editing {p.Name}: change the ticks, then \"Save profile\".";
    }

    private void TickProfiles()
    {
        // A running A/B benchmark owns the system state; a profile flipping settings mid-benchmark would poison it.
        if (_profileRunner == null || BenchActive || _tweakBusy) return;
        IReadOnlyList<ProfileChange> changes;
        try { changes = _profileRunner.Tick(_profiles); }
        catch (Exception e) { ProfileStatus = "Profile check failed: " + e.Message; return; }
        if (changes.Count == 0) return;

        ProfileStatus = string.Join(" ", changes.Select(c => c.Message));
        TweakMessage = ProfileStatus;
        TweakMessageBrush = InfoBrush;
        TrayNotify?.Invoke(ProfileStatus);
        RefreshTweaks();
    }

    /// <summary>Set by the window: shows a tray balloon when a profile acts while the window is hidden.</summary>
    public Action<string>? TrayNotify { get; set; }

    // ---- Tray & startup -------------------------------------------------------------

    public bool KeepRunningInTray
    {
        get => _settings.KeepRunningInTray;
        set
        {
            if (_settings.KeepRunningInTray == value) return;
            _settings.KeepRunningInTray = value;
            try { _settings.Save(); } catch { /* preference only */ }
            Raise();
        }
    }

    public bool StartWithWindows
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(RunValue) is string s && s.Contains(Environment.ProcessPath ?? "\0", StringComparison.OrdinalIgnoreCase);
        }
        set
        {
            try
            {
                using var k = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
                if (value) k.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --tray");
                else k.DeleteValue(RunValue, throwOnMissingValue: false);
                StartupNote = value && (Environment.ProcessPath ?? "").StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)
                    ? "Note: Headroom is running from a temporary build folder. Copy it somewhere permanent before relying on this."
                    : value ? "Headroom will start minimized to the tray when you sign in. Starts without admin — frame capture stays off until you relaunch as admin." : "";
            }
            catch (Exception e) { StartupNote = "Couldn't change the startup entry: " + e.Message; }
            Raise();
        }
    }

    private string _startupNote = "";
    public string StartupNote { get => _startupNote; private set => Set(ref _startupNote, value); }

    /// <summary>Called by the window when it hides to / returns from the tray.</summary>
    public void SetHidden(bool hidden)
    {
        _sensors.Paused = hidden;
        Raise(nameof(PauseText));
    }
}
