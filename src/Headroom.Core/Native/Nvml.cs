using System.Runtime.InteropServices;
using System.Text;

namespace Headroom.Core.Native;

/// <summary>
/// Minimal read-only P/Invoke surface over NVIDIA's NVML (nvml.dll ships with the driver).
/// Nothing here writes clocks, power limits or any other device state.
/// </summary>
internal static class NvmlApi
{
    private const string Dll = "nvml.dll";
    public const int Success = 0;

    public const int ClockGraphics = 0;
    public const int ClockMem = 2;
    public const int TempGpu = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct Utilization { public uint Gpu; public uint Memory; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Memory { public ulong Total; public ulong Free; public ulong Used; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Bar1Memory { public ulong Total; public ulong Free; public ulong Used; }

    [DllImport(Dll, EntryPoint = "nvmlInit_v2")] public static extern int Init();
    [DllImport(Dll, EntryPoint = "nvmlShutdown")] public static extern int Shutdown();
    [DllImport(Dll, EntryPoint = "nvmlSystemGetDriverVersion")] public static extern int SystemGetDriverVersion(byte[] version, uint length);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetCount_v2")] public static extern int DeviceGetCount(out uint count);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] public static extern int DeviceGetHandleByIndex(uint index, out IntPtr device);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetName")] public static extern int DeviceGetName(IntPtr device, byte[] name, uint length);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetUtilizationRates")] public static extern int DeviceGetUtilizationRates(IntPtr device, out Utilization util);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetTemperature")] public static extern int DeviceGetTemperature(IntPtr device, int sensor, out uint temp);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetPowerUsage")] public static extern int DeviceGetPowerUsage(IntPtr device, out uint milliwatts);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetEnforcedPowerLimit")] public static extern int DeviceGetEnforcedPowerLimit(IntPtr device, out uint milliwatts);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetClockInfo")] public static extern int DeviceGetClockInfo(IntPtr device, int type, out uint mhz);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetMaxClockInfo")] public static extern int DeviceGetMaxClockInfo(IntPtr device, int type, out uint mhz);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetMemoryInfo")] public static extern int DeviceGetMemoryInfo(IntPtr device, out Memory mem);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetBAR1MemoryInfo")] public static extern int DeviceGetBar1MemoryInfo(IntPtr device, out Bar1Memory mem);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetMaxPcieLinkGeneration")] public static extern int DeviceGetMaxPcieLinkGeneration(IntPtr device, out uint gen);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetMaxPcieLinkWidth")] public static extern int DeviceGetMaxPcieLinkWidth(IntPtr device, out uint width);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetCurrentClocksEventReasons")] public static extern int DeviceGetCurrentClocksEventReasons(IntPtr device, out ulong reasons);
    [DllImport(Dll, EntryPoint = "nvmlDeviceGetCurrentClocksThrottleReasons")] public static extern int DeviceGetCurrentClocksThrottleReasons(IntPtr device, out ulong reasons);

    public static string ReadString(Func<byte[], uint, int> call, int size = 96)
    {
        var buf = new byte[size];
        if (call(buf, (uint)size) != Success) return "";
        var len = Array.IndexOf(buf, (byte)0);
        return Encoding.ASCII.GetString(buf, 0, len < 0 ? size : len);
    }

    /// <summary>Make sure nvml.dll is resolvable (System32 on modern drivers, NVSMI on old ones).</summary>
    public static bool TryLoad()
    {
        if (NativeLibrary.TryLoad(Dll, out _)) return true;
        var nvsmi = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "NVIDIA Corporation", "NVSMI", Dll);
        return File.Exists(nvsmi) && NativeLibrary.TryLoad(nvsmi, out _);
    }
}
