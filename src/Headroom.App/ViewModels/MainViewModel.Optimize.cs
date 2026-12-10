using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media;
using Headroom.Core.Boost;
using Headroom.Core.Tweaks;

namespace Headroom.App.ViewModels;

public sealed record TweakGroupVm(string Name, string Icon, string Summary, IReadOnlyList<TweakVm> Items);

/// <summary>The Optimize page: one-click deep optimization, Game Boost, startup apps.</summary>
public sealed partial class MainViewModel
{
    private const string OptimizeSource = "optimize";

    private GameBoost? _boost;
    private bool _boostBusy;

    private static readonly (string Name, string Icon)[] Categories =
    [
        ("Power", "\uE945"), ("Laptop", "\uE7F8"), ("CPU", "\uE9D9"), ("GPU", "\uE7FC"),
        ("Display", "\uE7F4"), ("Input", "\uE962"), ("Background", "\uE81C"), ("Windows", "\uE770"),
    ];

    public ObservableCollection<TweakGroupVm> OptimizeGroups { get; } = [];
    public ObservableCollection<TweakVm> StartupTweaks { get; } = [];

    public ICommand OptimizeAllCommand { get; private set; } = null!;
    public ICommand BoostNowCommand { get; private set; } = null!;
    public ICommand StopBoostCommand { get; private set; } = null!;

    private string _optimizeScore = "";
    public string OptimizeScore { get => _optimizeScore; private set => Set(ref _optimizeScore, value); }

    private double _optimizeProgress;
    public double OptimizeProgress { get => _optimizeProgress; private set => Set(ref _optimizeProgress, value); }

    private string _optimizeLocked = "";
    public string OptimizeLocked { get => _optimizeLocked; private set { if (Set(ref _optimizeLocked, value)) Raise(nameof(HasOptimizeLocked)); } }
    public bool HasOptimizeLocked => OptimizeLocked.Length > 0;

    private string _optimizeMessage = "";
    public string OptimizeMessage { get => _optimizeMessage; private set { if (Set(ref _optimizeMessage, value)) Raise(nameof(HasOptimizeMessage)); } }
    public bool HasOptimizeMessage => OptimizeMessage.Length > 0;

    private Brush _optimizeMessageBrush = Neutral;
    public Brush OptimizeMessageBrush { get => _optimizeMessageBrush; private set => Set(ref _optimizeMessageBrush, value); }

    private bool _optimizing;
    public bool Optimizing { get => _optimizing; private set { if (Set(ref _optimizing, value)) Raise(nameof(OptimizeButtonText)); } }
    public string OptimizeButtonText => Optimizing ? "Optimizing…" : "Optimize everything";

    private void InitOptimize()
    {
        _boost = new GameBoost(new WindowsBoostPlatform(), _platform.Plans, _platform.Vendor, GameBoost.DefaultPath) { Options = _settings.Boost };
        try
        {
            if (_boost.RecoverFromCrash() is { } msg) BoostLog = msg;
        }
        catch { /* never block startup */ }

        OptimizeAllCommand = new RelayCommand(OptimizeAll, () => !Optimizing && !_tweakBusy && !BenchActive);
        BoostNowCommand = new RelayCommand(BoostTarget, () => _targetPid != null && !_boostBusy && _boost?.Active != true);
        StopBoostCommand = new RelayCommand(StopBoost, () => _boost?.Active == true && !_boostBusy);

        _profileTimer?.Add(TickBoost);
        RefreshOptimize();
        RefreshBoostStatus();
    }

    // ---- Optimize everything ------------------------------------------------------

    /// <summary>The recommended tweaks "Optimize everything" applies (plus the selected game's).</summary>
    private List<Tweak> OptimizeSet()
    {
        var set = _catalog.All().Where(t => t.Recommended).ToList();
        if (_gameExe != null) set.AddRange(_catalog.ForGame(_gameExe).Where(t => t.Recommended));
        return set;
    }

