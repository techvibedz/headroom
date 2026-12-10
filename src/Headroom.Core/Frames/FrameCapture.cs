using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace Headroom.Core.Frames;

public sealed record PresentingProcess(int Pid, string Name, double Fps);

/// <summary>One frame: when it was presented (<see cref="Telemetry.MonoClock"/> ms) and how long it took.</summary>
public sealed record FramePoint(double TMs, double FtMs);

/// <summary>
/// Real per-frame timing from ETW present events — the same signal PresentMon/CapFrameX use.
/// Listens to the DXGI (D3D10/11/12, and Vulkan/OpenGL titles that present via DXGI interop) and D3D9 providers.
/// Frametime = interval between consecutive Present() calls of a process ("MsBetweenPresents").
/// Requires administrator rights to start a real-time ETW session.
/// </summary>
public sealed class FrameCapture : IDisposable
{
    private const string SessionName = "Headroom-Frametimes";

    private static readonly Guid DxgiProvider = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid D3D9Provider = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    private const ulong PresentKeywords = 0x8000000000000001UL; // Analytic channel | Events

    private const int DxgiPresentStart = 42;
    private const int DxgiPresentMpoStart = 55;
    private const int D3D9PresentStart = 1;

    /// <summary>Gaps longer than this (alt-tab, loading, pause) are treated as a break, not a frame.</summary>
    public const double MaxFrametimeMs = 500;

    private readonly ConcurrentDictionary<int, ProcessFrames> _procs = new();
    private readonly int _selfPid = Environment.ProcessId;
    private TraceEventSession? _session;
    private Thread? _thread;

    private double _monoAtSessionStart;

    /// <summary>Raised on the ETW thread for every measured frame: (pid, present time in MonoClock ms, frametime ms).</summary>
    public event Action<int, double, double>? FramePresented;

    public bool IsRunning => _session != null;

