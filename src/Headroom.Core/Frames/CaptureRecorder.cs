using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Headroom.Core.Analysis;
using Headroom.Core.Gpu;
using Headroom.Core.Telemetry;

namespace Headroom.Core.Frames;

public sealed record CaptureSummary(
    string ProcessName,
    int Pid,
    DateTime StartedUtc,
    double DurationSeconds,
    FrameStatsResult? Frames,
    double AvgCpuPct,
    double AvgBusiestThreadPct,
    double? AvgGpuPct,
    double? MaxGpuTempC,
    double? AvgGpuPowerW,
    string OutputDirectory);

/// <summary>
/// Records a fixed-length capture of one process: every frametime plus every sensor sample,
/// to Documents\Headroom\captures\&lt;timestamp&gt;_&lt;process&gt;\ (frames.csv, sensors.csv, summary.json).
/// This is the raw material Phase 2 (attribution) and Phase 4 (A/B testing) consume.
/// </summary>
public sealed class CaptureRecorder : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly FrameCapture _frames;
    private readonly SensorSampler _sensors;
    private readonly object _gate = new();
    private readonly List<double> _frametimes = [];
    private readonly List<SensorSample> _samples = [];

    private StreamWriter? _frameOut;
    private StreamWriter? _sensorOut;
    private Timer? _stopTimer;
    private volatile int _pid = -1;
    private string _name = "";
    private int _recordedPid;
    private string _dir = "";
    private DateTime _startUtc;
    private long _startTs;
    private double _startMono;

    public CaptureRecorder(FrameCapture frames, SensorSampler sensors)
    {
        _frames = frames;
        _sensors = sensors;
        _frames.FramePresented += OnFrame;
        _sensors.SampleReady += OnSample;
    }

    public static string CapturesRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Headroom", "captures");

    public bool IsRecording { get { lock (_gate) return _frameOut != null; } }

    /// <summary>Raised on a background thread when a capture finishes.</summary>
    public event Action<CaptureSummary>? Completed;

    public string Start(int pid, string processName, TimeSpan duration, SystemContext? context = null)
    {
        lock (_gate)
        {
            if (_frameOut != null) throw new InvalidOperationException("A capture is already running.");

            var invalid = Path.GetInvalidFileNameChars();
            var safe = new string(processName.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
            _dir = Path.Combine(CapturesRoot, $"{DateTime.Now:yyyyMMdd-HHmmss}_{safe}");
            Directory.CreateDirectory(_dir);

            _frameOut = new StreamWriter(Path.Combine(_dir, "frames.csv"));
            _frameOut.WriteLine("t_ms,frametime_ms");
            _sensorOut = new StreamWriter(Path.Combine(_dir, "sensors.csv"));
            _sensorOut.WriteLine("t_ms,cpu_pct,busiest_thread_pct,cpu_mhz,ram_used_gb,ram_total_gb,gpu_pct,gpu_temp_c,gpu_power_w,gpu_power_limit_w,gpu_core_mhz,vram_used_gb,vram_total_gb,gpu_limit_bits,gpu_limiters,disk_busy_pct,on_ac");

            if (context != null)
                File.WriteAllText(Path.Combine(_dir, "context.json"), JsonSerializer.Serialize(context, CaptureStore.Json));

            _frametimes.Clear();
            _samples.Clear();
            _name = processName;
            _startUtc = DateTime.UtcNow;
            _startTs = Stopwatch.GetTimestamp();
            _startMono = MonoClock.NowMs;
            _recordedPid = pid;
            _pid = pid;
            _stopTimer = new Timer(_ => Stop(), null, duration, Timeout.InfiniteTimeSpan);
            return _dir;
        }
    }

    private double ElapsedMs => Stopwatch.GetElapsedTime(_startTs).TotalMilliseconds;

    private void OnFrame(int pid, double monoMs, double ft)
    {
        if (pid != _pid) return;
        lock (_gate)
        {
            if (_frameOut == null || monoMs < _startMono) return;
            _frameOut.WriteLine(string.Create(Inv, $"{monoMs - _startMono:F3},{ft:F3}"));
            _frametimes.Add(ft);
        }
    }

    private void OnSample(SensorSample s)
    {
        if (_pid < 0) return;
        lock (_gate)
        {
            if (_sensorOut == null) return;
            var g = s.Gpu;
            var limiters = g == null ? "" : string.Join("|", GpuLimitReasons.Decode(g.LimitReasons));
            _sensorOut.WriteLine(string.Create(Inv,
                $"{s.MonoMs - _startMono:F0},{s.CpuTotalPct:F1},{s.CpuMaxCorePct:F1},{s.CpuEffectiveMhz:F0},{s.RamUsedGb:F2},{s.RamTotalGb:F2}," +
                $"{g?.UtilPct:F0},{g?.TempC:F0},{g?.PowerW:F1},{g?.PowerLimitW:F1},{g?.CoreMhz:F0},{g?.VramUsedGb:F2},{g?.VramTotalGb:F2},{g?.LimitReasons}," +
                $"\"{limiters}\",{s.DiskBusyPct:F1},{s.OnAcPower}"));
            _samples.Add(s);
        }
    }

    public CaptureSummary? Stop()
    {
        CaptureSummary summary;
        lock (_gate)
        {
            if (_frameOut == null) return null;
            _stopTimer?.Dispose();
            _stopTimer = null;
            var duration = ElapsedMs / 1000.0;
            _pid = -1;

            _frameOut.Dispose();
            _sensorOut?.Dispose();
            _frameOut = null;
            _sensorOut = null;

            static double Avg(IEnumerable<double> xs)
            {
                var v = xs.Where(x => !double.IsNaN(x)).ToList();
                return v.Count == 0 ? double.NaN : v.Average();
            }

            var gpu = _samples.Select(s => s.Gpu).OfType<GpuSample>().ToList();
            summary = new CaptureSummary(
                _name, _recordedPid, _startUtc, duration,
                FrameStats.Compute(_frametimes),
                Avg(_samples.Select(s => s.CpuTotalPct)),
                Avg(_samples.Select(s => s.CpuMaxCorePct)),
                gpu.Count == 0 ? null : Avg(gpu.Select(x => x.UtilPct)),
                gpu.Count == 0 ? null : gpu.Max(x => x.TempC),
                gpu.Count == 0 ? null : Avg(gpu.Select(x => x.PowerW)),
                _dir);

            File.WriteAllText(Path.Combine(_dir, "summary.json"), JsonSerializer.Serialize(summary, CaptureStore.Json));

            // Files are closed now, so the analysis reads exactly what was saved.
            try
            {
                var diagnosis = BottleneckAnalyzer.Analyze(CaptureStore.Load(_dir));
                File.WriteAllText(Path.Combine(_dir, "diagnosis.json"), JsonSerializer.Serialize(diagnosis, CaptureStore.Json));
            }
            catch (Exception e)
            {
                File.WriteAllText(Path.Combine(_dir, "diagnosis-error.txt"), e.ToString());
            }
        }

        try { Completed?.Invoke(summary); } catch { }
        return summary;
    }

    public void Dispose()
    {
        Stop();
        _frames.FramePresented -= OnFrame;
        _sensors.SampleReady -= OnSample;
    }
}