    private void RefreshOptimize()
    {
        if (_catalog is null) return;
        var deep = _catalog.Global().Concat(_catalog.Deep()).Concat(_catalog.Advanced()).ToList();

        OptimizeGroups.Clear();
        foreach (var (name, icon) in Categories)
        {
            var items = deep.Where(t => t.Category == name).ToList();
            if (items.Count == 0) continue;
            var vms = items.Select(ToVm).ToList();
            var on = items.Count(IsOn);
            OptimizeGroups.Add(new TweakGroupVm(name, icon, $"{on} of {items.Count} on", vms));
        }

        StartupTweaks.Clear();
        try
        {
            foreach (var t in _catalog.StartupItems().OrderBy(t => SafeStatus(t) == TweakStatus.Applied).ThenBy(t => t.TargetLabel, StringComparer.OrdinalIgnoreCase))
                StartupTweaks.Add(ToVm(t));
        }
        catch { /* registry unreadable: list stays empty */ }

        var rec = OptimizeSet();
        var applicable = rec.Where(t => SafeStatus(t) != TweakStatus.NotApplicable).ToList();
        var done = applicable.Count(IsOn);
        var locked = applicable.Where(t => !IsOn(t) && t.RequiresAdmin && !IsElevated).Select(t => t.Title).ToList();
        OptimizeScore = $"{done} of {applicable.Count}";
        OptimizeProgress = applicable.Count == 0 ? 0 : done / (double)applicable.Count;
        OptimizeLocked = locked.Count == 0 ? "" :
            $"{locked.Count} more need administrator rights: {string.Join(", ", locked)}. Relaunch as admin, then press Optimize everything again.";
        Raise(nameof(ActiveTweaksText));
    }

    private static TweakStatus SafeStatus(Tweak t)
    {
        try { return t.Read().Status; } catch { return TweakStatus.NotApplicable; }
    }

    private static bool IsOn(Tweak t) => SafeStatus(t) == TweakStatus.Applied;

    private async void OptimizeAll()
    {
        if (Optimizing || _tweakBusy) return;
        Optimizing = true;
        _tweakBusy = true;
        OptimizeMessage = "Applying… (a System Restore point may be created first; that can take up to 30 seconds)";
        OptimizeMessageBrush = InfoBrush;
        CommandManager.InvalidateRequerySuggested();

        var set = OptimizeSet();
        var elevated = IsElevated;
        var (applied, failed, locked) = await Task.Run(() =>
        {
            var ok = new List<string>();
            var bad = new List<string>();
            var needAdmin = 0;
            foreach (var t in set)
            {
                if (_tweaks.ActiveFor(t) != null) continue;
                if (SafeStatus(t) != TweakStatus.NotApplied) continue;
                if (t.RequiresAdmin && !elevated) { needAdmin++; continue; }
                TweakResult r;
                try { r = _tweaks.Apply(t, OptimizeSource); }
                catch (Exception e) { r = new TweakResult(false, e.Message); }
                if (r.Ok) ok.Add(t.Title + (t.TargetLabel is { } l ? $" ({l})" : ""));
                else bad.Add($"{t.Title}: {r.Message}");
            }
            return (ok, bad, needAdmin);
        });

        _tweakBusy = false;
        Optimizing = false;

        var parts = new List<string>();
        parts.Add(applied.Count == 0 ? "Nothing left to apply." : $"Applied {applied.Count}: {string.Join(", ", applied)}.");
        if (locked > 0) parts.Add($"{locked} more need admin — press \"Relaunch as admin\", then Optimize again.");
        if (failed.Count > 0) parts.Add("Didn't apply: " + string.Join(" · ", failed));
        OptimizeMessage = string.Join(" ", parts);
        OptimizeMessageBrush = failed.Count > 0 ? Hot : applied.Count > 0 ? Good : Neutral;
        RefreshTweaks();
    }

    // ---- Game Boost ---------------------------------------------------------------

    public bool BoostEnabled
    {
        get => _settings.GameBoost;
        set
        {
            if (_settings.GameBoost == value) return;
            _settings.GameBoost = value;
            SaveSettings();
            if (!value) StopBoost();
            Raise();
            RefreshBoostStatus();
        }
    }

    public bool BoostPrioritizeGame { get => _settings.Boost.PrioritizeGame; set { _settings.Boost.PrioritizeGame = value; SaveSettings(); Raise(); } }
    public bool BoostThrottleBackground { get => _settings.Boost.ThrottleBackground; set { _settings.Boost.ThrottleBackground = value; SaveSettings(); Raise(); } }
    public bool BoostPauseServices { get => _settings.Boost.PauseServices; set { _settings.Boost.PauseServices = value; SaveSettings(); Raise(); } }
    public bool BoostPurgeStandby { get => _settings.Boost.PurgeStandby; set { _settings.Boost.PurgeStandby = value; SaveSettings(); Raise(); } }
    public bool BoostPowerPlan { get => _settings.Boost.SwitchPowerPlan; set { _settings.Boost.SwitchPowerPlan = value; SaveSettings(); Raise(); } }
    public bool BoostVendor { get => _settings.Boost.VendorPerformance; set { _settings.Boost.VendorPerformance = value; SaveSettings(); Raise(); } }
    public bool HasVendor => _platform.Vendor != null;

