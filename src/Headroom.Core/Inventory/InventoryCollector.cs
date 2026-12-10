using System.Management;
using Headroom.Core.Gpu;
using Headroom.Core.Native;
using Microsoft.Win32;

namespace Headroom.Core.Inventory;

/// <summary>
/// Read-only system inventory. Every probe is isolated: one failing probe is recorded in
/// <see cref="SystemInventory.ProbeErrors"/> and never takes down the rest.
/// </summary>
public static class InventoryCollector
{
    public static SystemInventory Collect()
    {
        var errors = new List<string>();

        T Probe<T>(string name, Func<T> f, T fallback)
        {
            try { return f(); }
            catch (Exception e) { errors.Add($"{name}: {e.Message}"); return fallback; }
        }

        var cpu = Probe("CPU", ReadCpu, new CpuInfo("Unknown", 0, 0, 0));
        var memory = Probe("Memory", ReadMemory, new MemoryInfo(0, []));
        var gpus = Probe("GPU", ReadGpus, []);
        var disks = Probe("Storage", ReadDisks, []);
        var displays = Probe("Displays", ReadDisplays, []);
        var os = Probe("OS", ReadOs, new OsInfo("Windows", "", "", "", false));
        var power = Probe("Power", ReadPower, new PowerInfo(null, null, "Unknown", null));
        var gaming = Probe("Gaming settings", ReadGaming, new GamingSettings(null, true, null, null, null));

        return new SystemInventory(cpu, memory, gpus, disks, displays, os, power, gaming, errors);
    }

    // ---- WMI helpers --------------------------------------------------------

    private static List<ManagementBaseObject> Query(string wql, string scope = @"root\cimv2")
    {
        using var searcher = new ManagementObjectSearcher(scope, wql);
        return searcher.Get().Cast<ManagementBaseObject>().ToList();
    }

    private static object? P(ManagementBaseObject o, string prop)
    {
        try { return o[prop]; } catch (ManagementException) { return null; }
    }

    private static string S(ManagementBaseObject o, string prop) => P(o, prop)?.ToString()?.Trim() ?? "";

    private static ulong U(ManagementBaseObject o, string prop)
    {
        var v = P(o, prop);
        if (v == null) return 0;
        try { return Convert.ToUInt64(v); } catch { return 0; }
    }

    // ---- Probes -------------------------------------------------------------

    private static CpuInfo ReadCpu()
    {
        var rows = Query("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor");
        var r = rows.First();
        return new CpuInfo(
            S(r, "Name"),
            rows.Sum(x => (int)U(x, "NumberOfCores")),
            rows.Sum(x => (int)U(x, "NumberOfLogicalProcessors")),
            (int)U(r, "MaxClockSpeed"));
    }

    private static MemoryInfo ReadMemory()
    {
        var modules = Query("SELECT * FROM Win32_PhysicalMemory")
            .Select(m => new MemoryModule(
                Slot: FirstNonEmpty(S(m, "DeviceLocator"), S(m, "BankLabel"), "?"),
                CapacityBytes: U(m, "Capacity"),
                RatedMts: (int)U(m, "Speed"),
                ConfiguredMts: (int)U(m, "ConfiguredClockSpeed"),
                Type: MemoryTypeName((int)U(m, "SMBIOSMemoryType"))))
            .ToList();

        var total = Win32.GetMemory()?.total ?? (ulong)modules.Sum(m => (decimal)m.CapacityBytes);
        return new MemoryInfo(total, modules);
    }

    private static string MemoryTypeName(int smbios) => smbios switch
    {
        24 => "DDR3",
        26 => "DDR4",
        29 => "LPDDR3",
        30 => "LPDDR4",
        34 => "DDR5",
        35 => "LPDDR5",
        _ => smbios == 0 ? "Unknown" : $"Type {smbios}",
    };

