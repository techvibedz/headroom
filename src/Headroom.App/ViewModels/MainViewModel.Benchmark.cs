using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Headroom.Core.Analysis;
using Headroom.Core.Benchmark;
using Headroom.Core.Tweaks;

namespace Headroom.App.ViewModels;

public sealed partial class MainViewModel
{
    public sealed record ChangeOption(string Title, Tweak? Tweak)
    {
        public override string ToString() => Title;
    }

    private const int CountdownSeconds = 5;

    private BenchmarkSession? _bench;
    private bool _benchAwaiting;
    private int _benchCountdown;
    private DispatcherTimer? _benchTimer;
    private bool _benchAppliedTweak;
    private bool _benchBusy;

    // ---- Setup ---------------------------------------------------------------------

    public ObservableCollection<ChangeOption> BenchChangeOptions { get; } = [];

    private ChangeOption? _benchChange;
    public ChangeOption? BenchChange
    {
        get => _benchChange;
        set { if (Set(ref _benchChange, value)) Raise(nameof(IsManualChange)); }
    }

    public bool IsManualChange => BenchChange?.Tweak == null;

    private string _manualChangeText = "";
    public string ManualChangeText { get => _manualChangeText; set => Set(ref _manualChangeText, value); }

    public int[] RunsPerSideOptions { get; } = [1, 2, 3];
    private int _benchRunsPerSide = 2;
    public int BenchRunsPerSide { get => _benchRunsPerSide; set => Set(ref _benchRunsPerSide, value); }

    public int[] DurationOptions { get; } = [30, 60, 90];
    private int _benchDuration = 60;
    public int BenchDuration { get => _benchDuration; set => Set(ref _benchDuration, value); }

    // ---- Progress ------------------------------------------------------------------

    public bool BenchActive => _bench is { IsComplete: false };
    public bool BenchIdle => !BenchActive;

    public ObservableCollection<BenchRunVm> BenchRuns { get; } = [];

    private string _benchInstruction = "";
    public string BenchInstruction { get => _benchInstruction; private set => Set(ref _benchInstruction, value); }

    private Brush _benchInstructionBrush = Neutral;
    public Brush BenchInstructionBrush { get => _benchInstructionBrush; private set => Set(ref _benchInstructionBrush, value); }

    private string _benchSetupMessage = "";
    public string BenchSetupMessage { get => _benchSetupMessage; private set => Set(ref _benchSetupMessage, value); }

    // ---- Results -------------------------------------------------------------------

    private string _benchTitle = "No results yet";
    public string BenchTitle { get => _benchTitle; private set => Set(ref _benchTitle, value); }

    private string _benchHeadline = "Run a benchmark, open a previous one, or quick-compare two captures.";
    public string BenchHeadline { get => _benchHeadline; private set => Set(ref _benchHeadline, value); }

    private Brush _benchHeadlineBrush = Neutral;
    public Brush BenchHeadlineBrush { get => _benchHeadlineBrush; private set => Set(ref _benchHeadlineBrush, value); }

    public ObservableCollection<MetricRowVm> BenchMetrics { get; } = [];
    public ObservableCollection<string> BenchWarnings { get; } = [];

    private bool _benchShowKeepUndo;
    public bool BenchShowKeepUndo { get => _benchShowKeepUndo; private set => Set(ref _benchShowKeepUndo, value); }

    public ObservableCollection<BenchmarkSession> PastBenchmarks { get; } = [];
    private BenchmarkSession? _selectedPastBenchmark;
    public BenchmarkSession? SelectedPastBenchmark { get => _selectedPastBenchmark; set => Set(ref _selectedPastBenchmark, value); }

    private CaptureInfo? _compareA, _compareB;
    public CaptureInfo? CompareA { get => _compareA; set => Set(ref _compareA, value); }
    public CaptureInfo? CompareB { get => _compareB; set => Set(ref _compareB, value); }

    public ICommand StartBenchCommand { get; private set; } = null!;
    public ICommand RecordBenchRunCommand { get; private set; } = null!;
    public ICommand CancelBenchCommand { get; private set; } = null!;
    public ICommand KeepChangeCommand { get; private set; } = null!;
    public ICommand UndoChangeCommand { get; private set; } = null!;
    public ICommand OpenPastBenchCommand { get; private set; } = null!;
    public ICommand QuickCompareCommand { get; private set; } = null!;

