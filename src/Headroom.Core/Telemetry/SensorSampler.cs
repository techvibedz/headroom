using System.Diagnostics;
using Headroom.Core.Gpu;
using Headroom.Core.Native;

namespace Headroom.Core.Telemetry;

/// <summary>
/// Samples CPU / RAM / disk (Windows performance counters) and NVIDIA GPU (NVML) on a fixed interval.
/// Driver-free: no kernel driver is loaded, nothing is written.
/// </summary>
public sealed class SensorSampler : IDisposable
{
    public const int HistoryCapacity = 600;

    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly Queue<SensorSample> _history = new();

    private PerformanceCounter? _cpuTotal;
    private PerformanceCounter[] _cores = [];
    private PerformanceCounter? _cpuPerf;
    private PerformanceCounter? _cpuBaseFreq;
    private PerformanceCounter? _diskIdle;
    private PerformanceCounter? _diskQueue;
    private NvidiaGpu? _gpu;
    private Task? _loop;

    public SensorSampler(TimeSpan interval) => _interval = interval;

    public SensorSample? Latest { get; private set; }
    public bool HasNvidiaGpu => _gpu != null;
    public string? GpuName => _gpu?.Name;

    /// <summary>When true, sampling is skipped (lets a hybrid-graphics laptop's dGPU go back to sleep).</summary>
    public bool Paused { get; set; }

    /// <summary>Raised on a background thread after each sample.</summary>
    public event Action<SensorSample>? SampleReady;

    public void Start()
    {
        if (_loop != null) return;
        InitCounters();
        _gpu = NvidiaGpu.TryOpen();
        _loop = Task.Run(LoopAsync);
    }

    public SensorSample[] GetHistory()
    {
        lock (_gate) return _history.ToArray();
    }

    private void InitCounters()
    {
        _cpuTotal = TryCounter("Processor Information", "% Processor Utility", "_Total")
                    ?? TryCounter("Processor", "% Processor Time", "_Total");
        _cpuPerf = TryCounter("Processor Information", "% Processor Performance", "_Total");
        _cpuBaseFreq = TryCounter("Processor Information", "Processor Frequency", "_Total");
        _diskIdle = TryCounter("PhysicalDisk", "% Idle Time", "_Total");
        _diskQueue = TryCounter("PhysicalDisk", "Avg. Disk Queue Length", "_Total");

        try
        {
            var cat = new PerformanceCounterCategory("Processor Information");
            _cores = cat.GetInstanceNames()
                .Where(n => !n.Contains("_Total", StringComparison.OrdinalIgnoreCase))
                .Select(n => (name: n, key: CoreKey(n)))
                .OrderBy(x => x.key.group).ThenBy(x => x.key.index)
                .Select(x => TryCounter("Processor Information", "% Processor Utility", x.name))
                .OfType<PerformanceCounter>()
                .ToArray();
        }
        catch { _cores = []; }

        // Rate counters return 0 on first read; prime them.
        foreach (var c in AllCounters()) SafeRead(c);
    }

    private static (int group, int index) CoreKey(string instance)
    {
        var parts = instance.Split(',');
        int.TryParse(parts.ElementAtOrDefault(0), out var g);
        int.TryParse(parts.ElementAtOrDefault(1), out var i);
        return (g, i);
    }

    private IEnumerable<PerformanceCounter> AllCounters()
    {
        foreach (var c in new[] { _cpuTotal, _cpuPerf, _cpuBaseFreq, _diskIdle, _diskQueue })
            if (c != null) yield return c;
        foreach (var c in _cores) yield return c;
    }

    private static PerformanceCounter? TryCounter(string category, string counter, string instance)
    {
        try
        {
            var pc = new PerformanceCounter(category, counter, instance, readOnly: true);
            _ = pc.RawValue; // throws if the counter doesn't exist
            return pc;
        }
        catch { return null; }
    }

    private static double SafeRead(PerformanceCounter? c)
    {
        if (c == null) return double.NaN;
        try { return c.NextValue(); } catch { return double.NaN; }
    }

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token))
            {
                if (Paused) continue;
                SensorSample s;
                try { s = TakeSample(); }
                catch { continue; }

                lock (_gate)
                {
                    _history.Enqueue(s);
                    while (_history.Count > HistoryCapacity) _history.Dequeue();
                }
                Latest = s;
                try { SampleReady?.Invoke(s); } catch { /* subscriber bug must not kill sampling */ }
            }
        }
        catch (OperationCanceledException) { }
    }

    private SensorSample TakeSample()
    {
        var cores = _cores.Select(c => Math.Clamp(SafeRead(c), 0, 100)).ToArray();
        var total = Math.Clamp(SafeRead(_cpuTotal), 0, 100);
        var maxCore = cores.Length > 0 ? cores.Max() : double.NaN;

        var perf = SafeRead(_cpuPerf);
        var baseMhz = SafeRead(_cpuBaseFreq);
        var effMhz = double.IsNaN(perf) || double.IsNaN(baseMhz) ? double.NaN : baseMhz * perf / 100.0;

        double ramUsed = double.NaN, ramTotal = double.NaN;
        if (Win32.GetMemory() is { } mem)
        {
            ramTotal = mem.total / 1073741824.0;
            ramUsed = (mem.total - mem.available) / 1073741824.0;
        }

        var idle = SafeRead(_diskIdle);
        var diskBusy = double.IsNaN(idle) ? double.NaN : Math.Clamp(100 - idle, 0, 100);

        GpuSample? gpu = null;
        try { gpu = _gpu?.Sample(); } catch { /* transient NVML failure */ }

        return new SensorSample(DateTime.UtcNow, total, maxCore, cores, effMhz, ramUsed, ramTotal,
            gpu, diskBusy, SafeRead(_diskQueue), Win32.IsOnAcPower(), MonoClock.NowMs);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        foreach (var c in AllCounters()) c.Dispose();
        _gpu?.Dispose();
        _cts.Dispose();
    }
}
