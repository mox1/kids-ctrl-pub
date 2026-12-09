using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace KidsCtrl.Agent;

internal static class Native
{
    // ---------------- WinTrust (Authenticode) ----------------
    public static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    public const uint WTD_UI_NONE = 2;
    public const uint WTD_REVOKE_NONE = 0;
    public const uint WTD_CHOICE_FILE = 1;
    public const uint WTD_CHOICE_CATALOG = 2;
    public const uint WTD_STATEACTION_VERIFY = 1;
    public const uint WTD_STATEACTION_CLOSE = 2;
    public const uint WTD_REVOCATION_CHECK_NONE = 0x10;
    public const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    public struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WINTRUST_CATALOG_INFO
    {
        public uint cbStruct;
        public uint dwCatalogVersion;
        public IntPtr pcwszCatalogFilePath;
        public IntPtr pcwszMemberTag;
        public IntPtr pcwszMemberFilePath;
        public IntPtr hMemberFile;
        public IntPtr pbCalculatedFileHash;
        public uint cbCalculatedFileHash;
        public IntPtr pcCatalogContext;
        public IntPtr hCatAdmin;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pUnion;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    public static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    public static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    public static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr pProvData, uint idxSigner,
        [MarshalAs(UnmanagedType.Bool)] bool fCounterSigner, uint idxCounterSigner);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    public static extern IntPtr WTHelperGetProvCertFromChain(IntPtr pSgnr, uint idxCert);

