using System.Runtime.InteropServices;

namespace KidsCtrl.Tray;

/// <summary>
/// Sleep and Shut down on the downtime screen, like the Start menu: as the child, with the SeShutdownPrivilege that Windows
/// gives standard users, enabled for this process only. Nothing goes past the child's own Ctrl+Alt+Del power button.
/// </summary>
static class Power
{
    const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    const uint TOKEN_QUERY = 0x0008;
    const int SE_PRIVILEGE_ENABLED = 0x2;
    const int ERROR_NOT_ALL_ASSIGNED = 1300;
    const uint SHUTDOWN_POWEROFF = 0x8;
    const uint SHTDN_REASON_FLAG_PLANNED = 0x80000000;
    const uint ERROR_SHUTDOWN_USERS_LOGGED_ON = 1190;
    // SYSTEM_POWER_CAPABILITIES: one byte each from the start (winnt.h).
    const int SystemS1 = 3, SystemS2 = 4, SystemS3 = 5, AoAc = 20;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct TokenPrivileges
    {
        public int Count;
        public long Luid;
        public int Attributes;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool GetPwrCapabilities(byte[] capabilities);

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool SetSuspendState([MarshalAs(UnmanagedType.U1)] bool hibernate, [MarshalAs(UnmanagedType.U1)] bool force, [MarshalAs(UnmanagedType.U1)] bool disableWakeEvent);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint InitiateShutdownW(string? machine, string? message, uint gracePeriod, uint flags, uint reason);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AdjustTokenPrivileges(IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, ref TokenPrivileges state, int length, IntPtr previous, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(IntPtr handle);

    /// <summary>Classic sleep (S1–S3) or modern standby. Virtual machines often cannot.</summary>
    public static bool CanSleep()
    {
        var caps = new byte[256];
        try { return GetPwrCapabilities(caps) && (caps[SystemS1] != 0 || caps[SystemS2] != 0 || caps[SystemS3] != 0 || caps[AoAc] != 0); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    /// <summary>Null when it slept and woke up again, else why not.</summary>
    public static string? Sleep()
    {
        if (EnableShutdownRight() is { } refused) return refused;
        return SetSuspendState(false, false, false) ? null : "Error, the PC couldn't go to sleep.";
    }

    /// <summary>Null when Windows started shutting down, else why not.</summary>
    public static string? ShutDown()
    {
        if (EnableShutdownRight() is { } refused) return refused;
        // Without SHUTDOWN_FORCE_OTHERS, Windows refuses while someone else is signed in, so a parent's session is never ended.
        var error = InitiateShutdownW(null, null, 0, SHUTDOWN_POWEROFF, SHTDN_REASON_FLAG_PLANNED);
        return error switch
        {
            0 => null,
            ERROR_SHUTDOWN_USERS_LOGGED_ON => "Someone else is signed in, so the PC can't shut down.",
            _ => "Error, the PC couldn't shut down.",
        };
    }

    static string? EnableShutdownRight()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token))
            return "Error, Windows didn't allow it.";
        try
        {
            if (!LookupPrivilegeValueW(null, "SeShutdownPrivilege", out var luid)) return "Error, Windows didn't allow it.";
            var state = new TokenPrivileges { Count = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            if (!AdjustTokenPrivileges(token, false, ref state, Marshal.SizeOf<TokenPrivileges>(), IntPtr.Zero, IntPtr.Zero))
                return "Error, Windows didn't allow it.";
            return Marshal.GetLastPInvokeError() == ERROR_NOT_ALL_ASSIGNED ? "This account isn't allowed to shut down the PC or put it to sleep." : null;
        }
        finally { CloseHandle(token); }
    }
}
