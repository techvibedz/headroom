using System.Diagnostics;
using System.Runtime.InteropServices;
using Headroom.Core.Native;

namespace Headroom.Core.Boost;

public sealed class WindowsBoostPlatform : IBoostPlatform
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, PROCESS_SET_INFORMATION = 0x0200;
    private const int ProcessPowerThrottling = 4;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE { public uint Version, ControlMask, StateMask; }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetPriorityClass(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetPriorityClass(IntPtr h, uint cls);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetProcessInformation(IntPtr h, int cls, ref PROCESS_POWER_THROTTLING_STATE info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);

    private static T? With<T>(int pid, uint access, Func<IntPtr, T?> f)
    {
        var h = OpenProcess(access, false, pid);
        if (h == IntPtr.Zero) return default;
        try { return f(h); }
        finally { CloseHandle(h); }
    }

    private static long StartOf(int pid) =>
        With(pid, PROCESS_QUERY_LIMITED_INFORMATION, h => GetProcessTimes(h, out var c, out _, out _, out _) ? c : 0L);

    public IReadOnlyList<ProcInfo> Processes()
    {
        var list = new List<ProcInfo>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                if (p.Id <= 4) continue;
                list.Add(new ProcInfo(p.Id, p.ProcessName, StartOf(p.Id)));
            }
        }
        return list;
    }

    public string? PathOf(int pid) => Win32.ProcessImagePath(pid);

    public bool IsAlive(int pid, long startTicks)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            if (!GetProcessTimes(h, out var c, out var exit, out _, out _)) return false;
            if (exit != 0) return false;
            return startTicks == 0 || c == startTicks;
        }
        finally { CloseHandle(h); }
    }

    public int? ForegroundPid() => Win32.ForegroundProcessId();

    public int? GetPriority(int pid) =>
        With<int?>(pid, PROCESS_QUERY_LIMITED_INFORMATION, h => GetPriorityClass(h) is var c and not 0 ? (int)c : null);

    public bool SetPriority(int pid, int priorityClass) =>
        With(pid, PROCESS_SET_INFORMATION, h => SetPriorityClass(h, (uint)priorityClass));

    public bool SetThrottling(int pid, bool? throttle) => With(pid, PROCESS_SET_INFORMATION, h =>
    {
        var s = new PROCESS_POWER_THROTTLING_STATE
        {
            Version = 1,
            ControlMask = throttle is null ? 0 : PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = throttle == true ? PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0,
        };
        return SetProcessInformation(h, ProcessPowerThrottling, ref s, (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
    });

    // ---- Services (Windows Search, Delivery Optimization) — admin only --------------------------

    private const uint SC_MANAGER_CONNECT = 0x1, SERVICE_QUERY_STATUS = 0x4, SERVICE_START = 0x10, SERVICE_STOP = 0x20;
    private const uint SERVICE_CONTROL_STOP = 1, SERVICE_RUNNING = 4, SERVICE_STOPPED = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS { public uint Type, CurrentState, ControlsAccepted, Win32ExitCode, SpecificExitCode, CheckPoint, WaitHint; }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr OpenSCManager(string? machine, string? db, uint access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr OpenService(IntPtr scm, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool CloseServiceHandle(IntPtr h);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool QueryServiceStatus(IntPtr svc, out SERVICE_STATUS status);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool ControlService(IntPtr svc, uint control, out SERVICE_STATUS status);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool StartService(IntPtr svc, int argc, string[]? argv);

    private static bool WithService(string name, uint access, Func<IntPtr, bool> f)
    {
        var scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return false;
        try
        {
            var svc = OpenService(scm, name, access);
            if (svc == IntPtr.Zero) return false;
            try { return f(svc); }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    public bool IsServiceRunning(string name) =>
        WithService(name, SERVICE_QUERY_STATUS, s => QueryServiceStatus(s, out var st) && st.CurrentState == SERVICE_RUNNING);

    public bool StopService(string name) => WithService(name, SERVICE_STOP | SERVICE_QUERY_STATUS, s =>
    {
        if (!ControlService(s, SERVICE_CONTROL_STOP, out _)) return false;
        for (var i = 0; i < 20; i++)
        {
            if (QueryServiceStatus(s, out var st) && st.CurrentState == SERVICE_STOPPED) break;
            Thread.Sleep(150);
        }
        return true;
    });

    public bool StartService(string name) => WithService(name, SERVICE_START, s => StartService(s, 0, null));

    // ---- Standby list purge (what RAMMap "Empty Standby List" does) — admin only ----------------

    private const int SystemMemoryListInformation = 80, MemoryPurgeStandbyList = 4;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x20, TOKEN_QUERY = 0x8, SE_PRIVILEGE_ENABLED = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES { public uint Count; public long Luid; public uint Attributes; }

    [DllImport("ntdll.dll")] private static extern int NtSetSystemInformation(int cls, ref int info, int length);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state, int len, IntPtr prev, IntPtr retLen);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

    public bool PurgeStandbyList()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token)) return false;
        try
        {
            if (!LookupPrivilegeValue(null, "SeProfileSingleProcessPrivilege", out var luid)) return false;
            var tp = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) || Marshal.GetLastWin32Error() != 0) return false;
            var cmd = MemoryPurgeStandbyList;
            return NtSetSystemInformation(SystemMemoryListInformation, ref cmd, sizeof(int)) == 0;
        }
        finally { CloseHandle(token); }
    }
}