    public static bool IsElevated
    {
        get
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public void Start()
    {
        if (_session != null) return;
        if (!IsElevated) throw new UnauthorizedAccessException("Frame capture needs administrator rights (ETW real-time session).");

        // Create option replaces a stale session left behind by a crashed previous run.
        var session = new TraceEventSession(SessionName, TraceEventSessionOptions.Create) { StopOnDispose = true };
        session.EnableProvider(DxgiProvider, TraceEventLevel.Verbose, PresentKeywords);
        session.EnableProvider(D3D9Provider, TraceEventLevel.Verbose, PresentKeywords);
        _monoAtSessionStart = Telemetry.MonoClock.NowMs;
        session.Source.AllEvents += OnEvent;
        _session = session;

        _thread = new Thread(() =>
        {
            try { session.Source.Process(); }
            catch { /* session disposed */ }
        })
        { IsBackground = true, Name = "Headroom ETW" };
        _thread.Start();
    }

    private void OnEvent(TraceEvent e)
    {
        var id = (int)e.ID;
        var provider = e.ProviderGuid;
        var isPresent = provider == DxgiProvider && (id == DxgiPresentStart || id == DxgiPresentMpoStart)
                        || provider == D3D9Provider && id == D3D9PresentStart;
        if (!isPresent) return;

        var pid = e.ProcessID;
        if (pid <= 0 || pid == _selfPid) return;

        // Event timestamp (not arrival time): ETW real-time buffers can deliver up to ~1 s late.
        var t = _monoAtSessionStart + e.TimeStampRelativeMSec;
        var proc = _procs.GetOrAdd(pid, p => new ProcessFrames(p, ResolveName(p)));
        var ft = proc.OnPresent(t);
        if (ft is { } frametime) FramePresented?.Invoke(pid, t, frametime);
    }

    private static string ResolveName(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch { return $"pid {pid}"; }
    }

    /// <summary>Processes that presented in the last 2 seconds, busiest first. Excludes the desktop compositor.</summary>
    public IReadOnlyList<PresentingProcess> GetActiveProcesses()
    {
        var now = Environment.TickCount64;
        foreach (var stale in _procs.Values.Where(p => now - p.LastSeenTick > 30_000).ToList())
            _procs.TryRemove(stale.Pid, out _);

        return _procs.Values
            .Where(p => now - p.LastSeenTick < 2_000)
            .Where(p => !p.Name.Equals("dwm", StringComparison.OrdinalIgnoreCase))
            .Select(p => new PresentingProcess(p.Pid, p.Name, p.RecentFps(1_000)))
            .OrderByDescending(p => p.Fps)
            .ToList();
    }

    /// <summary>Full path of a process's exe, or null if Windows won't say (e.g. protected anti-cheat processes).</summary>
    public static string? ExePath(int pid) => Native.Win32.ProcessImagePath(pid);

    /// <summary>The foreground app if it is presenting frames, otherwise the busiest presenter.</summary>
    public static PresentingProcess? PickAutoTarget(IReadOnlyList<PresentingProcess> active)
    {
        var fg = Native.Win32.ForegroundProcessId();
        return active.FirstOrDefault(p => p.Pid == fg) ?? active.FirstOrDefault();
    }

    /// <summary>Frametimes (ms) for a process covering roughly the last <paramref name="windowMs"/> of gameplay.</summary>
    public double[] GetFrametimes(int pid, double windowMs = 10_000)
        => _procs.TryGetValue(pid, out var p) ? p.Snapshot(windowMs) : [];

    /// <summary>Timestamped frames for a process covering roughly the last <paramref name="windowMs"/>.</summary>
    public FramePoint[] GetFramePoints(int pid, double windowMs = 30_000)
        => _procs.TryGetValue(pid, out var p) ? p.SnapshotPoints(windowMs) : [];

    public void Dispose()
    {
        var s = _session;
        _session = null;
        if (s == null) return;
        try { s.Source.StopProcessing(); } catch { }
        s.Dispose();
        _thread?.Join(TimeSpan.FromSeconds(2));
    }

    private sealed class ProcessFrames(int pid, string name)
    {
        private const int Capacity = 8192;
        private readonly double[] _ft = new double[Capacity];
        private readonly double[] _ts = new double[Capacity];
        private int _head;   // next write index
        private int _count;
        private double _lastTs = -1;

        public int Pid { get; } = pid;
        public string Name { get; } = name;
        public long LastSeenTick { get; private set; } = Environment.TickCount64;

        public double? OnPresent(double tsMs)
        {
            lock (_ft)
            {
                LastSeenTick = Environment.TickCount64;
                var prev = _lastTs;
                _lastTs = tsMs;
                if (prev < 0) return null;
                var d = tsMs - prev;
                if (d <= 0 || d > MaxFrametimeMs) return null;

                _ft[_head] = d;
                _ts[_head] = tsMs;
                _head = (_head + 1) % Capacity;
                if (_count < Capacity) _count++;
                return d;
            }
        }

        public double[] Snapshot(double windowMs)
        {
            lock (_ft)
            {
                var list = new List<double>();
                double sum = 0;
                for (int i = 0; i < _count && sum < windowMs; i++)
                {
                    var v = _ft[(_head - 1 - i + Capacity) % Capacity];
                    list.Add(v);
                    sum += v;
                }
                list.Reverse(); // oldest → newest
                return list.ToArray();
            }
        }

        public FramePoint[] SnapshotPoints(double windowMs)
        {
            lock (_ft)
            {
                var list = new List<FramePoint>();
                double sum = 0;
                for (int i = 0; i < _count && sum < windowMs; i++)
                {
                    var idx = (_head - 1 - i + Capacity) % Capacity;
                    list.Add(new FramePoint(_ts[idx], _ft[idx]));
                    sum += _ft[idx];
                }
                list.Reverse();
                return list.ToArray();
            }
        }

        public double RecentFps(double windowMs)
        {
            var s = Snapshot(windowMs);
            return s.Length == 0 ? 0 : 1000.0 * s.Length / s.Sum();
        }
    }
}
