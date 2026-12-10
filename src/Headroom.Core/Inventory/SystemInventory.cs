namespace Headroom.Core.Inventory;

public sealed record CpuInfo(string Name, int Cores, int Threads, int MaxClockMhz);

public sealed record MemoryModule(string Slot, ulong CapacityBytes, int RatedMts, int ConfiguredMts, string Type);

public sealed record MemoryInfo(ulong TotalBytes, IReadOnlyList<MemoryModule> Modules);

public sealed record GpuInfo(
    string Name,
    string Vendor,
    string DriverVersion,
    bool IsIntegrated,
    ulong? VramBytes = null,
    ulong? Bar1Bytes = null,
    int? PcieMaxGen = null,
    int? PcieMaxWidth = null,
    int? MaxCoreMhz = null);

public sealed record DiskInfo(string Name, string Media, string Bus, ulong SizeBytes);

public sealed record DisplayInfo(string Device, string Adapter, bool Primary, int Width, int Height, int CurrentHz, int MaxHzAtResolution);

public sealed record OsInfo(string Caption, string Build, string BiosVendor, string BiosVersion, bool IsLaptop,
    string Manufacturer = "", string Model = "");

public sealed record PowerInfo(bool? OnAc, int? BatteryPercent, string PlanName, string? PowerMode);

public sealed record GamingSettings(
    bool? HardwareGpuScheduling,
    bool GameModeOn,
    bool? BackgroundRecording,
    bool? VbsRunning,
    bool? MemoryIntegrityRunning);

public enum Severity { Info, Suggestion, Warning }

public sealed record Finding(Severity Severity, string Title, string Detail);

public sealed record SystemInventory(
    CpuInfo Cpu,
    MemoryInfo Memory,
    IReadOnlyList<GpuInfo> Gpus,
    IReadOnlyList<DiskInfo> Disks,
    IReadOnlyList<DisplayInfo> Displays,
    OsInfo Os,
    PowerInfo Power,
    GamingSettings Gaming,
    IReadOnlyList<string> ProbeErrors);
