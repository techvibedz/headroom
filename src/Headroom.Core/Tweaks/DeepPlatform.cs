using System.Runtime.InteropServices;
using Headroom.Core.Native;

namespace Headroom.Core.Tweaks;

// ---- Interfaces -------------------------------------------------------------------------------

/// <summary>Windows power plans (schemes) and their per-setting AC values.</summary>
public interface IPowerPlanApi
{
    Guid? Active();
    void SetActive(Guid scheme);
    bool Exists(Guid scheme);
    /// <summary>Copies <paramref name="source"/> into a new plan with the fixed id <paramref name="newId"/>.</summary>
    void Duplicate(Guid source, Guid newId, string name);
    void Delete(Guid scheme);
    uint? ReadAc(Guid scheme, Guid subgroup, Guid setting);
    void WriteAc(Guid scheme, Guid subgroup, Guid setting, uint value);
}

/// <summary>NVIDIA driver global 3D settings (what "Manage 3D settings → Global" edits).</summary>
public interface INvidiaSettings
{
    bool Available(out string? reason);
    /// <summary>Current value on the global profile, or null when the driver default applies.</summary>
    uint? Get(uint settingId);
    void Set(uint settingId, uint value);
    void Reset(uint settingId);
}

/// <summary>A laptop maker's firmware performance mode (fan curve + power limits).</summary>
public interface IVendorPerformance
{
    string Vendor { get; }
    /// <summary>Modes in display order, e.g. (0,"Standard"), (1,"Performance"), (2,"Silent").</summary>
    IReadOnlyList<(int Value, string Name)> Modes { get; }
    int PerformanceValue { get; }
    int? Get();
    void Set(int mode);
}

/// <summary>Mouse acceleration ("Enhance pointer precision"): thresholds + speed.</summary>
public interface IInputApi
{
    (int T1, int T2, int Accel) GetMouse();
    void SetMouse(int t1, int t2, int accel);
}

// ---- Windows implementations --------------------------------------------------------------------

public sealed class WindowsPowerPlans : IPowerPlanApi
{
    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr guid);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
    [DllImport("powrprof.dll")] private static extern uint PowerDuplicateScheme(IntPtr root, ref Guid source, ref IntPtr dest);
    [DllImport("powrprof.dll")] private static extern uint PowerDeleteScheme(IntPtr root, ref Guid scheme);
    [DllImport("powrprof.dll")] private static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme, ref Guid sub, ref Guid setting, uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerReadFriendlyName(IntPtr root, ref Guid scheme, IntPtr sub, IntPtr setting, IntPtr buffer, ref uint size);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteFriendlyName(IntPtr root, ref Guid scheme, IntPtr sub, IntPtr setting, byte[] buffer, uint size);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr p);

    private static void Check(uint rc, string what)
    {
        if (rc != 0) throw new InvalidOperationException($"Windows refused to {what} (error {rc}).");
    }

    public Guid? Active()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var p) != 0) return null;
        try { return Marshal.PtrToStructure<Guid>(p); }
        finally { LocalFree(p); }
    }

    public void SetActive(Guid scheme) => Check(PowerSetActiveScheme(IntPtr.Zero, ref scheme), "switch power plan");

    public bool Exists(Guid scheme)
    {
        uint size = 0;
        return PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size) == 0 && size > 0;
    }

    public void Duplicate(Guid source, Guid newId, string name)
    {
        var mem = Marshal.AllocHGlobal(16);
        try
        {
            Marshal.StructureToPtr(newId, mem, false);
            var dest = mem;
            Check(PowerDuplicateScheme(IntPtr.Zero, ref source, ref dest), "create the power plan");
            var bytes = System.Text.Encoding.Unicode.GetBytes(name + "\0");
            Check(PowerWriteFriendlyName(IntPtr.Zero, ref newId, IntPtr.Zero, IntPtr.Zero, bytes, (uint)bytes.Length), "name the power plan");
        }
        finally { Marshal.FreeHGlobal(mem); }
    }

    public void Delete(Guid scheme) => Check(PowerDeleteScheme(IntPtr.Zero, ref scheme), "delete the power plan");

    public uint? ReadAc(Guid scheme, Guid sub, Guid setting)
        => PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out var v) == 0 ? v : null;

    public void WriteAc(Guid scheme, Guid sub, Guid setting, uint value)
        => Check(PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, value), "change a power plan setting");
}