    private void SaveSettings()
    {
        try { _settings.Save(); } catch { /* preference only */ }
    }

    private string _boostStatus = "";
    public string BoostStatus { get => _boostStatus; private set => Set(ref _boostStatus, value); }

    private string _boostDetail = "";
    public string BoostDetail { get => _boostDetail; private set => Set(ref _boostDetail, value); }

    private Brush _boostBrush = Neutral;
    public Brush BoostBrush { get => _boostBrush; private set => Set(ref _boostBrush, value); }

    private string _boostLog = "";
    public string BoostLog { get => _boostLog; private set { if (Set(ref _boostLog, value)) Raise(nameof(HasBoostLog)); } }
    public bool HasBoostLog => BoostLog.Length > 0;

    private void RefreshBoostStatus()
    {
        if (_boost is null) return;
        if (_boost.Active)
        {
            BoostStatus = $"Boosting {_boost.GameName}";
            var mins = _boost.Since is { } s ? (int)(DateTime.Now - s).TotalMinutes : 0;
            BoostDetail = $"{_boost.ChangedProcesses} processes adjusted" +
                          (_boost.PausedServices.Count > 0 ? $", paused {string.Join(", ", _boost.PausedServices)}" : "") +
                          $" · {mins} min · everything goes back when the game closes.";
            BoostBrush = Good;
        }
        else if (BoostEnabled)
        {
            BoostStatus = "Waiting for a game";
            BoostDetail = "Starts automatically when a game from Steam, Epic, Xbox, Riot, GOG, EA, Ubisoft or Battle.net (or one with a profile) is in front." +
                          (IsElevated ? "" : " Pausing services, freeing memory and laptop mode need admin.");
            BoostBrush = InfoBrush;
        }
        else
        {
            BoostStatus = "Off";
            BoostDetail = "Turn on to give games the CPU automatically while they run.";
            BoostBrush = Neutral;
        }
        CommandManager.InvalidateRequerySuggested();
    }

    private async void TickBoost()
    {
        if (_boost is null || _boostBusy || BenchActive) return;
        if (!BoostEnabled && !_boost.Active) return;
        _boostBusy = true;
        var paths = _profiles.Select(p => p.ExePath).ToList();
        var hint = _targetPid;
        BoostEvent? ev = null;
        try { ev = await Task.Run(() => BoostEnabled || _boost.Active ? _boost.Tick(paths, hint) : null); }
        catch (Exception e) { BoostLog = "Game Boost: " + e.Message; }
        finally { _boostBusy = false; }
        if (ev != null)
        {
            BoostLog = ev.Message;
            TrayNotify?.Invoke(ev.Message);
        }
        RefreshBoostStatus();
    }

    private async void BoostTarget()
    {
        if (_boost is null || _targetPid is not { } pid || _boostBusy) return;
        _boostBusy = true;
        try
        {
            var ev = await Task.Run(() =>
            {
                var p = new WindowsBoostPlatform().Processes().FirstOrDefault(x => x.Pid == pid);
                return p is null ? null : _boost.Start(p);
            });
            BoostLog = ev?.Message ?? "That game has already closed.";
        }
        catch (Exception e) { BoostLog = "Game Boost: " + e.Message; }
        finally { _boostBusy = false; }
        RefreshBoostStatus();
    }

    private async void StopBoost()
    {
        if (_boost is not { Active: true }) return;
        _boostBusy = true;
        try
        {
            var ev = await Task.Run(() => _boost.Stop());
            if (ev != null) BoostLog = ev.Message;
        }
        catch (Exception e) { BoostLog = "Game Boost: " + e.Message; }
        finally { _boostBusy = false; }
        RefreshBoostStatus();
    }
}

internal static class DispatcherTimerExtensions
{
    public static void Add(this System.Windows.Threading.DispatcherTimer timer, Action a) => timer.Tick += (_, _) => a();
}
