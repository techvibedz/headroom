namespace Headroom.Core.Telemetry;

/// <summary>One point-in-time snapshot of the machine. NaN means "not available".</summary>
public sealed record SensorSample(
    DateTime TimestampUtc,
    double CpuTotalPct,
    double CpuMaxCorePct,
    double[] CpuCorePct,
    double CpuEffectiveMhz,
    double RamUsedGb,
    double RamTotalGb,
    GpuSample? Gpu,
    double DiskBusyPct,
    double DiskQueue,
    bool? OnAcPower,
    double MonoMs);

public sealed record GpuSample(
    double UtilPct,
    double MemControllerPct,
    double TempC,
    double PowerW,
    double PowerLimitW,
    double CoreMhz,
    double MemMhz,
    double VramUsedGb,
    double VramTotalGb,
    ulong LimitReasons);
