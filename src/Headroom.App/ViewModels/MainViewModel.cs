using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Headroom.Core.Analysis;
using Headroom.Core.Frames;
using Headroom.Core.Gpu;
using Headroom.Core.Inventory;
using Headroom.Core.Telemetry;
using Headroom.Core.Tweaks;

namespace Headroom.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private static Brush B(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private static readonly Brush Good = B("#34D399");
    private static readonly Brush Hot = B("#FBBF24");
    private static readonly Brush Bad = B("#F87171");
    private static readonly Brush Neutral = B("#8C96AB");
    private static readonly Brush InfoBrush = B("#60A5FA");

    private static readonly TimeSpan CaptureLength = TimeSpan.FromSeconds(60);

    private readonly SensorSampler _sensors;
    private readonly FrameCapture? _frames;
    private readonly CaptureRecorder? _recorder;
    private readonly DispatcherTimer _timer;

    // Live tiles
    private readonly TileVm _cpu = new("CPU load"), _thread = new("Busiest thread"), _cpuClk = new("CPU clock"),
        _ram = new("Memory"), _disk = new("Disk"), _power = new("Power source"),
        _gpu = new("GPU load"), _gpuTemp = new("GPU temperature"), _gpuPower = new("GPU power"),
        _gpuClk = new("GPU clock"), _vram = new("VRAM"), _gpuLimit = new("GPU clocks limited by");

    // Frame tiles
    private readonly TileVm _fAvg = new("Average FPS"), _f1 = new("1% low FPS"), _f01 = new("0.1% low FPS"),
        _fMed = new("Median frametime"), _fP99 = new("99th pct frametime"), _fStutter = new("Stutters");

    private int? _targetPid;
    private string _targetName = "";
    private DateTime? _recordEndsUtc;
    private string? _lastCaptureDir;
    private SystemContext? _context;
    private readonly Platform _platform = Platform.Windows();
    private readonly TweakCatalog _catalog;
    private readonly TweakEngine _tweaks;
    private int _tick;

    public MainViewModel()
    {
        IsElevated = FrameCapture.IsElevated;
        _catalog = new TweakCatalog(_platform);

        foreach (var t in new[] { _cpu, _thread, _cpuClk, _ram, _disk, _power, _gpu, _gpuTemp, _gpuPower, _gpuClk, _vram, _gpuLimit })
            Tiles.Add(t);
        foreach (var t in new[] { _fAvg, _f1, _f01, _fMed, _fP99, _fStutter })
            FrameTiles.Add(t);

        _tweaks = new TweakEngine(new TweakJournal(TweakJournal.DefaultPath), _catalog.Resolve, restorePoints: new WindowsRestorePoints());

        _sensors = new SensorSampler(TimeSpan.FromMilliseconds(500));
        _sensors.Start();

        if (IsElevated)
        {
            try
            {
                _frames = new FrameCapture();
                _frames.Start();
                _recorder = new CaptureRecorder(_frames, _sensors);
                _recorder.Completed += s => Application.Current?.Dispatcher.BeginInvoke(() => OnCaptureCompleted(s));
                FrameStatus = "Listening for frames. Start a game — it appears in the list within a second.";
            }
            catch (Exception ex)
            {
                _frames?.Dispose();
                _frames = null;
                FrameStatus = "Frame capture failed to start: " + ex.Message;
            }
        }
        else
        {
            FrameStatus = "Frame capture reads Windows' graphics event trace, which needs administrator rights. Everything else works without it.";
        }

        TogglePauseCommand = new RelayCommand(() =>
        {
            _sensors.Paused = !_sensors.Paused;
            Raise(nameof(PauseText));
        });
        RelaunchElevatedCommand = new RelayCommand(RelaunchElevated, () => !IsElevated);
        RecordCommand = new RelayCommand(StartRecording, () => _recorder != null && _targetPid != null && !_recorder.IsRecording);
        StopRecordCommand = new RelayCommand(() => _recorder?.Stop(), () => _recorder?.IsRecording == true);
        OpenCapturesCommand = new RelayCommand(OpenCaptures);
        AutoTargetCommand = new RelayCommand(() => SelectedProcess = null);
        RescanCommand = new RelayCommand(() => _ = LoadInventoryAsync());
        DiagnoseLiveCommand = new RelayCommand(DiagnoseLive);
        AnalyzeCaptureCommand = new RelayCommand(() => { if (SelectedCapture != null) DiagnoseCapture(SelectedCapture); }, () => SelectedCapture != null);
        RefreshCapturesCommand = new RelayCommand(RefreshCaptures);
        RefreshCaptures();
        RefreshTweaksCommand = new RelayCommand(RefreshTweaks);
        RevertAllCommand = new RelayCommand(RevertAll, () => _tweaks.Active().Count > 0);
        OpenJournalCommand = new RelayCommand(OpenJournal);
        UseTargetGameCommand = new RelayCommand(UseTargetGame, () => _targetPid != null);
        BrowseGameCommand = new RelayCommand(BrowseGame);
        InitBenchmark();
        RefreshTweaks();
        InitPhase5();
        InitShell();
        InitOptimize();

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();

        _ = LoadInventoryAsync();
    }

    // ---- Bindable state ------------------------------------------------------

    public bool IsElevated { get; }
    public bool NotElevated => !IsElevated;
    public string ElevationText => IsElevated ? "Administrator · frame capture on" : "Standard user · frame capture off";

    private string _subtitle = "Scanning system…";
    public string Subtitle { get => _subtitle; private set => Set(ref _subtitle, value); }

    public string PauseText => _sensors.Paused ? "Resume monitoring" : "Pause monitoring";

    public ObservableCollection<TileVm> Tiles { get; } = [];
    public ObservableCollection<TileVm> FrameTiles { get; } = [];
    public ObservableCollection<ProcessRowVm> Processes { get; } = [];
    public ObservableCollection<FindingVm> Findings { get; } = [];
    public ObservableCollection<InfoSectionVm> InventorySections { get; } = [];

    private IReadOnlyList<double> _cpuHistory = [], _threadHistory = [], _gpuHistory = [], _gpuTempHistory = [], _frametimeHistory = [];
    public IReadOnlyList<double> CpuHistory { get => _cpuHistory; private set => Set(ref _cpuHistory, value); }
    public IReadOnlyList<double> ThreadHistory { get => _threadHistory; private set => Set(ref _threadHistory, value); }
    public IReadOnlyList<double> GpuHistory { get => _gpuHistory; private set => Set(ref _gpuHistory, value); }
    public IReadOnlyList<double> GpuTempHistory { get => _gpuTempHistory; private set => Set(ref _gpuTempHistory, value); }
    public IReadOnlyList<double> FrametimeHistory { get => _frametimeHistory; private set => Set(ref _frametimeHistory, value); }

    private ProcessRowVm? _selectedProcess;
    public ProcessRowVm? SelectedProcess { get => _selectedProcess; set => Set(ref _selectedProcess, value); }

    private string _targetText = "No game detected yet";
    public string TargetText { get => _targetText; private set => Set(ref _targetText, value); }

    private string _frameStatus = "";
    public string FrameStatus { get => _frameStatus; private set => Set(ref _frameStatus, value); }

    private string _recordStatus = "Records 60 s of frametimes + sensors for the target process.";
    public string RecordStatus { get => _recordStatus; private set => Set(ref _recordStatus, value); }

    private string _inventoryStatus = "";
    public string InventoryStatus { get => _inventoryStatus; private set => Set(ref _inventoryStatus, value); }

    private string _liveNote = "";
    public string LiveNote { get => _liveNote; private set => Set(ref _liveNote, value); }

    public ICommand DiagnoseLiveCommand { get; }
    public ICommand AnalyzeCaptureCommand { get; }
    public ICommand RefreshCapturesCommand { get; }

    private int _selectedTab;
    public int SelectedTab { get => _selectedTab; set => Set(ref _selectedTab, value); }

    public ObservableCollection<CaptureInfo> Captures { get; } = [];
    private CaptureInfo? _selectedCapture;
    public CaptureInfo? SelectedCapture { get => _selectedCapture; set => Set(ref _selectedCapture, value); }

    public ObservableCollection<VerdictVm> Verdicts { get; } = [];
    public ObservableCollection<string> DiagnosisNotes { get; } = [];

    private string _diagnosisTitle = "No diagnosis yet";
    public string DiagnosisTitle { get => _diagnosisTitle; private set => Set(ref _diagnosisTitle, value); }

    private string _diagnosisSummary = "Play a game, then press \"Diagnose last 30 s\" — or record a capture on the Frames tab and it's diagnosed automatically.";
    public string DiagnosisSummary { get => _diagnosisSummary; private set => Set(ref _diagnosisSummary, value); }

    private string _stutterText = "";
    public string StutterText { get => _stutterText; private set => Set(ref _stutterText, value); }

    private string _liveHint = "Watching…";
    public string LiveHint { get => _liveHint; private set => Set(ref _liveHint, value); }

    private Brush _liveHintBrush = Neutral;
    public Brush LiveHintBrush { get => _liveHintBrush; private set => Set(ref _liveHintBrush, value); }

    public ICommand RefreshTweaksCommand { get; }
    public ICommand RevertAllCommand { get; }
    public ICommand OpenJournalCommand { get; }
    public ICommand UseTargetGameCommand { get; }
    public ICommand BrowseGameCommand { get; }

    public ObservableCollection<TweakVm> Tweaks { get; } = [];
    public ObservableCollection<TweakVm> GameTweaks { get; } = [];
    public ObservableCollection<string> TweakHistory { get; } = [];

    private string _tweakMessage = "Every change below is written to a journal first and can be undone with one click. The main list needs no admin and no reboot.";
    public string TweakMessage { get => _tweakMessage; private set => Set(ref _tweakMessage, value); }

    private Brush _tweakMessageBrush = Neutral;
    public Brush TweakMessageBrush { get => _tweakMessageBrush; private set => Set(ref _tweakMessageBrush, value); }

    private string? _gameExe;
    public string GameExeText => _gameExe is null ? "No game chosen" : _gameExe;

    public ICommand TogglePauseCommand { get; }
    public ICommand RelaunchElevatedCommand { get; }
    public ICommand RecordCommand { get; }
    public ICommand StopRecordCommand { get; }
    public ICommand OpenCapturesCommand { get; }
    public ICommand AutoTargetCommand { get; }
    public ICommand RescanCommand { get; }

    // ---- Refresh loop ----------------------------------------------------------

    private void Refresh()
    {
        if (_sensors.Latest is { } s) UpdateLive(s);

        var hist = _sensors.GetHistory();
        CpuHistory = hist.Select(h => h.CpuTotalPct).ToArray();
        ThreadHistory = hist.Select(h => h.CpuMaxCorePct).ToArray();
        GpuHistory = hist.Select(h => h.Gpu?.UtilPct ?? double.NaN).ToArray();
        GpuTempHistory = hist.Select(h => h.Gpu?.TempC ?? double.NaN).ToArray();

        if (_frames != null) UpdateFrames(_frames);
        if (++_tick % 4 == 0) UpdateLiveHint(hist);

        if (_recordEndsUtc is { } end && _recorder?.IsRecording == true)
        {
            var left = Math.Max(0, (end - DateTime.UtcNow).TotalSeconds);
            RecordStatus = $"Recording {_targetName}… {left:F0} s left. Keep playing normally.";
        }
    }

    private static string F(double v, string fmt, string suffix = "")
        => double.IsNaN(v) ? "—" : v.ToString(fmt, CultureInfo.CurrentCulture) + suffix;

    private void UpdateLive(SensorSample s)
    {
        _cpu.Update(F(s.CpuTotalPct, "F0", "%"), $"{s.CpuCorePct.Length} logical processors");
        _thread.Update(F(s.CpuMaxCorePct, "F0", "%"), "near 100% while GPU idles = CPU-bound",
            s.CpuMaxCorePct >= 90 ? Hot : null);
        _cpuClk.Update(double.IsNaN(s.CpuEffectiveMhz) ? "—" : $"{s.CpuEffectiveMhz / 1000:F2} GHz", "effective, all cores");
        var ramFrac = s.RamUsedGb / s.RamTotalGb;
        _ram.Update($"{F(s.RamUsedGb, "F1")} / {F(s.RamTotalGb, "F0")} GB", F(ramFrac * 100, "F0", "% used"),
            ramFrac > 0.9 ? Bad : ramFrac > 0.8 ? Hot : null);
        _disk.Update(F(s.DiskBusyPct, "F0", "% busy"), "queue " + F(s.DiskQueue, "F1"), s.DiskBusyPct > 90 ? Hot : null);
        _power.Update(s.OnAcPower switch { true => "Plugged in", false => "Battery", _ => "—" },
            s.OnAcPower == false ? "performance is capped on battery" : "",
            s.OnAcPower == false ? Bad : null);

        if (s.Gpu is { } g)
        {
            _gpu.Update(F(g.UtilPct, "F0", "%"), "memory controller " + F(g.MemControllerPct, "F0", "%"),
                g.UtilPct >= 95 ? Good : null);
            _gpuTemp.Update(F(g.TempC, "F0", " °C"), "", g.TempC >= 87 ? Bad : g.TempC >= 80 ? Hot : null);
            var atLimit = g.PowerLimitW > 0 && g.PowerW >= g.PowerLimitW * 0.95;
            _gpuPower.Update(F(g.PowerW, "F0", " W"), "limit " + F(g.PowerLimitW, "F0", " W"), atLimit ? Hot : null);
            _gpuClk.Update(F(g.CoreMhz, "F0", " MHz"), "memory " + F(g.MemMhz, "F0", " MHz"));
            var vFrac = g.VramUsedGb / g.VramTotalGb;
            _vram.Update($"{F(g.VramUsedGb, "F1")} / {F(g.VramTotalGb, "F1")} GB", F(vFrac * 100, "F0", "% used"),
                vFrac > 0.95 ? Bad : vFrac > 0.85 ? Hot : null);
            // At idle the driver reports power/thermal flags routinely; they only mean something under load.
            if (g.UtilPct < 20)
            {
                _gpuLimit.Update("Idle", "limits only matter under load");
            }
            else
            {
                var reasons = GpuLimitReasons.Decode(g.LimitReasons);
                var limited = reasons.Any(r => r.StartsWith("Power") || r == "Thermal");
                _gpuLimit.Update(reasons.Count == 0 ? "Nothing" : string.Join(", ", reasons),
                    limited ? "clocks are being held back" : "", limited ? Hot : null);
            }
            LiveNote = "On hybrid-graphics laptops, polling keeps the NVIDIA GPU awake. Pause monitoring when you're not gaming.";
        }
        else
        {
            foreach (var t in new[] { _gpu, _gpuTemp, _gpuPower, _gpuClk, _vram, _gpuLimit })
                t.Update("—", "no NVIDIA GPU via NVML");
            LiveNote = "";
        }
    }

    private void UpdateFrames(FrameCapture frames)
    {
        var active = frames.GetActiveProcesses();

        foreach (var row in Processes.ToList())
        {
            if (row != SelectedProcess && active.All(a => a.Pid != row.Pid)) Processes.Remove(row);
        }
        foreach (var a in active)
        {
            var row = Processes.FirstOrDefault(r => r.Pid == a.Pid);
            if (row == null) Processes.Add(row = new ProcessRowVm(a.Pid, a.Name));
            row.Fps = $"{a.Fps:F0} fps";
        }
        if (SelectedProcess != null && active.All(a => a.Pid != SelectedProcess.Pid)) SelectedProcess.Fps = "idle";

        if (_recorder?.IsRecording != true)
        {
            if (SelectedProcess != null)
            {
                _targetPid = SelectedProcess.Pid;
                _targetName = SelectedProcess.Name;
                TargetText = $"Target: {_targetName} (pinned)";
            }
            else if (FrameCapture.PickAutoTarget(active) is { } auto)
            {
                _targetPid = auto.Pid;
                _targetName = auto.Name;
                TargetText = $"Target: {_targetName} (auto — foreground or busiest)";
            }
            else
            {
                _targetPid = null;
                TargetText = "No game detected yet";
            }
        }

        if (_targetPid is not { } pid)
        {
            foreach (var t in FrameTiles) t.Update("—");
            FrametimeHistory = [];
            return;
        }

        var ft = frames.GetFrametimes(pid, 10_000);
        FrametimeHistory = ft.Length > 600 ? ft[^600..] : ft;

        if (FrameStats.Compute(ft) is not { } st)
        {
            foreach (var t in FrameTiles) t.Update("—");
            return;
        }

        var lowRatio = st.OnePercentLowFps / st.AvgFps;
        _fAvg.Update($"{st.AvgFps:F0}", $"{st.Frames} frames, last 10 s");
        _f1.Update($"{st.OnePercentLowFps:F0}", $"{lowRatio * 100:F0}% of average", lowRatio < 0.5 ? Bad : lowRatio < 0.7 ? Hot : Good);
        _f01.Update($"{st.PointOnePercentLowFps:F0}", "worst 1 in 1000 frames");
        _fMed.Update($"{st.MedianMs:F1} ms", "");
        _fP99.Update($"{st.P99Ms:F1} ms", $"worst {st.MaxMs:F0} ms");
        _fStutter.Update($"{st.Stutters}", $"frames > {FrameStats.StutterFactor:0.#}× median",
            st.Stutters > st.Frames / 100 ? Hot : null);
    }

    // ---- Actions ---------------------------------------------------------------

    private void StartRecording()
    {
        if (_recorder == null || _targetPid is not { } pid) return;
        try
        {
            _lastCaptureDir = _recorder.Start(pid, _targetName, CaptureLength, _context);
            _recordEndsUtc = DateTime.UtcNow + CaptureLength;
        }
        catch (Exception ex)
        {
            RecordStatus = "Could not start recording: " + ex.Message;
        }
    }

    private void OnCaptureCompleted(CaptureSummary s)
    {
        _recordEndsUtc = null;
        _lastCaptureDir = s.OutputDirectory;
        RecordStatus = s.Frames is { } f
            ? $"Saved {s.ProcessName}: {f.AvgFps:F0} avg / {f.OnePercentLowFps:F0} 1% low / {f.PointOnePercentLowFps:F0} 0.1% low over {s.DurationSeconds:F0} s."
            : $"Saved {s.ProcessName}, but no frames were captured — was the game in a menu or minimized?";
        CommandManager.InvalidateRequerySuggested();

        RefreshCaptures();
        if (_benchAwaiting)
        {
            OnBenchRunCaptured(s);
            return;
        }
        var info = Captures.FirstOrDefault(c => c.Directory == s.OutputDirectory);
        if (info != null)
        {
            SelectedCapture = info;
            DiagnoseCapture(info);
            SelectedTab = Pages.Diagnose;
        }
    }

    private void OpenCaptures()
    {
        var dir = _lastCaptureDir ?? CaptureRecorder.CapturesRoot;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private static void RelaunchElevated()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
            Application.Current.Shutdown();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // User declined the UAC prompt; keep running unelevated.
        }
    }

    // ---- Diagnosis ---------------------------------------------------------------

    private void UpdateLiveHint(SensorSample[] hist)
    {
        if (_sensors.Paused) { LiveHint = "Monitoring paused."; LiveHintBrush = Neutral; return; }
        var cutoff = MonoClock.NowMs - 10_000;
        var recent = hist.Where(h => h.MonoMs >= cutoff).Select(SamplePoint.From).ToList();
        var d = BottleneckAnalyzer.Analyze(new AnalysisInput("live", [], recent, _context));
        if (d.Primary is { } v)
        {
            LiveHint = $"Right now: {v.Title}  ·  {v.ConfidenceLabel.ToLowerInvariant()}";
            LiveHintBrush = BrushFor(v, 0);
        }
        else
        {
            LiveHint = d.Notes.Any(n => n.Contains("idle")) ? "Right now: system is idle." : "Right now: gathering data…";
            LiveHintBrush = Neutral;
        }
    }

    private void DiagnoseLive()
    {
        var cutoff = MonoClock.NowMs - 30_000;
        var samples = _sensors.GetHistory().Where(h => h.MonoMs >= cutoff).Select(SamplePoint.From).ToList();
        var frames = _frames != null && _targetPid is { } pid ? _frames.GetFramePoints(pid, 30_000) : [];
        var name = frames.Length > 0 ? _targetName : "system (no game frames)";
        ShowDiagnosis(BottleneckAnalyzer.Analyze(new AnalysisInput(name, frames, samples, _context)), "last 30 s, live");
        SelectedTab = Pages.Diagnose;
    }

    private void DiagnoseCapture(CaptureInfo info)
    {
        try
        {
            ShowDiagnosis(BottleneckAnalyzer.Analyze(CaptureStore.Load(info.Directory)), $"capture from {info.Started:g}");
        }
        catch (Exception ex)
        {
            Verdicts.Clear();
            DiagnosisNotes.Clear();
            DiagnosisTitle = "Could not read that capture";
            DiagnosisSummary = ex.Message;
            StutterText = "";
        }
    }

    private void RefreshCaptures()
    {
        var selected = SelectedCapture?.Directory;
        Captures.Clear();
        foreach (var c in CaptureStore.List(CaptureRecorder.CapturesRoot)) Captures.Add(c);
        SelectedCapture = Captures.FirstOrDefault(c => c.Directory == selected) ?? Captures.FirstOrDefault();
    }

    private void ShowDiagnosis(Diagnosis d, string source)
    {
        DiagnosisTitle = d.Primary is { } p ? $"{d.ProcessName}: {p.Title}" : $"{d.ProcessName}: no verdict";
        var parts = new List<string> { source, $"{d.DurationSeconds:F0} s", $"{d.SampleCount} sensor samples" };
        if (d.Frames is { } f)
            parts.Add($"{f.AvgFps:F0} fps avg · {f.OnePercentLowFps:F0} 1% low · {f.PointOnePercentLowFps:F0} 0.1% low");
        DiagnosisSummary = string.Join("  ·  ", parts);

        StutterText = d.Stutters is { Total: > 0 } st
            ? $"{st.Total} stutters: {st.NearDiskActivity} near heavy disk use, {st.NearVramFull} with VRAM full, {st.NearCpuSaturation} with the CPU saturated, {st.Unexplained} unexplained."
            : d.Stutters != null ? "No stutters in this capture." : "";

        Verdicts.Clear();
        for (var i = 0; i < d.Verdicts.Count; i++)
        {
            var v = d.Verdicts[i];
            Verdicts.Add(new VerdictVm(
                i == 0 ? "MAIN LIMIT" : "ALSO SEEN",
                v.Title, v.ConfidenceLabel, Math.Round(v.Confidence * 100), BrushFor(v, i), v.Evidence, v.Actions));
        }

        DiagnosisNotes.Clear();
        foreach (var n in d.Notes) DiagnosisNotes.Add(n);

        _lastDiagnosis = d;
        RefreshAdvice();
    }

    private static Brush BrushFor(Verdict v, int rank) => v.Kind switch
    {
        BottleneckKind.Battery => Bad,
        BottleneckKind.FrameCap => Good,
        BottleneckKind.Undetermined => Neutral,
        BottleneckKind.GpuThermal or BottleneckKind.Vram or BottleneckKind.SystemRam or BottleneckKind.Disk => Hot,
        _ => rank == 0 ? InfoBrush : Neutral,
    };

    // ---- Tweaks -------------------------------------------------------------------

    private void RefreshTweaks()
    {
        Tweaks.Clear();
        foreach (var t in _catalog.Global()) Tweaks.Add(ToVm(t));

        GameTweaks.Clear();
        if (_gameExe != null) foreach (var t in _catalog.ForGame(_gameExe)) GameTweaks.Add(ToVm(t));

        // Changes Headroom made for games not currently selected stay visible and revertable.
        string[] perGame = [TweakCatalog.GpuPreferenceId, TweakCatalog.CpuPriorityId, TweakCatalog.FullscreenOptId];
        foreach (var a in _tweaks.Active().Where(a => perGame.Contains(a.TweakId) && a.Target != _gameExe))
            if (_catalog.Resolve(a.TweakId, a.Target) is { } other) GameTweaks.Add(ToVm(other));

        TweakHistory.Clear();
        foreach (var e in _tweaks.Journal.ReadAll().OrderByDescending(e => e.AtUtc).Take(20))
        {
            var op = e.Op switch { JournalOp.Apply => "Applied", JournalOp.Reverted => "Reverted", _ => "Failed" };
            TweakHistory.Add($"{e.AtUtc.ToLocalTime():g}   {op}   {e.Title}" + (e.Detail is { } d ? $"   ({d})" : ""));
        }
        if (TweakHistory.Count == 0) TweakHistory.Add("No changes yet.");
        RefreshAdvanced();
        RefreshOptimize();
        RefreshProfiles();
        RefreshBenchOptions();
        CommandManager.InvalidateRequerySuggested();
    }

    private TweakVm ToVm(Tweak t)
    {
        TweakState state;
        try { state = t.Read(); }
        catch (Exception e) { state = new TweakState(TweakStatus.NotApplicable, "Unknown", e.Message); }

        var active = _tweaks.ActiveFor(t);
        var needsAdmin = t.RequiresAdmin && !IsElevated;
        if (active != null)
        {
            var by = active.Source?.StartsWith(Headroom.Core.Profiles.ProfileRunner.SourcePrefix) == true
                ? $"Applied by profile ({active.Source[Headroom.Core.Profiles.ProfileRunner.SourcePrefix.Length..]})"
                : "Applied by Headroom";
            if (t.Category == "Startup")
                return new TweakVm(t.TargetLabel ?? t.Title, null, t.Description, t.ExpectedImpact, state.Current, "Disabled by Headroom", Good,
                    needsAdmin ? null : "Enable", needsAdmin ? null : new RelayCommand(() => RunTweak(() => _tweaks.Revert(active)), () => !_tweakBusy));
            return new TweakVm(t.Title, t.TargetLabel, t.Description, t.ExpectedImpact, state.Current,
                needsAdmin ? by + " · revert needs admin" : by, Good,
                needsAdmin ? null : "Revert", needsAdmin ? null : new RelayCommand(() => RunTweak(() => _tweaks.Revert(active)), () => !_tweakBusy));
        }

        if (t.Category == "Startup")
            return state.Status == TweakStatus.NotApplied
                ? new TweakVm(t.TargetLabel ?? t.Title, null, t.Description, t.ExpectedImpact, state.Current, needsAdmin ? "Needs admin" : "Starts with Windows", needsAdmin ? Neutral : Hot,
                    needsAdmin ? null : "Disable", needsAdmin ? null : new RelayCommand(() => RunTweak(() => _tweaks.Apply(t)), () => !_tweakBusy))
                : new TweakVm(t.TargetLabel ?? t.Title, null, t.Description, t.ExpectedImpact, state.Current, "Disabled", Neutral, null, null);

        return state.Status switch
        {
            TweakStatus.NotApplied when needsAdmin => new TweakVm(t.Title, t.TargetLabel, t.Description, t.ExpectedImpact, state.Current,
                "Needs admin", Neutral, null, null),
            TweakStatus.NotApplied => new TweakVm(t.Title, t.TargetLabel, t.Description, t.ExpectedImpact, state.Current,
                t.Recommended ? "Recommended" : "Only if you have the problem", t.Recommended ? Hot : Neutral, "Apply",
                new RelayCommand(() => RunTweak(() => _tweaks.Apply(t)), () => !_tweakBusy)),
            TweakStatus.Applied => new TweakVm(t.Title, t.TargetLabel, t.Description, t.ExpectedImpact, state.Current,
                "Already set", Neutral, null, null),
            _ => new TweakVm(t.Title, t.TargetLabel, t.Description, t.ExpectedImpact, state.Current,
                state.Reason ?? "Not applicable", Neutral, null, null),
        };
    }

    private async void RunTweak(Func<TweakResult> action)
    {
        // Off the UI thread: advanced tweaks create a System Restore point, which can take 10–30 s.
        if (_tweakBusy) return;
        _tweakBusy = true;
        TweakMessage = "Working…";
        TweakMessageBrush = Neutral;
        CommandManager.InvalidateRequerySuggested();
        TweakResult r;
        try { r = await Task.Run(action); }
        catch (Exception e) { r = new TweakResult(false, e.Message); }
        finally { _tweakBusy = false; }
        TweakMessage = r.Message;
        TweakMessageBrush = r.Ok ? Good : Bad;
        RefreshTweaks();
    }

    private void RevertAll()
    {
        var results = _tweaks.RevertAll();
        var failed = results.Where(r => !r.Ok).ToList();
        TweakMessage = failed.Count == 0
            ? $"Reverted {results.Count} change{(results.Count == 1 ? "" : "s")}. Everything Headroom changed is back the way it was."
            : string.Join(" ", failed.Select(f => f.Message));
        TweakMessageBrush = failed.Count == 0 ? Good : Bad;
        RefreshTweaks();
    }

    private void OpenJournal()
    {
        var path = _tweaks.Journal.Path;
        if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        else { TweakMessage = "The journal is created with the first change."; TweakMessageBrush = Neutral; }
    }

    private void UseTargetGame()
    {
        if (_targetPid is not { } pid) return;
        var exe = FrameCapture.ExePath(pid);
        if (exe == null)
        {
            TweakMessage = $"Windows won't reveal where {_targetName} is installed (common with anti-cheat). Use \"Choose game…\" instead.";
            TweakMessageBrush = Hot;
            return;
        }
        SetGameExe(exe);
    }

    private void BrowseGame()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Games (*.exe)|*.exe", Title = "Choose the game's .exe" };
        if (dlg.ShowDialog() == true) SetGameExe(dlg.FileName);
    }

    private void SetGameExe(string exe)
    {
        _gameExe = exe;
        Raise(nameof(GameExeText));
        RefreshTweaks();
    }

    // ---- Inventory ---------------------------------------------------------------

    private async Task LoadInventoryAsync()
    {
        InventoryStatus = "Scanning…";
        try
        {
            var inv = await Task.Run(InventoryCollector.Collect);
            var findings = InventoryAnalyzer.Analyze(inv);
            _context = SystemContext.From(inv);
            _inventory = inv;
            RefreshAdvice();

            Findings.Clear();
            foreach (var f in findings)
            {
                var (label, brush) = f.Severity switch
                {
                    Severity.Warning => ("Fix this", Bad),
                    Severity.Suggestion => ("Worth trying", Hot),
                    _ => ("Good to know", InfoBrush),
                };
                Findings.Add(new FindingVm(label, f.Title, f.Detail, brush));
            }
            if (findings.Count == 0)
                Findings.Add(new FindingVm("All clear", "No configuration problems found",
                    "Nothing in your Windows, display, power or memory setup is obviously holding games back.", Good));

            InventorySections.Clear();
            foreach (var section in BuildSections(inv)) InventorySections.Add(section);

            var actionable = findings.Count(f => f.Severity != Severity.Info);
            InventoryStatus = actionable == 0 ? "No obvious problems." : $"{actionable} thing{(actionable == 1 ? "" : "s")} worth fixing.";

            var dgpu = inv.Gpus.FirstOrDefault(g => !g.IsIntegrated) ?? inv.Gpus.FirstOrDefault();
            Subtitle = $"{inv.Cpu.Name} · {dgpu?.Name ?? "unknown GPU"} · {inv.Memory.TotalBytes / (double)(1UL << 30):F0} GB RAM"
                       + (inv.Os.IsLaptop ? " · laptop" : "");
        }
        catch (Exception ex)
        {
            InventoryStatus = "Scan failed: " + ex.Message;
        }
    }

    private static IEnumerable<InfoSectionVm> BuildSections(SystemInventory inv)
    {
        static string Gb(ulong bytes) => $"{bytes / (double)(1UL << 30):0.#} GB";
        static string YesNo(bool? b) => b switch { true => "On", false => "Off", _ => "Unknown" };

        yield return new("System",
        [
            new("Windows", $"{inv.Os.Caption} (build {inv.Os.Build})"),
            new("Form factor", inv.Os.IsLaptop ? "Laptop" : "Desktop"),
            new("BIOS", $"{inv.Os.BiosVendor} {inv.Os.BiosVersion}".Trim()),
        ]);

        yield return new("Processor",
        [
            new("Model", inv.Cpu.Name),
            new("Cores / threads", $"{inv.Cpu.Cores} / {inv.Cpu.Threads}"),
            new("Base clock", $"{inv.Cpu.MaxClockMhz} MHz"),
        ]);

        var memRows = new List<InfoRow> { new("Installed", Gb(inv.Memory.TotalBytes)) };
        memRows.AddRange(inv.Memory.Modules.Select(m => new InfoRow(m.Slot,
            $"{Gb(m.CapacityBytes)} {m.Type} @ {m.ConfiguredMts} MT/s (rated {m.RatedMts})")));
        yield return new("Memory", memRows);

        var gpuRows = new List<InfoRow>();
        foreach (var g in inv.Gpus)
        {
            var parts = new List<string> { g.IsIntegrated ? "integrated" : "discrete", "driver " + g.DriverVersion };
            if (g.VramBytes is { } v) parts.Add(Gb(v) + " VRAM");
            if (g.Bar1Bytes is { } b) parts.Add($"BAR1 {b / (1 << 20)} MB" + (g.VramBytes is { } vv && b >= vv * 0.9 ? " (Resizable BAR on)" : ""));
            if (g.PcieMaxGen is { } gen && g.PcieMaxWidth is { } w) parts.Add($"PCIe Gen{gen} x{w}");
            if (g.MaxCoreMhz is { } mhz) parts.Add($"max {mhz} MHz");
            gpuRows.Add(new InfoRow(g.Name, string.Join(" · ", parts)));
        }
        yield return new("Graphics", gpuRows);

        yield return new("Displays", inv.Displays.Select(d => new InfoRow(
            d.Device.Replace(@"\\.\", "") + (d.Primary ? " (primary)" : ""),
            $"{d.Width}×{d.Height} @ {d.CurrentHz} Hz (max {d.MaxHzAtResolution} Hz)")).ToList());

        yield return new("Storage", inv.Disks.Select(d => new InfoRow(d.Name, $"{d.Media} · {d.Bus} · {Gb(d.SizeBytes)}")).ToList());

        yield return new("Power",
        [
            new("Source", inv.Power.OnAc switch { true => "AC", false => "Battery", _ => "Unknown" }
                          + (inv.Power.BatteryPercent is { } p ? $" · battery {p}%" : "")),
            new("Power plan", inv.Power.PlanName),
            new("Power mode", inv.Power.PowerMode ?? "Unknown"),
        ]);

        yield return new("Windows gaming settings",
        [
            new("Hardware GPU scheduling", YesNo(inv.Gaming.HardwareGpuScheduling)),
            new("Game Mode", YesNo(inv.Gaming.GameModeOn)),
            new("Background recording", YesNo(inv.Gaming.BackgroundRecording)),
            new("Virtualization-based security", YesNo(inv.Gaming.VbsRunning)),
            new("Memory Integrity (HVCI)", YesNo(inv.Gaming.MemoryIntegrityRunning)),
        ]);

        if (inv.ProbeErrors.Count > 0)
            yield return new("Probes that failed", inv.ProbeErrors.Select(e => new InfoRow("", e)).ToList());
    }

    public void Dispose()
    {
        _timer.Stop();
        _benchTimer?.Stop();
        _profileTimer?.Stop();
        try { _boost?.Stop(); } catch { /* best effort on exit */ }
        _recorder?.Dispose();
        _frames?.Dispose();
        _sensors.Dispose();
    }
}
