using Headroom.Core.Frames;
using Headroom.Core.Inventory;
using Headroom.Core.Telemetry;

namespace Headroom.Core.Analysis;

/// <summary>One sensor reading, flattened for analysis. NaN = not available. TMs shares a clock with <see cref="FramePoint.TMs"/>.</summary>
public sealed record SamplePoint(
    double TMs,
    double CpuPct,
    double BusiestThreadPct,
    double RamUsedGb,
    double RamTotalGb,
    double GpuPct,
    double GpuTempC,
    double GpuPowerW,
    double GpuPowerLimitW,
    double GpuCoreMhz,
    double VramUsedGb,
    double VramTotalGb,
    ulong GpuLimitBits,
    double DiskBusyPct,
    bool? OnAc)
{
    public double VramFraction => VramUsedGb / VramTotalGb;
    public double RamFraction => RamUsedGb / RamTotalGb;

    public static SamplePoint From(SensorSample s) => new(
        s.MonoMs, s.CpuTotalPct, s.CpuMaxCorePct, s.RamUsedGb, s.RamTotalGb,
        s.Gpu?.UtilPct ?? double.NaN, s.Gpu?.TempC ?? double.NaN, s.Gpu?.PowerW ?? double.NaN,
        s.Gpu?.PowerLimitW ?? double.NaN, s.Gpu?.CoreMhz ?? double.NaN,
        s.Gpu?.VramUsedGb ?? double.NaN, s.Gpu?.VramTotalGb ?? double.NaN,
        s.Gpu?.LimitReasons ?? 0, s.DiskBusyPct, s.OnAcPower);
}

/// <summary>Hardware facts that change what a bottleneck means (e.g. power limits are normal on laptops).</summary>
public sealed record SystemContext(bool IsLaptop, bool SingleChannelRam, int? DisplayHz)
{
    public static SystemContext From(SystemInventory inv) => new(
        inv.Os.IsLaptop,
        inv.Memory.Modules.Count == 1,
        inv.Displays.FirstOrDefault(d => d.Primary)?.CurrentHz ?? inv.Displays.FirstOrDefault()?.CurrentHz);
}

public sealed record AnalysisInput(
    string ProcessName,
    IReadOnlyList<FramePoint> Frames,
    IReadOnlyList<SamplePoint> Samples,
    SystemContext? Context);

public enum BottleneckKind
{
    Battery,
    FrameCap,
    Gpu,
    GpuPowerLimit,
    GpuThermal,
    Vram,
    CpuSingleThread,
    CpuAllCores,
    SystemRam,
    Disk,
    Undetermined,
}

public sealed record Verdict(
    BottleneckKind Kind,
    double Confidence,
    string Title,
    IReadOnlyList<string> Evidence,
    IReadOnlyList<string> Actions)
{
    public string ConfidenceLabel => Confidence >= 0.75 ? "High confidence" : Confidence >= 0.5 ? "Medium confidence" : "Low confidence";
}

/// <summary>How many stutters lined up (±750 ms) with each kind of pressure. One stutter can count toward several.</summary>
public sealed record StutterBreakdown(int Total, int NearDiskActivity, int NearVramFull, int NearCpuSaturation, int Unexplained);

public sealed record Diagnosis(
    string ProcessName,
    FrameStatsResult? Frames,
    int SampleCount,
    double DurationSeconds,
    IReadOnlyList<Verdict> Verdicts,
    StutterBreakdown? Stutters,
    IReadOnlyList<string> Notes)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Verdict? Primary => Verdicts.FirstOrDefault();
}