    // ---------------- Catalog lookups (for catalog-signed inbox binaries) ----------------
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct CATALOG_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string wszCatalogFile;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CryptCATAdminAcquireContext2(out IntPtr phCatAdmin, IntPtr pgSubsystem,
        string pwszHashAlgorithm, IntPtr pStrongHashPolicy, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CryptCATAdminReleaseContext(IntPtr hCatAdmin, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr hCatAdmin, SafeFileHandle hFile,
        ref uint pcbHash, [Out] byte[]? pbHash, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    public static extern IntPtr CryptCATAdminEnumCatalogFromHash(IntPtr hCatAdmin, byte[] pbHash, uint cbHash,
        uint dwFlags, IntPtr phPrevCatInfo);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CryptCATCatalogInfoFromContext(IntPtr hCatInfo, ref CATALOG_INFO psCatInfo, uint dwFlags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CryptCATAdminReleaseCatalogContext(IntPtr hCatAdmin, IntPtr hCatInfo, uint dwFlags);

    // ---------------- A file's USN (its last change in the volume's change journal) ----------------
    public const uint FSCTL_READ_FILE_USN_DATA = 0x000900EB;

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, uint nInBufferSize,
        [Out] byte[] lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

    // ---------------- Processes ----------------
    public const uint PROCESS_TERMINATE = 0x0001;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint SYNCHRONIZE = 0x00100000;
    public const uint TOKEN_QUERY = 0x0008;

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(SafeProcessHandle processHandle, int processInformationClass, out PROCESS_BASIC_INFORMATION info, int length, out int returnLength);

    /// <summary>
    /// The parent process ID (ProcessBasicInformation, winternl.h), or null. If the parent exited, the ID can belong to
    /// another process now. Callers that need certainty hold a handle to the parent, because Windows does not reuse an ID
    /// while a handle is open.
    /// </summary>
    public static int? ParentProcessId(int pid)
    {
        using var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid) return null;
        return NtQueryInformationProcess(h, 0, out var info, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) == 0
            ? (int)info.InheritedFromUniqueProcessId : null;
    }

    /// <summary>A FILETIME, or null when the process cannot be opened (it exited).</summary>
    public static long? ProcessCreated(int pid)
    {
        using var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        return !h.IsInvalid && GetProcessTimes(h, out var created, out _, out _, out _) ? created : null;
    }

    const uint PROCESS_VM_READ = 0x0010;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ReadProcessMemory(SafeProcessHandle hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, nint nSize, out nint lpNumberOfBytesRead);

    /// <summary>
    /// Read from the process environment block (PEB.ProcessParameters, RTL_USER_PROCESS_PARAMETERS.CommandLine, winternl.h).
    /// The offsets are the 64-bit ones, which a 32-bit process on 64-bit Windows has too. Null when unreadable. Needs
    /// SeDebugPrivilege.
    /// </summary>
    public static string? ProcessCommandLine(int pid)
    {
        using var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ, false, pid);
        if (h.IsInvalid) return null;
        if (NtQueryInformationProcess(h, 0, out var info, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) != 0 || info.PebBaseAddress == IntPtr.Zero) return null;
        bool Read(IntPtr address, byte[] buffer) => ReadProcessMemory(h, address, buffer, buffer.Length, out var read) && read == buffer.Length;
        var pointer = new byte[8];
        if (!Read(info.PebBaseAddress + 0x20, pointer)) return null;                 // PEB.ProcessParameters
        var parameters = (IntPtr)BitConverter.ToInt64(pointer);
        var text = new byte[16];
        if (parameters == IntPtr.Zero || !Read(parameters + 0x70, text)) return null; // RTL_USER_PROCESS_PARAMETERS.CommandLine
        int length = BitConverter.ToUInt16(text, 0);
        var buffer = (IntPtr)BitConverter.ToInt64(text, 8);
        if (length == 0 || buffer == IntPtr.Zero) return null;
        var chars = new byte[length];
        return Read(buffer, chars) ? Encoding.Unicode.GetString(chars) : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryFullProcessImageNameW(SafeProcessHandle hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TerminateProcess(SafeProcessHandle hProcess, uint uExitCode);

    /// <summary>Times are FILETIMEs (100 ns since 1601, UTC).</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessTimes(SafeProcessHandle hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int GetPackageFamilyName(SafeProcessHandle hProcess, ref uint packageFamilyNameLength, StringBuilder? packageFamilyName);

    public const int APPMODEL_ERROR_NO_PACKAGE = 15700;
    public const int APPMODEL_ERROR_NO_APPLICATION = 15703;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int GetApplicationUserModelId(SafeProcessHandle hProcess, ref uint applicationUserModelIdLength, StringBuilder? applicationUserModelId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int PackageFamilyNameFromFullName(string packageFullName, ref uint packageFamilyNameLength, StringBuilder? packageFamilyName);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool OpenProcessToken(SafeProcessHandle ProcessHandle, uint DesiredAccess, out SafeAccessTokenHandle TokenHandle);

    [DllImport("kernel32.dll")]
    public static extern bool ProcessIdToSessionId(int dwProcessId, out uint pSessionId);

    // ---------------- Terminal Services sessions (who is signed in to session N) ----------------
    public const int WTSUserName = 5;
    public const int WTSDomainName = 7;

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WTSQuerySessionInformationW(IntPtr hServer, uint sessionId, int wtsInfoClass, out IntPtr ppBuffer, out uint pBytesReturned);

    [DllImport("wtsapi32.dll")]
    public static extern void WTSFreeMemory(IntPtr pMemory);

    public static string? SessionString(uint sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, infoClass, out var buf, out _)) return null;
        try { return Marshal.PtrToStringUni(buf); }
        finally { WTSFreeMemory(buf); }
    }

    /// <summary>"DOMAIN\name", or null.</summary>
    public static string? SessionUser(uint sessionId)
    {
        var name = SessionString(sessionId, WTSUserName);
        if (string.IsNullOrEmpty(name)) return null;
        var domain = SessionString(sessionId, WTSDomainName);
        return string.IsNullOrEmpty(domain) ? name : domain + "\\" + name;
    }

    /// <summary>Null when nobody is signed in.</summary>
    public static string? SessionUserSid(uint sessionId)
    {
        if (SessionUser(sessionId) is not string user) return null;
        try { return ((System.Security.Principal.SecurityIdentifier)new System.Security.Principal.NTAccount(user).Translate(typeof(System.Security.Principal.SecurityIdentifier))).Value; }
        catch { return null; }
    }

    // ---------------- Sessions and their lock state (screen time) ----------------
    public const int WTSActive = 0;
    public const int WTSDisconnected = 4;
    public const int WTSSessionInfoEx = 25;
    const int WTS_SESSIONSTATE_LOCK = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WTS_SESSION_INFOW
    {
        public uint SessionId;
        public IntPtr pWinStationName;
        public int State;
    }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WTSEnumerateSessionsW(IntPtr hServer, uint reserved, uint version, out IntPtr ppSessionInfo, out uint count);

    /// <summary>In front (WTSActive) or switched away from (WTSDisconnected).</summary>
    public static List<uint> SignedInSessions()
    {
        var result = new List<uint>();
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var buf, out var count)) return result;
        try
        {
            int size = Marshal.SizeOf<WTS_SESSION_INFOW>();
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WTS_SESSION_INFOW>(buf + i * size);
                if (info.SessionId != 0 && info.State is WTSActive or WTSDisconnected && !string.IsNullOrEmpty(SessionString(info.SessionId, WTSUserName)))
                    result.Add(info.SessionId);
            }
        }
        finally { WTSFreeMemory(buf); }
        return result;
    }

    /// <summary>WTSActive: the console, or a remote desktop.</summary>
    public static List<uint> ActiveSessions()
    {
        var result = new List<uint>();
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var buf, out var count)) return result;
        try
        {
            int size = Marshal.SizeOf<WTS_SESSION_INFOW>();
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WTS_SESSION_INFOW>(buf + i * size);
                if (info.State == WTSActive && info.SessionId != 0) result.Add(info.SessionId);
            }
        }
        finally { WTSFreeMemory(buf); }
        return result;
    }

    /// <summary>
    /// From WTSINFOEX_LEVEL1.SessionFlags. The struct starts with DWORD Level, and the union after it is 8-byte aligned,
    /// so SessionFlags (after SessionId and SessionState) is at offset 16. Unknown counts as unlocked.
    /// </summary>
    public static bool SessionLocked(uint sessionId)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, WTSSessionInfoEx, out var buf, out var bytes)) return false;
        try { return bytes >= 20 && Marshal.ReadInt32(buf) == 1 && Marshal.ReadInt32(buf, 16) == WTS_SESSIONSTATE_LOCK; }
        finally { WTSFreeMemory(buf); }
    }

    // ---------------- Starting a program in a user's session (the downtime screen), and Windows' lock screen ----------------
    // The documented way for a service to show a window on a user's desktop: the user's token from WTSQueryUserToken
    // (LocalSystem can call it), then CreateProcessAsUser on "winsta0\default". The program has only the user's rights.

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WTSDisconnectSession(IntPtr hServer, uint sessionId, [MarshalAs(UnmanagedType.Bool)] bool wait);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CreateProcessAsUserW(IntPtr token, string? applicationName, StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment,
        string? currentDirectory, ref STARTUPINFOW startupInfo, out PROCESS_INFORMATION processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// Runs as the user signed in to <paramref name="sessionId"/>, on that session's desktop. Returns the process handle
    /// (the caller watches it) and ID. Throws Win32Exception on failure.
    /// </summary>
    public static (SafeProcessHandle Process, int Pid) StartInSession(uint sessionId, string exe, string arguments)
    {
        if (!WTSQueryUserToken(sessionId, out var token)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        IntPtr env = IntPtr.Zero;
        try
        {
            if (!CreateEnvironmentBlock(out env, token, false)) env = IntPtr.Zero; // the system's environment then
            var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>(), lpDesktop = @"winsta0\default" };
            var cmd = new StringBuilder($"\"{exe}\" {arguments}");
            if (!CreateProcessAsUserW(token, exe, cmd, IntPtr.Zero, IntPtr.Zero, false, env == IntPtr.Zero ? 0 : CREATE_UNICODE_ENVIRONMENT, env,
                    Path.GetDirectoryName(exe), ref si, out var pi))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            CloseHandle(pi.hThread);
            return (new SafeProcessHandle(pi.hProcess, ownsHandle: true), pi.dwProcessId);
        }
        finally
        {
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            CloseHandle(token);
        }
    }

    /// <summary>
    /// The downtime screen's fallback. For the console, Windows shows its sign-in screen. The user's programs keep running.
    /// </summary>
    public static bool DisconnectSession(uint sessionId) => WTSDisconnectSession(IntPtr.Zero, sessionId, false);

    public static bool HasExited(SafeProcessHandle process) =>
        process.IsInvalid || process.IsClosed || !GetExitCodeProcess(process, out var code) || code != STILL_ACTIVE;

    // ---------------- Power: is a program keeping the display on (a video playing)? ----------------
    const int SystemExecutionState = 16;
    const uint ES_DISPLAY_REQUIRED = 0x2;

    [DllImport("powrprof.dll")]
    static extern uint CallNtPowerInformation(int informationLevel, IntPtr inputBuffer, uint inputBufferLength, out uint outputBuffer, uint outputBufferLength);

    /// <summary>
    /// A program asked Windows to keep the display on: browsers and video players do while a video plays, most games while
    /// they run.
    /// </summary>
    public static bool DisplayRequired() =>
        CallNtPowerInformation(SystemExecutionState, IntPtr.Zero, 0, out var state, sizeof(uint)) == 0 && (state & ES_DISPLAY_REQUIRED) != 0;

    // ---------------- Named pipes ----------------
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetNamedPipeClientSessionId(SafePipeHandle hPipe, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetNamedPipeClientProcessId(SafePipeHandle hPipe, out uint processId);

    // ---------------- Token elevation (for admin-only pipe commands) ----------------
    public const int TokenElevation = 20;

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetTokenInformation(SafeAccessTokenHandle TokenHandle, int TokenInformationClass, out uint TokenInformation, uint TokenInformationLength, out uint ReturnLength);

    /// <summary>A full (elevated) administrator token, not a filtered standard one.</summary>
    public static bool IsElevated(SafeAccessTokenHandle token)
    {
        return GetTokenInformation(token, TokenElevation, out var elevated, sizeof(uint), out _) && elevated != 0;
    }

    // ---------------- Process exit (a process another handler already closed isn't a failure) ----------------
    public const uint STILL_ACTIVE = 259;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetExitCodeProcess(SafeProcessHandle hProcess, out uint lpExitCode);

    // ---------------- Thread background mode: low CPU and I/O priority for one thread (scans) ----------------
    public const int THREAD_MODE_BACKGROUND_BEGIN = 0x00010000;
    public const int THREAD_MODE_BACKGROUND_END = 0x00020000;
    public const int THREAD_PRIORITY_IDLE = -15, THREAD_PRIORITY_NORMAL = 0;

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetThreadPriority(IntPtr hThread, int nPriority);

    // ---------------- Local group members (the Administrators group, by SID) ----------------
    public const int MAX_PREFERRED_LENGTH = -1;
    public const int NERR_Success = 0;

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int NetLocalGroupGetMembers(string? servername, string localgroupname, int level, out IntPtr bufptr,
        int prefmaxlen, out int entriesread, out int totalentries, IntPtr resumehandle);

    [DllImport("netapi32.dll")]
    public static extern int NetApiBufferFree(IntPtr buffer);

    // ---------------- Indirect strings ("@{PackageFullName?ms-resource:...}" -> a Store app's display name) ----------------
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int SHLoadIndirectString(string pszSource, StringBuilder pszOutBuf, int cchOutBuf, IntPtr ppvReserved);
}