    private static List<GpuInfo> ReadGpus()
    {
        var list = new List<GpuInfo>();
        using var nv = NvidiaGpu.TryOpen();

        foreach (var g in Query("SELECT Name, DriverVersion, AdapterCompatibility, PNPDeviceID FROM Win32_VideoController"))
        {
            var name = S(g, "Name");
            var pnp = S(g, "PNPDeviceID");
            var vendor = pnp.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase) ? "NVIDIA"
                       : pnp.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase) ? "AMD"
                       : pnp.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase) ? "Intel"
                       : S(g, "AdapterCompatibility");

            // Heuristic: Intel graphics and AMD "Radeon(TM) Graphics" / "Vega" iGPUs are integrated.
            var integrated = vendor == "Intel" && !name.Contains("Arc A", StringComparison.OrdinalIgnoreCase)
                             || vendor == "AMD" && (name.Contains("Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase)
                                                    || name.Contains("Vega", StringComparison.OrdinalIgnoreCase)
                                                    || name.Equals("AMD Radeon Graphics", StringComparison.OrdinalIgnoreCase));

            if (vendor == "NVIDIA" && nv != null)
            {
                list.Add(new GpuInfo(nv.Name.Length > 0 ? nv.Name : name, vendor, nv.DriverVersion, false,
                    nv.VramTotalBytes, nv.Bar1TotalBytes, nv.PcieMaxGen, nv.PcieMaxWidth, nv.MaxCoreMhz));
            }
            else
            {
                list.Add(new GpuInfo(name, vendor, S(g, "DriverVersion"), integrated));
            }
        }
        return list;
    }

    private static List<DiskInfo> ReadDisks()
    {
        return Query("SELECT FriendlyName, MediaType, BusType, Size FROM MSFT_PhysicalDisk", @"root\Microsoft\Windows\Storage")
            .Select(d => new DiskInfo(
                S(d, "FriendlyName"),
                U(d, "MediaType") switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => "Unknown" },
                U(d, "BusType") switch { 17 => "NVMe", 11 => "SATA", 7 => "USB", 8 => "RAID", 10 => "SAS", _ => $"Bus {U(d, "BusType")}" },
                U(d, "Size")))
            .ToList();
    }

    private static List<DisplayInfo> ReadDisplays()
    {
        var list = new List<DisplayInfo>();
        for (uint i = 0; ; i++)
        {
            var dd = new Win32.DISPLAY_DEVICE();
            dd.cb = System.Runtime.InteropServices.Marshal.SizeOf<Win32.DISPLAY_DEVICE>();
            if (!Win32.EnumDisplayDevices(null, i, ref dd, 0)) break;
            if ((dd.StateFlags & Win32.DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) == 0) continue;

            var cur = Win32.NewDevMode();
            if (!Win32.EnumDisplaySettings(dd.DeviceName, Win32.ENUM_CURRENT_SETTINGS, ref cur)) continue;

            uint maxHz = cur.dmDisplayFrequency;
            var mode = Win32.NewDevMode();
            for (int m = 0; Win32.EnumDisplaySettings(dd.DeviceName, m, ref mode); m++)
            {
                if (mode.dmPelsWidth == cur.dmPelsWidth && mode.dmPelsHeight == cur.dmPelsHeight
                    && mode.dmDisplayFrequency > maxHz)
                    maxHz = mode.dmDisplayFrequency;
                mode = Win32.NewDevMode();
            }

            list.Add(new DisplayInfo(dd.DeviceName, dd.DeviceString,
                (dd.StateFlags & Win32.DISPLAY_DEVICE_PRIMARY_DEVICE) != 0,
                (int)cur.dmPelsWidth, (int)cur.dmPelsHeight, (int)cur.dmDisplayFrequency, (int)maxHz));
        }
        return list;
    }

    private static OsInfo ReadOs()
    {
        var os = Query("SELECT Caption, BuildNumber FROM Win32_OperatingSystem").First();
        var bios = Query("SELECT Manufacturer, SMBIOSBIOSVersion FROM Win32_BIOS").FirstOrDefault();

        // Chassis 8,9,10,14,30,31,32 = portable / laptop / notebook / sub-notebook / tablet / convertible / detachable
        int[] portable = [8, 9, 10, 14, 30, 31, 32];
        var chassisLaptop = Query("SELECT ChassisTypes FROM Win32_SystemEnclosure")
            .SelectMany(e => P(e, "ChassisTypes") as ushort[] ?? [])
            .Any(t => portable.Contains(t));
        var hasBattery = Query("SELECT Name FROM Win32_Battery").Count > 0;
        var cs = Query("SELECT Manufacturer, Model FROM Win32_ComputerSystem").FirstOrDefault();

        return new OsInfo(S(os, "Caption"), S(os, "BuildNumber"),
            bios is null ? "" : S(bios, "Manufacturer"), bios is null ? "" : S(bios, "SMBIOSBIOSVersion"),
            chassisLaptop || hasBattery,
            cs is null ? "" : S(cs, "Manufacturer"), cs is null ? "" : S(cs, "Model"));
    }

    private static PowerInfo ReadPower()
    {
        string plan = "Unknown";
        try
        {
            var active = Query("SELECT ElementName FROM Win32_PowerPlan WHERE IsActive = TRUE", @"root\cimv2\power").FirstOrDefault();
            if (active != null) plan = S(active, "ElementName");
        }
        catch { /* namespace unavailable on some SKUs */ }

        string? mode = null;
        try
        {
            if (Win32.PowerGetEffectiveOverlayScheme(out var g) == 0)
            {
                mode = g.ToString().ToLowerInvariant() switch
                {
                    "961cc777-2547-4f9d-8174-7d86181b8a7a" => "Best power efficiency",
                    "3af9b8d9-7c97-431d-ad78-34a8bfea439f" => "Better battery",
                    "00000000-0000-0000-0000-000000000000" => "Balanced",
                    "ded574b5-45a0-4f42-8737-46345c09c238" => "Best performance",
                    _ => "Custom",
                };
            }
        }
        catch (EntryPointNotFoundException) { }

        return new PowerInfo(Win32.IsOnAcPower(), Win32.BatteryPercent(), plan, mode);
    }

    private static GamingSettings ReadGaming()
    {
        bool? hags = null;
        using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers"))
        {
            if (k?.GetValue("HwSchMode") is int v) hags = v == 2;
        }

        bool gameMode = true; // Windows default is on when the value is absent
        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\GameBar"))
        {
            if (k?.GetValue("AutoGameModeEnabled") is int v) gameMode = v != 0;
        }

        bool? bgRecording = null;
        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR"))
        {
            if (k?.GetValue("HistoricalCaptureEnabled") is int v) bgRecording = v != 0;
        }

        bool? vbs = null, hvci = null;
        try
        {
            var dg = Query("SELECT VirtualizationBasedSecurityStatus, SecurityServicesRunning FROM Win32_DeviceGuard",
                @"root\Microsoft\Windows\DeviceGuard").FirstOrDefault();
            if (dg != null)
            {
                vbs = U(dg, "VirtualizationBasedSecurityStatus") == 2;
                hvci = (P(dg, "SecurityServicesRunning") as uint[])?.Contains(2u) ?? false;
            }
        }
        catch { }

        return new GamingSettings(hags, gameMode, bgRecording, vbs, hvci);
    }

    private static string FirstNonEmpty(params string[] values) => values.First(v => !string.IsNullOrWhiteSpace(v));
}
