using System.Runtime.InteropServices;

namespace Headroom.Core.Native;

/// <summary>
/// Minimal NVAPI driver-settings (DRS) access: the same store the NVIDIA Control Panel's
/// "Manage 3D settings" edits. Only DWORD settings on the global (base) profile.
/// NVAPI exposes everything through nvapi_QueryInterface(function id).
/// </summary>
public sealed class NvApiDrs : IDisposable
{
    private const int NVAPI_OK = 0;
    public const int NVAPI_SETTING_NOT_FOUND = -160;

    // Function ids from the public NVAPI SDK (nvapi_interface.h).
    private const uint ID_Initialize = 0x0150E828;
    private const uint ID_DRS_CreateSession = 0x0694D52E;
    private const uint ID_DRS_DestroySession = 0xDAD9CFF8;
    private const uint ID_DRS_LoadSettings = 0x375DBD6B;
    private const uint ID_DRS_SaveSettings = 0xFCBC7E14;
    private const uint ID_DRS_GetBaseProfile = 0xDA8466A0;
    private const uint ID_DRS_GetSetting = 0x73BF8338;
    private const uint ID_DRS_SetSetting = 0x577DD202;
    private const uint ID_DRS_DeleteProfileSetting = 0xE4A26362;

    // NVDRS_SETTING (v1): version, wchar name[2048], id, type, location, isCurrentPredefined, isPredefinedValid,
    // predefined value union (4100 bytes), current value union (4100 bytes).
    private const int SettingSize = 4 + 4096 + 4 * 5 + 4100 + 4100;          // 12320
    private const uint SettingVersion = SettingSize | (1u << 16);
    private const int OffId = 4100, OffType = 4104, OffLocation = 4108, OffIsPredef = 4112, OffPredefValid = 4116,
                      OffPredefValue = 4120, OffCurrentValue = 8220;
    private const uint NVDRS_DWORD_TYPE = 0;

    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int InitializeFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SessionFn(out IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SessionOnlyFn(IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetBaseProfileFn(IntPtr session, out IntPtr profile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetSettingFn(IntPtr session, IntPtr profile, uint id, IntPtr setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetSettingFn(IntPtr session, IntPtr profile, IntPtr setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DeleteSettingFn(IntPtr session, IntPtr profile, uint id);

    private static T Fn<T>(uint id) where T : Delegate
    {
        var p = QueryInterface(id);
        if (p == IntPtr.Zero) throw new InvalidOperationException($"NVAPI function 0x{id:X8} isn't available in this driver.");
        return Marshal.GetDelegateForFunctionPointer<T>(p);
    }

    private readonly IntPtr _session;
    private readonly IntPtr _base;

    private NvApiDrs(IntPtr session, IntPtr baseProfile)
    {
        _session = session;
        _base = baseProfile;
    }

    /// <summary>Opens a settings session, or returns null with a reason if NVIDIA's driver isn't usable.</summary>
    public static NvApiDrs? TryOpen(out string? reason)
    {
        try
        {
            if (Fn<InitializeFn>(ID_Initialize)() is var rc and not NVAPI_OK) { reason = $"NVAPI init failed ({rc})."; return null; }
            Check(Fn<SessionFn>(ID_DRS_CreateSession)(out var s), "create session");
            try
            {
                Check(Fn<SessionOnlyFn>(ID_DRS_LoadSettings)(s), "load settings");
                Check(Fn<GetBaseProfileFn>(ID_DRS_GetBaseProfile)(s, out var b), "open global profile");
                reason = null;
                return new NvApiDrs(s, b);
            }
            catch
            {
                Fn<SessionOnlyFn>(ID_DRS_DestroySession)(s);
                throw;
            }
        }
        catch (DllNotFoundException) { reason = "No NVIDIA driver (nvapi64.dll) on this PC."; return null; }
        catch (Exception e) { reason = e.Message; return null; }
    }

    /// <summary>Value set on the global profile, the driver default, and whether the global profile overrides it.</summary>
    public (uint? Current, uint? Default, bool SetOnProfile) Get(uint settingId)
    {
        var buf = Marshal.AllocHGlobal(SettingSize);
        try
        {
            Zero(buf);
            Marshal.WriteInt32(buf, 0, unchecked((int)SettingVersion));
            var rc = Fn<GetSettingFn>(ID_DRS_GetSetting)(_session, _base, settingId, buf);
            if (rc == NVAPI_SETTING_NOT_FOUND) return (null, null, false);
            Check(rc, $"read setting 0x{settingId:X8}");
            if ((uint)Marshal.ReadInt32(buf, OffType) != NVDRS_DWORD_TYPE) return (null, null, false);
            var cur = (uint)Marshal.ReadInt32(buf, OffCurrentValue);
            var predefValid = Marshal.ReadInt32(buf, OffPredefValid) != 0;
            var def = predefValid ? (uint)Marshal.ReadInt32(buf, OffPredefValue) : (uint?)null;
            var isPredef = Marshal.ReadInt32(buf, OffIsPredef) != 0;
            return (cur, def, !isPredef);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public void Set(uint settingId, uint value)
    {
        var buf = Marshal.AllocHGlobal(SettingSize);
        try
        {
            Zero(buf);
            Marshal.WriteInt32(buf, 0, unchecked((int)SettingVersion));
            Marshal.WriteInt32(buf, OffId, unchecked((int)settingId));
            Marshal.WriteInt32(buf, OffType, (int)NVDRS_DWORD_TYPE);
            Marshal.WriteInt32(buf, OffCurrentValue, unchecked((int)value));
            Check(Fn<SetSettingFn>(ID_DRS_SetSetting)(_session, _base, buf), $"write setting 0x{settingId:X8}");
            Check(Fn<SessionOnlyFn>(ID_DRS_SaveSettings)(_session), "save settings (needs administrator rights)");
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>Removes the global override so the driver default applies again.</summary>
    public void Reset(uint settingId)
    {
        var rc = Fn<DeleteSettingFn>(ID_DRS_DeleteProfileSetting)(_session, _base, settingId);
        if (rc != NVAPI_SETTING_NOT_FOUND) Check(rc, $"reset setting 0x{settingId:X8}");
        Check(Fn<SessionOnlyFn>(ID_DRS_SaveSettings)(_session), "save settings (needs administrator rights)");
    }

    private static void Zero(IntPtr p)
    {
        for (var i = 0; i < SettingSize; i += 8) Marshal.WriteInt64(p, i, 0);
    }

    private static void Check(int rc, string what)
    {
        if (rc != NVAPI_OK) throw new InvalidOperationException($"NVIDIA driver refused to {what} (NVAPI {rc}).");
    }

    public void Dispose()
    {
        try { Fn<SessionOnlyFn>(ID_DRS_DestroySession)(_session); } catch { /* best effort */ }
    }
}
