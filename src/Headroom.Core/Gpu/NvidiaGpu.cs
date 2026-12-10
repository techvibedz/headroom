using Headroom.Core.Native;
using Headroom.Core.Telemetry;

namespace Headroom.Core.Gpu;

/// <summary>Read-only handle to the first NVIDIA GPU via NVML. Null from <see cref="TryOpen"/> when unavailable.</summary>
public sealed class NvidiaGpu : IDisposable
{
    private readonly IntPtr _device;
    private bool _disposed;
    private int _reasonApi; // 0 = untested, 1 = EventReasons, 2 = ThrottleReasons, -1 = none

    public string Name { get; }
    public string DriverVersion { get; }
    public ulong VramTotalBytes { get; }
    public ulong? Bar1TotalBytes { get; }
    public int? PcieMaxGen { get; }
    public int? PcieMaxWidth { get; }
    public int? MaxCoreMhz { get; }

    private NvidiaGpu(IntPtr device)
    {
        _device = device;
        Name = NvmlApi.ReadString((b, l) => NvmlApi.DeviceGetName(device, b, l));
        DriverVersion = NvmlApi.ReadString(NvmlApi.SystemGetDriverVersion, 80);
        VramTotalBytes = NvmlApi.DeviceGetMemoryInfo(device, out var mem) == NvmlApi.Success ? mem.Total : 0;
        Bar1TotalBytes = NvmlApi.DeviceGetBar1MemoryInfo(device, out var bar) == NvmlApi.Success ? bar.Total : null;
        PcieMaxGen = NvmlApi.DeviceGetMaxPcieLinkGeneration(device, out var g) == NvmlApi.Success ? (int)g : null;
        PcieMaxWidth = NvmlApi.DeviceGetMaxPcieLinkWidth(device, out var w) == NvmlApi.Success ? (int)w : null;
        MaxCoreMhz = NvmlApi.DeviceGetMaxClockInfo(device, NvmlApi.ClockGraphics, out var c) == NvmlApi.Success ? (int)c : null;
    }

    public static NvidiaGpu? TryOpen()
    {
        try
        {
            if (!NvmlApi.TryLoad()) return null;
            if (NvmlApi.Init() != NvmlApi.Success) return null;
            if (NvmlApi.DeviceGetCount(out var n) != NvmlApi.Success || n == 0
                || NvmlApi.DeviceGetHandleByIndex(0, out var dev) != NvmlApi.Success)
            {
                NvmlApi.Shutdown();
                return null;
            }
            return new NvidiaGpu(dev);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    public GpuSample Sample()
    {
        double util = double.NaN, memUtil = double.NaN, temp = double.NaN, power = double.NaN,
               limit = double.NaN, core = double.NaN, memClk = double.NaN, used = double.NaN;

        if (NvmlApi.DeviceGetUtilizationRates(_device, out var u) == NvmlApi.Success) { util = u.Gpu; memUtil = u.Memory; }
        if (NvmlApi.DeviceGetTemperature(_device, NvmlApi.TempGpu, out var t) == NvmlApi.Success) temp = t;
        if (NvmlApi.DeviceGetPowerUsage(_device, out var p) == NvmlApi.Success) power = p / 1000.0;
        if (NvmlApi.DeviceGetEnforcedPowerLimit(_device, out var pl) == NvmlApi.Success) limit = pl / 1000.0;
        if (NvmlApi.DeviceGetClockInfo(_device, NvmlApi.ClockGraphics, out var cc) == NvmlApi.Success) core = cc;
        if (NvmlApi.DeviceGetClockInfo(_device, NvmlApi.ClockMem, out var mc) == NvmlApi.Success) memClk = mc;
        if (NvmlApi.DeviceGetMemoryInfo(_device, out var m) == NvmlApi.Success) used = m.Used / 1073741824.0;

        return new GpuSample(util, memUtil, temp, power, limit, core, memClk, used,
            VramTotalBytes / 1073741824.0, ReadLimitReasons());
    }

    private ulong ReadLimitReasons()
    {
        // Newer drivers export "ClocksEventReasons"; older ones only the deprecated "ClocksThrottleReasons".
        if (_reasonApi == 0)
        {
            try { _ = NvmlApi.DeviceGetCurrentClocksEventReasons(_device, out _); _reasonApi = 1; }
            catch (EntryPointNotFoundException)
            {
                try { _ = NvmlApi.DeviceGetCurrentClocksThrottleReasons(_device, out _); _reasonApi = 2; }
                catch (EntryPointNotFoundException) { _reasonApi = -1; }
            }
        }

        ulong r = 0;
        var rc = _reasonApi switch
        {
            1 => NvmlApi.DeviceGetCurrentClocksEventReasons(_device, out r),
            2 => NvmlApi.DeviceGetCurrentClocksThrottleReasons(_device, out r),
            _ => -1,
        };
        return rc == NvmlApi.Success ? r : 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { NvmlApi.Shutdown(); } catch { /* driver gone */ }
    }
}

public static class GpuLimitReasons
{
    public const ulong Idle = 0x1;
    public const ulong AppClocks = 0x2;
    public const ulong SwPowerCap = 0x4;
    public const ulong HwSlowdown = 0x8;
    public const ulong SyncBoost = 0x10;
    public const ulong SwThermal = 0x20;
    public const ulong HwThermal = 0x40;
    public const ulong HwPowerBrake = 0x80;
    public const ulong DisplayClock = 0x100;

    /// <summary>Human-readable list of what is currently capping GPU clocks.</summary>
    public static IReadOnlyList<string> Decode(ulong r)
    {
        var list = new List<string>();
        if ((r & SwPowerCap) != 0) list.Add("Power limit");
        if ((r & (SwThermal | HwThermal)) != 0) list.Add("Thermal");
        if ((r & HwPowerBrake) != 0) list.Add("Power brake (PSU/adapter)");
        if ((r & HwSlowdown) != 0 && (r & (HwThermal | HwPowerBrake)) == 0) list.Add("Hardware slowdown");
        if ((r & AppClocks) != 0) list.Add("Application clock setting");
        if ((r & DisplayClock) != 0) list.Add("Display clock");
        if ((r & SyncBoost) != 0) list.Add("Sync boost");
        if (list.Count == 0 && (r & Idle) != 0) list.Add("Idle");
        return list;
    }
}