    private void InitBenchmark()
    {
        StartBenchCommand = new RelayCommand(StartBench, () => BenchIdle && !_benchBusy);
        RecordBenchRunCommand = new RelayCommand(RecordBenchRun,
            () => BenchActive && !_benchAwaiting && _benchTimer == null && _recorder?.IsRecording != true);
        CancelBenchCommand = new RelayCommand(CancelBench, () => BenchActive);
        KeepChangeCommand = new RelayCommand(() => FinishTweak(keep: true), () => BenchShowKeepUndo);
        UndoChangeCommand = new RelayCommand(() => FinishTweak(keep: false), () => BenchShowKeepUndo);
        OpenPastBenchCommand = new RelayCommand(OpenPastBench, () => SelectedPastBenchmark != null && BenchIdle && !_benchBusy);
        QuickCompareCommand = new RelayCommand(QuickCompare, () => CompareA != null && CompareB != null && CompareA != CompareB && !_benchBusy);

        BenchSetupMessage = _recorder == null
            ? "Benchmarks record frames, which needs administrator rights. Use \"Relaunch as admin\" at the top."
            : "Warm up first: play for 2–3 minutes so the laptop is at its normal gaming temperature.";
        RefreshPastBenchmarks();
    }

    private void RefreshBenchOptions()
    {
        var keep = BenchChange?.Title;
        BenchChangeOptions.Clear();
        BenchChangeOptions.Add(new ChangeOption("Manual change — I'll switch it myself (in-game setting, driver setting…)", null));

        IEnumerable<Tweak> candidates = _catalog.Global();
        if (_gameExe != null) candidates = candidates.Append(_catalog.GpuPreference(_gameExe));
        foreach (var t in candidates)
        {
            TweakStatus status;
            try { status = t.Read().Status; } catch { continue; }
            // Only settings that are currently off and not already managed, so baseline really is "without".
            if (status == TweakStatus.NotApplied && _tweaks.ActiveFor(t) == null)
                BenchChangeOptions.Add(new ChangeOption("Tweak: " + t.Title + (t.TargetLabel is { } l ? $" — {l}" : ""), t));
        }
        BenchChange = BenchChangeOptions.FirstOrDefault(o => o.Title == keep) ?? BenchChangeOptions[0];
    }

    private void RefreshPastBenchmarks()
    {
        PastBenchmarks.Clear();
        foreach (var s in BenchmarkSession.List(BenchmarkSession.DefaultRoot)) PastBenchmarks.Add(s);
        SelectedPastBenchmark = PastBenchmarks.FirstOrDefault();
    }

    // ---- Flow ----------------------------------------------------------------------

    private void StartBench()
    {
        if (_recorder == null) { BenchSetupMessage = "Needs administrator rights to record frames. Use \"Relaunch as admin\"."; return; }
        if (_targetPid == null) { BenchSetupMessage = "Start the game first — it must appear as the target on the Frames tab."; return; }

        var option = BenchChange;
        string title;
        if (option?.Tweak is { } tw)
        {
            if (tw.Read().Status != TweakStatus.NotApplied)
            {
                BenchSetupMessage = "That tweak is already on, so there's no \"without\" to compare against.";
                RefreshBenchOptions();
                return;
            }
            title = tw.Title + (tw.TargetLabel is { } l ? $" — {l}" : "");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(ManualChangeText)) { BenchSetupMessage = "Describe the change you'll make, e.g. \"DLSS Quality → Balanced\"."; return; }
            title = ManualChangeText.Trim();
        }

