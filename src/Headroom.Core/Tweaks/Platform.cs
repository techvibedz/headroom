using System.Runtime.InteropServices;
using Headroom.Core.Native;
using Microsoft.Win32;

namespace Headroom.Core.Tweaks;

// Tweaks talk to the OS only through these interfaces, so the engine is testable with in-memory fakes.

public enum RegHive { CurrentUser, LocalMachine }

public enum RegKind { Dword, String, Binary }

public sealed record RegValue(RegKind Kind, string Data)
{
    public static RegValue Dword(uint v) => new(RegKind.Dword, v.ToString(System.Globalization.CultureInfo.InvariantCulture));
    public static RegValue Str(string s) => new(RegKind.String, s);
    public static RegValue Bin(byte[] b) => new(RegKind.Binary, Convert.ToHexString(b));
    public byte[] AsBytes => Convert.FromHexString(Data);
    public uint AsDword => uint.Parse(Data, System.Globalization.CultureInfo.InvariantCulture);
}

public interface IRegistryStore
{
    RegValue? Get(RegHive hive, string key, string name);
    void Set(RegHive hive, string key, string name, RegValue value);
    void Delete(RegHive hive, string key, string name);
    IReadOnlyList<string> ValueNames(RegHive hive, string key);
}

public interface IPowerApi
{
    /// <summary>The power-mode overlay the user selected (Windows 11 "Power mode"). Null if unsupported.</summary>
    Guid? GetOverlay();
    void SetOverlay(Guid overlay);
}

public sealed record DisplayMode(int Width, int Height, int Hz);

public interface IDisplayApi
{
    IReadOnlyList<string> Devices();
    DisplayMode? Current(string device);
    int MaxHzAtCurrentResolution(string device);
    void SetRefreshRate(string device, int hz);
}

public sealed class Platform(
    IRegistryStore registry, IPowerApi power, IDisplayApi display,
    IPowerPlanApi? plans = null, INvidiaSettings? nvidia = null, IVendorPerformance? vendor = null, IInputApi? input = null)
{
    public IRegistryStore Registry { get; } = registry;
    public IPowerApi Power { get; } = power;
    public IDisplayApi Display { get; } = display;
    public IPowerPlanApi? Plans { get; } = plans;
    public INvidiaSettings? Nvidia { get; } = nvidia;
    public IVendorPerformance? Vendor { get; } = vendor;
    public IInputApi? Input { get; } = input;

    public static Platform Windows() => new(new WindowsRegistry(), new WindowsPower(), new WindowsDisplay(),
        new WindowsPowerPlans(), new WindowsNvidiaSettings(), AsusPerformance.TryCreate(), new WindowsInput());
}

// ---- Real implementations ---------------------------------------------------------------------

/// <summary>System Restore via WMI (root\default:SystemRestore). Needs admin; Windows may skip it if one was made in the last 24 h.</summary>
public sealed class WindowsRestorePoints : IRestorePoints
{
    public (bool Ok, string Message) TryCreate(string description)
    {
        try
        {
            using var cls = new System.Management.ManagementClass(new System.Management.ManagementPath(@"\\.\root\default:SystemRestore"));
            using var args = cls.GetMethodParameters("CreateRestorePoint");
            args["Description"] = description;
            args["RestorePointType"] = 12u; // MODIFY_SETTINGS
            args["EventType"] = 100u;       // BEGIN_SYSTEM_CHANGE
            using var result = cls.InvokeMethod("CreateRestorePoint", args, null);
            var rc = Convert.ToUInt32(result?["ReturnValue"] ?? 1u);
            return rc == 0
                ? (true, "Restore point created.")
                : (false, rc == 1058 ? "System Protection is turned off for drive C:." : $"Windows returned code {rc}.");
        }
        catch (Exception e)
        {
            return (false, e.Message);
        }
    }
}

public sealed class WindowsRegistry : IRegistryStore
{
    private static RegistryKey Root(RegHive h) => h == RegHive.CurrentUser ? Microsoft.Win32.Registry.CurrentUser : Microsoft.Win32.Registry.LocalMachine;

    public RegValue? Get(RegHive hive, string key, string name)
    {
        using var k = Root(hive).OpenSubKey(key);
        if (k == null) return null;
        var v = k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return v switch
        {
            int i => RegValue.Dword(unchecked((uint)i)),
            string s => RegValue.Str(s),
            byte[] b => RegValue.Bin(b),
            null => null,
            _ => throw new NotSupportedException($"Registry value {key}\\{name} has unsupported type {v.GetType().Name}."),
        };
    }

