using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using Headroom.Core.Update;

namespace Headroom.App.ViewModels;

public sealed class ParamCommand(Action<object?> execute) : ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => execute(parameter);
}

/// <summary>Page indices in the navigation. Keep in sync with the TabItem order in MainWindow.xaml.</summary>
public static class Pages
{
    public const int Home = 0, Optimize = 1, Live = 2, Frames = 3, Diagnose = 4, Benchmark = 5, Advisor = 6, Tweaks = 7, System = 8, Settings = 9;
}

public sealed partial class MainViewModel
{
    private Updater? _updater;
    private UpdateInfo? _update;
    private CancellationTokenSource? _updateCts;

    public static Version CurrentVersion { get; } =
        Updater.ParseVersion(Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion)
        ?? Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0);

    public string VersionText => "v" + Updater.Display(CurrentVersion);

    /// <summary>Self-update only works for the published single-file exe (a dev build is an exe + many DLLs).</summary>
    /// <remarks>A dev build has Headroom.dll next to Headroom.exe; the published bundle doesn't (its files extract to a cache elsewhere).</remarks>
    public static bool IsSingleFile { get; } =
        Environment.ProcessPath is { } p && !File.Exists(Path.Combine(Path.GetDirectoryName(p)!, "Headroom.dll"));

    public ICommand NavigateCommand { get; private set; } = null!;
    public ICommand CheckUpdatesCommand { get; private set; } = null!;
    public ICommand InstallUpdateCommand { get; private set; } = null!;
    public ICommand OpenReleasesCommand { get; private set; } = null!;
    public ICommand OpenRepoCommand { get; private set; } = null!;

    private void InitShell()
    {
        NavigateCommand = new ParamCommand(p => { if (int.TryParse(p?.ToString(), out var i)) SelectedTab = i; });
        _updater = new Updater(Updater.DefaultRepo, CurrentVersion);
        CheckUpdatesCommand = new RelayCommand(() => _ = CheckForUpdatesAsync(userAsked: true), () => !UpdateBusy);
        InstallUpdateCommand = new RelayCommand(() => _ = InstallUpdateAsync(), () => _update != null && !UpdateBusy);
        OpenReleasesCommand = new RelayCommand(() => OpenUrl(_update?.PageUrl ?? _updater.ReleasesPage));
        OpenRepoCommand = new RelayCommand(() => OpenUrl($"https://github.com/{_updater.Repo}"));

        if (IsSingleFile && Environment.ProcessPath is { } exe)
            _ = Task.Run(() => Updater.CleanupOld(exe));

        if (AutoCheckUpdates)
        {
            // Give startup a moment; a failed check is silent unless the user asked.
            _ = Task.Delay(TimeSpan.FromSeconds(4)).ContinueWith(_ => Application.Current?.Dispatcher.BeginInvoke(() => _ = CheckForUpdatesAsync(userAsked: false)));
        }
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { /* no browser */ }
    }

    // ---- State ----------------------------------------------------------------------

    private string _updateStatus = "Not checked yet.";
    public string UpdateStatus { get => _updateStatus; private set => Set(ref _updateStatus, value); }

    private bool _updateAvailable;
    public bool UpdateAvailable { get => _updateAvailable; private set => Set(ref _updateAvailable, value); }

    private string _updateTitle = "";
    public string UpdateTitle { get => _updateTitle; private set => Set(ref _updateTitle, value); }

    private string _updateNotes = "";
    public string UpdateNotes { get => _updateNotes; private set => Set(ref _updateNotes, value); }

    private double _updateProgress;
    public double UpdateProgress { get => _updateProgress; private set => Set(ref _updateProgress, value); }

    private bool _updateBusy;
    public bool UpdateBusy { get => _updateBusy; private set { if (Set(ref _updateBusy, value)) CommandManager.InvalidateRequerySuggested(); } }

    private bool _updateDownloading;
    public bool UpdateDownloading { get => _updateDownloading; private set => Set(ref _updateDownloading, value); }

    public bool AutoCheckUpdates
    {
        get => _settings.AutoCheckUpdates;
        set
        {
            if (_settings.AutoCheckUpdates == value) return;
            _settings.AutoCheckUpdates = value;
            try { _settings.Save(); } catch { /* preference only */ }
            Raise();
        }
    }

    public string InstallButtonText => IsSingleFile ? "Install and restart" : "Open download page";

    // ---- Flow -------------------------------------------------------------------------

    private async Task CheckForUpdatesAsync(bool userAsked)
    {
        if (_updater == null || UpdateBusy) return;
        UpdateBusy = true;
        UpdateStatus = "Checking GitHub for a new version…";
        try
        {
            var r = await _updater.CheckAsync();
            if (r.Outcome == UpdateCheckOutcome.Failed && !userAsked)
            {
                UpdateStatus = "Couldn't check for updates (offline?). Try again from here.";
                return;
            }
            UpdateStatus = r.Message + $"  ·  checked {DateTime.Now:t}";
            _update = r.Update;
            UpdateAvailable = r.Update != null;
            if (r.Update is { } u)
            {
                UpdateTitle = $"Headroom {Updater.Display(u.Version)} is ready";
                UpdateNotes = u.Notes.Length > 0 ? Updater.PlainText(u.Notes) : "No release notes.";
                if (!userAsked) TrayNotify?.Invoke($"Headroom {Updater.Display(u.Version)} is available. Open Settings to install.");
            }
        }
        finally
        {
            UpdateBusy = false;
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (_updater == null || _update is not { } u) return;
        if (!IsSingleFile || Environment.ProcessPath is not { } exe)
        {
            OpenUrl(u.PageUrl);
            return;
        }
        if (BenchActive)
        {
            UpdateStatus = "Finish or cancel the running benchmark first.";
            return;
        }

        UpdateBusy = true;
        UpdateDownloading = true;
        UpdateProgress = 0;
        _updateCts = new CancellationTokenSource();
        try
        {
            UpdateStatus = $"Downloading {Updater.Display(u.Version)}…";
            var progress = new Progress<double>(p =>
            {
                UpdateProgress = p * 100;
                UpdateStatus = $"Downloading {Updater.Display(u.Version)}… {p * 100:F0}%";
            });
            var file = await _updater.DownloadAsync(u, progress, _updateCts.Token);
            UpdateStatus = "Verified. Installing…";
            await Task.Run(() => Updater.Swap(exe, file));
            Updater.Restart(exe);
            _ = Application.Current.Dispatcher.BeginInvoke(() => ExitRequested?.Invoke());
        }
        catch (UnauthorizedAccessException)
        {
            UpdateStatus = "Windows blocked replacing the exe in this folder. Move Headroom.exe to a folder you own (e.g. Documents) or relaunch as admin, then try again.";
        }
        catch (Exception e)
        {
            UpdateStatus = "Update failed: " + e.Message;
        }
        finally
        {
            UpdateDownloading = false;
            UpdateBusy = false;
        }
    }

    // ---- Home page ---------------------------------------------------------------------

    public sealed record GuideStep(int Number, string Title, string Text, string Where, ICommand Go);

    public IReadOnlyList<GuideStep> GuideSteps => _guideSteps ??=
    [
        Step(1, "Run as admin and press Optimize", "Relaunch as admin (top right), open Optimize, press \"Optimize everything\". Headroom applies the power plan, laptop performance mode, NVIDIA driver settings, CPU scheduling and the rest in one go. Restart once if it asks.", "Optimize", Pages.Optimize),
        Step(2, "Leave Game Boost on", "With Game Boost on, Headroom notices when a game starts: it gets High priority, browsers and launchers are slowed, Search indexing pauses, memory cache is freed. Everything goes back when the game closes. Turn on tray mode in Settings so it works while the window is closed.", "Optimize", Pages.Optimize),
        Step(3, "Trim startup apps", "On Optimize, disable programs you don't need starting with Windows. Less running in the background means fewer stutters.", "Optimize", Pages.Optimize),
        Step(4, "Find what's still limiting you", "Start your game, play for a minute, then press Diagnose. You'll see whether the GPU, CPU, VRAM, RAM, disk or a frame cap is the limit; Advisor then ranks in-game settings for that limit.", "Diagnose", Pages.Diagnose),
        Step(5, "Prove it with an A/B test", "Not sure a change helped? Benchmark runs baseline and changed in ABBA order and tells you if it's really better or just noise. Undo anything that didn't help in one click.", "Benchmark", Pages.Benchmark),
    ];
    private IReadOnlyList<GuideStep>? _guideSteps;

    private GuideStep Step(int n, string title, string text, string where, int page)
        => new(n, title, text, "Open " + where, new RelayCommand(() => SelectedTab = page));

    public string ActiveTweaksText
    {
        get
        {
            var n = _tweaks.Active().Count;
            return n == 0 ? "None yet" : $"{n} active change{(n == 1 ? "" : "s")}";
        }
    }

    public string ProfilesText
    {
        get
        {
            var on = _profiles.Count(p => p.Enabled);
            return _profiles.Count == 0 ? "No profiles yet" : $"{on} of {_profiles.Count} enabled";
        }
    }

    public string CaptureText => IsElevated ? (_frames != null ? "On" : "Failed to start") : "Off (needs admin)";

    /// <summary>Set by the window: exit for real (bypassing "keep running in tray").</summary>
    public Action? ExitRequested { get; set; }
}