/// <summary>Opens a short NVAPI session per call, so nothing is held open between changes.</summary>
public sealed class WindowsNvidiaSettings : INvidiaSettings
{
    public bool Available(out string? reason)
    {
        using var s = NvApiDrs.TryOpen(out reason);
        return s != null;
    }

    private static NvApiDrs Open() => NvApiDrs.TryOpen(out var why) ?? throw new InvalidOperationException(why ?? "NVIDIA driver not available.");

    public uint? Get(uint id)
    {
        using var s = Open();
        var (cur, _, set) = s.Get(id);
        return set ? cur : null;
    }

    public void Set(uint id, uint value)
    {
        using var s = Open();
        s.Set(id, value);
    }

    public void Reset(uint id)
    {
        using var s = Open();
        s.Reset(id);
    }
}

/// <summary>
/// ASUS laptops: the firmware "fan profile" (throttle thermal policy, ATK device 0x00120075) through the
/// AsusAtkWmi_WMNB WMI interface that MyASUS / Armoury Crate use. Needs administrator rights.
/// </summary>
public sealed class AsusPerformance : IVendorPerformance
{
    private const uint ThrottlePolicy = 0x00120075;
    private const uint Unsupported = 0xFFFFFFFE;

    private readonly System.Management.ManagementObject _wmi;

    private AsusPerformance(System.Management.ManagementObject wmi) => _wmi = wmi;

    public string Vendor => "ASUS";
    public IReadOnlyList<(int Value, string Name)> Modes { get; } = [(2, "Silent"), (0, "Standard"), (1, "Performance")];
    public int PerformanceValue => 1;

    /// <summary>Null when this isn't an ASUS laptop with the interface, or Headroom isn't elevated.</summary>
    public static AsusPerformance? TryCreate()
    {
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(@"root\WMI", "SELECT * FROM AsusAtkWmi_WMNB");
            var obj = searcher.Get().Cast<System.Management.ManagementObject>().FirstOrDefault();
            if (obj == null) return null;
            var a = new AsusPerformance(obj);
            return a.Get() is null ? null : a;
        }
        catch { return null; }
    }

    private uint Dsts(uint device)
    {
        using var inP = _wmi.GetMethodParameters("DSTS");
        inP["Device_ID"] = device;
        using var outP = _wmi.InvokeMethod("DSTS", inP, null);
        return Convert.ToUInt32(outP?["device_status"] ?? Unsupported);
    }

    public int? Get()
    {
        var s = Dsts(ThrottlePolicy);
        if (s == Unsupported || s == 0xFFFFFFFF) return null;
        var v = (int)(s & 0xFF);
        return v is 0 or 1 or 2 ? v : null;
    }

    public void Set(int mode)
    {
        using var inP = _wmi.GetMethodParameters("DEVS");
        inP["Device_ID"] = ThrottlePolicy;
        inP["Control_status"] = (uint)mode;
        using var outP = _wmi.InvokeMethod("DEVS", inP, null);
        var r = Convert.ToUInt32(outP?["result"] ?? 0u);
        if (r != 1) throw new InvalidOperationException($"The ASUS firmware rejected the mode change (result {r}).");
    }
}

public sealed class WindowsInput : IInputApi
{
    private const uint SPI_GETMOUSE = 0x0003, SPI_SETMOUSE = 0x0004, SPIF_UPDATEINIFILE = 0x1, SPIF_SENDCHANGE = 0x2;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, int[] values, uint winIni);

    public (int T1, int T2, int Accel) GetMouse()
    {
        var v = new int[3];
        if (!SystemParametersInfo(SPI_GETMOUSE, 0, v, 0)) throw new InvalidOperationException("Couldn't read mouse settings.");
        return (v[0], v[1], v[2]);
    }

    public void SetMouse(int t1, int t2, int accel)
    {
        if (!SystemParametersInfo(SPI_SETMOUSE, 0, [t1, t2, accel], SPIF_UPDATEINIFILE | SPIF_SENDCHANGE))
            throw new InvalidOperationException("Windows refused the mouse setting.");
    }
}