        _bench = BenchmarkSession.Create(BenchmarkSession.DefaultRoot, _targetName, title,
            option?.Tweak?.Id, option?.Tweak?.Target, BenchRunsPerSide, BenchDuration);
        _benchAppliedTweak = false;
        ClearResults($"{_bench.ProcessName}: {title}", "Results appear here when every run is recorded.");
        UpdateBenchView();
        ShowNextInstruction();
    }

    private Tweak? BenchTweak => _bench is { TweakId: { } id } ? _catalog.Resolve(id, _bench.TweakTarget) : null;

    private void ShowNextInstruction()
    {
        if (_bench?.Next is not { } run) return;
        var total = _bench.Runs.Count;
        var on = run.Side == Side.Change;
        var what = _bench.IsTweak
            ? $"Headroom will switch \"{_bench.ChangeTitle}\" {(on ? "ON" : "OFF")} for you."
            : on ? $"Make sure the change is ON: {_bench.ChangeTitle}." : $"Make sure the change is OFF (your original setting): {_bench.ChangeTitle}.";
        BenchInstruction =
            $"Run {run.Index + 1} of {total} — {(on ? "WITH the change" : "BASELINE")}. {what} " +
            $"Go to your starting spot, press Record, switch to the game within {CountdownSeconds} s, and play the same route for {_bench.DurationSeconds} s.";
        BenchInstructionBrush = on ? Good : InfoBrush;
    }

    private void RecordBenchRun()
    {
        if (_bench?.Next is not { } run || _recorder == null) return;

        if (BenchTweak is { } t)
        {
            var err = SetTweakState(t, on: run.Side == Side.Change);
            if (err != null) { BenchInstruction = err; BenchInstructionBrush = Bad; return; }
        }

        _benchCountdown = CountdownSeconds;
        BenchInstruction = $"Recording starts in {_benchCountdown}… switch to the game now.";
        BenchInstructionBrush = Hot;
        _benchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _benchTimer.Tick += (_, _) => CountdownTick();
        _benchTimer.Start();
    }

    /// <summary>Puts the benchmarked tweak into the state this run needs. Returns an error message or null.</summary>
    private string? SetTweakState(Tweak t, bool on)
    {
        var active = _tweaks.ActiveFor(t);
        if (on && active == null)
        {
            var r = _tweaks.Apply(t);
            if (!r.Ok) return "Couldn't switch the tweak on: " + r.Message;
            _benchAppliedTweak = true;
        }
        else if (!on && active != null)
        {
            var r = _tweaks.Revert(active);
            if (!r.Ok) return "Couldn't switch the tweak off: " + r.Message;
        }
        RefreshTweaks();
        var status = t.Read().Status;
        return (status == TweakStatus.Applied) == on ? null : $"The tweak didn't end up {(on ? "on" : "off")} (now: {t.Read().Current}). Run not started.";
    }

    private void CountdownTick()
    {
        if (_bench?.Next is not { } run || _recorder == null) { StopCountdown(); return; }
        _benchCountdown--;
        if (_benchCountdown > 0)
        {
            BenchInstruction = $"Recording starts in {_benchCountdown}… switch to the game now.";
            return;
        }
        StopCountdown();

        if (_targetPid is not { } pid || !string.Equals(_targetName, _bench.ProcessName, StringComparison.OrdinalIgnoreCase))
        {
            BenchInstruction = $"The game in front is \"{_targetName}\", but this benchmark is for \"{_bench.ProcessName}\". Bring {_bench.ProcessName} to the front and press Record again.";
            BenchInstructionBrush = Bad;
            return;
        }

        try
        {
            _lastCaptureDir = _recorder.Start(pid, _targetName, TimeSpan.FromSeconds(_bench.DurationSeconds), _context);
            _recordEndsUtc = DateTime.UtcNow.AddSeconds(_bench.DurationSeconds);
            _benchAwaiting = true;
            BenchInstruction = $"Recording run {run.Index + 1}… play your route. Headroom stops automatically after {_bench.DurationSeconds} s.";
            BenchInstructionBrush = Good;
        }
        catch (Exception e)
        {
            BenchInstruction = "Couldn't start recording: " + e.Message;
            BenchInstructionBrush = Bad;
        }
        CommandManager.InvalidateRequerySuggested();
    }

    private void StopCountdown()
    {
        _benchTimer?.Stop();
        _benchTimer = null;
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnBenchRunCaptured(Headroom.Core.Frames.CaptureSummary s)
    {
        _benchAwaiting = false;
        if (_bench == null) return;
        _bench.RecordNext(s.OutputDirectory, s.Frames?.AvgFps, s.Frames?.OnePercentLowFps);
        UpdateBenchView();
        SelectedTab = Pages.Benchmark;

        if (_bench.IsComplete) _ = FinishBenchAsync(_bench);
        else
        {
            ShowNextInstruction();
            if (s.Frames == null)
            {
                BenchInstruction = "⚠ That run captured no frames (was the game minimized or in a menu?). It still counts; consider cancelling and starting again. " + BenchInstruction;
                BenchInstructionBrush = Hot;
            }
        }
    }

    private async Task FinishBenchAsync(BenchmarkSession session)
    {
        _benchBusy = true;
        BenchInstruction = "All runs recorded. Comparing…";
        BenchHeadline = "Comparing… (resampling 1,000 times)";
        try
        {
            var result = await Task.Run(session.Compare);
            ShowResult($"{session.ProcessName}: {session.ChangeTitle}", result);
            BenchShowKeepUndo = session.IsTweak && BenchTweak != null;
            if (BenchShowKeepUndo)
            {
                BenchWarnings.Insert(0, result.Overall == Outcome.Better
                    ? "Recommendation: keep the tweak."
                    : "Recommendation: undo the tweak — it didn't clearly help.");
            }
        }
        catch (Exception e)
        {
            ClearResults("Comparison failed", e.Message);
        }
        finally
        {
            _benchBusy = false;
            RefreshPastBenchmarks();
            UpdateBenchView();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private void FinishTweak(bool keep)
    {
        if (BenchTweak is not { } t) { BenchShowKeepUndo = false; return; }
        var err = SetTweakState(t, on: keep);
        TweakMessage = err ?? (keep ? $"Kept: {t.Title}. You can revert it any time on the Tweaks tab." : $"Undone: {t.Title} is back to how it was.");
        TweakMessageBrush = err == null ? Good : Bad;
        BenchWarnings.Insert(0, TweakMessage);
        BenchShowKeepUndo = false;
        CommandManager.InvalidateRequerySuggested();
    }

    private void CancelBench()
    {
        StopCountdown();
        var wasAwaiting = _benchAwaiting;
        _benchAwaiting = false; // must be cleared before Stop() so the partial capture isn't attached to a run
        if (wasAwaiting) _recorder?.Stop();

        if (_benchAppliedTweak && BenchTweak is { } t && _tweaks.ActiveFor(t) is { } active)
        {
            _tweaks.Revert(active);
            RefreshTweaks();
        }
        BenchInstruction = "Benchmark cancelled. Recorded runs are kept — you can resume it from \"Previous benchmarks\".";
        BenchInstructionBrush = Neutral;
        _bench = null;
        RefreshPastBenchmarks();
        UpdateBenchView();
    }

    private void OpenPastBench()
    {
        if (SelectedPastBenchmark is not { } s) return;
        var fresh = BenchmarkSession.Load(s.Directory);
        _bench = fresh;
        _benchAppliedTweak = BenchTweak is { } t && _tweaks.ActiveFor(t) != null;
        UpdateBenchView();
        if (fresh.IsComplete) _ = FinishBenchAsync(fresh);
        else
        {
            ClearResults($"{fresh.ProcessName}: {fresh.ChangeTitle}", "Resumed. Results appear when every run is recorded.");
            ShowNextInstruction();
        }
    }

    private async void QuickCompare()
    {
        if (CompareA is not { } a || CompareB is not { } b) return;
        _benchBusy = true;
        ClearResults($"Quick compare: {a.Label}  vs  {b.Label}", "Comparing…");
        try
        {
            var result = await Task.Run(() => BenchmarkComparer.Compare(
                [RunData.From("Capture A", CaptureStore.Load(a.Directory))],
                [RunData.From("Capture B", CaptureStore.Load(b.Directory))]));
            ShowResult($"Quick compare: A = {a.Label}  ·  B = {b.Label}", result);
        }
        catch (Exception e)
        {
            ClearResults("Comparison failed", e.Message);
        }
        finally
        {
            _benchBusy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    // ---- View helpers --------------------------------------------------------------

    private void UpdateBenchView()
    {
        BenchRuns.Clear();
        if (_bench != null)
        {
            var next = _bench.Next;
            foreach (var r in _bench.Runs)
            {
                var (status, brush) = r.Done
                    ? ($"✓  {r.AvgFps:F0} fps avg · {r.OnePercentLowFps:F0} 1% low", Good)
                    : r == next ? ("▶  next", Hot) : ("pending", Neutral);
                BenchRuns.Add(new BenchRunVm(r.Label, status, brush));
            }
        }
        Raise(nameof(BenchActive));
        Raise(nameof(BenchIdle));
        CommandManager.InvalidateRequerySuggested();
    }

    private void ClearResults(string title, string headline)
    {
        BenchTitle = title;
        BenchHeadline = headline;
        BenchHeadlineBrush = Neutral;
        BenchMetrics.Clear();
        BenchWarnings.Clear();
        BenchShowKeepUndo = false;
    }

    private void ShowResult(string title, ComparisonResult r)
    {
        BenchTitle = title;
        BenchHeadline = r.Headline;
        BenchHeadlineBrush = r.Overall switch
        {
            Outcome.Better => Good,
            Outcome.Worse => Bad,
            Outcome.Mixed => Hot,
            _ => Neutral,
        };

        BenchMetrics.Clear();
        foreach (var m in r.Metrics)
        {
            var (verdict, brush) = m.Outcome switch
            {
                Outcome.Better => ("Better", Good),
                Outcome.Worse => ("Worse", Bad),
                Outcome.NoDifference => ("No real difference", Neutral),
                _ => ("Unclear", Neutral),
            };
            if (!m.CountsTowardVerdict) brush = Neutral;
            BenchMetrics.Add(new MetricRowVm(m.Name,
                $"{m.Baseline:F1} {m.Unit}", $"{m.Change:F1} {m.Unit}",
                BenchmarkComparer.FormatDelta(m), "95%: " + BenchmarkComparer.FormatCi(m), verdict, brush, m.Note));
        }

        BenchWarnings.Clear();
        BenchWarnings.Add($"{r.BaselineRuns} baseline run(s), {r.BaselineFrames:N0} frames · {r.ChangeRuns} with-change run(s), {r.ChangeFrames:N0} frames.");
        foreach (var w in r.Warnings) BenchWarnings.Add("⚠ " + w);
    }
}