    public void Set(RegHive hive, string key, string name, RegValue value)
    {
        using var k = Root(hive).CreateSubKey(key, writable: true);
        switch (value.Kind)
        {
            case RegKind.Dword: k.SetValue(name, unchecked((int)value.AsDword), RegistryValueKind.DWord); break;
            case RegKind.Binary: k.SetValue(name, value.AsBytes, RegistryValueKind.Binary); break;
            default: k.SetValue(name, value.Data, RegistryValueKind.String); break;
        }
    }

    public void Delete(RegHive hive, string key, string name)
    {
        using var k = Root(hive).OpenSubKey(key, writable: true);
        k?.DeleteValue(name, throwOnMissingValue: false);
    }

    public IReadOnlyList<string> ValueNames(RegHive hive, string key)
    {
        using var k = Root(hive).OpenSubKey(key);
        return k?.GetValueNames() ?? [];
    }
}

public sealed class WindowsPower : IPowerApi
{
    [DllImport("powrprof.dll")] private static extern uint PowerGetActualOverlayScheme(out Guid overlay);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveOverlayScheme(Guid overlay);

    public Guid? GetOverlay()
    {
        try { return PowerGetActualOverlayScheme(out var g) == 0 ? g : null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    public void SetOverlay(Guid overlay)
    {
        var rc = PowerSetActiveOverlayScheme(overlay);
        if (rc != 0) throw new InvalidOperationException($"Windows refused the power mode change (error {rc}).");
    }
}

public sealed class WindowsDisplay : IDisplayApi
{
    private const uint CDS_UPDATEREGISTRY = 0x1;
    private const uint CDS_TEST = 0x2;
    private const uint DM_DISPLAYFREQUENCY = 0x400000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string deviceName, ref Win32.DEVMODE devMode, IntPtr hwnd, uint flags, IntPtr lParam);

    public IReadOnlyList<string> Devices()
    {
        var list = new List<string>();
        for (uint i = 0; ; i++)
        {
            var dd = new Win32.DISPLAY_DEVICE { cb = Marshal.SizeOf<Win32.DISPLAY_DEVICE>() };
            if (!Win32.EnumDisplayDevices(null, i, ref dd, 0)) break;
            if ((dd.StateFlags & Win32.DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0) list.Add(dd.DeviceName);
        }
        return list;
    }

    public DisplayMode? Current(string device)
    {
        var dm = Win32.NewDevMode();
        return Win32.EnumDisplaySettings(device, Win32.ENUM_CURRENT_SETTINGS, ref dm)
            ? new DisplayMode((int)dm.dmPelsWidth, (int)dm.dmPelsHeight, (int)dm.dmDisplayFrequency)
            : null;
    }

    public int MaxHzAtCurrentResolution(string device)
    {
        var cur = Current(device);
        if (cur == null) return 0;
        var max = cur.Hz;
        var dm = Win32.NewDevMode();
        for (var m = 0; Win32.EnumDisplaySettings(device, m, ref dm); m++)
        {
            if (dm.dmPelsWidth == cur.Width && dm.dmPelsHeight == cur.Height && dm.dmDisplayFrequency > max)
                max = (int)dm.dmDisplayFrequency;
            dm = Win32.NewDevMode();
        }
        return max;
    }

    public void SetRefreshRate(string device, int hz)
    {
        var dm = Win32.NewDevMode();
        if (!Win32.EnumDisplaySettings(device, Win32.ENUM_CURRENT_SETTINGS, ref dm))
            throw new InvalidOperationException($"Could not read the current mode of {device}.");
        dm.dmDisplayFrequency = (uint)hz;
        dm.dmFields = DM_DISPLAYFREQUENCY;

        // Ask the driver first; only commit a mode it accepts.
        var test = ChangeDisplaySettingsEx(device, ref dm, IntPtr.Zero, CDS_TEST, IntPtr.Zero);
        if (test != 0) throw new InvalidOperationException($"The display driver rejected {hz} Hz (code {test}).");
        var rc = ChangeDisplaySettingsEx(device, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
        if (rc != 0) throw new InvalidOperationException($"Changing {device} to {hz} Hz failed (code {rc}).");
    }
}
