using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using KidsCtrl.Shared;
using Microsoft.Win32.SafeHandles;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;

namespace KidsCtrl.Tray;

/// <summary>
/// Restarts Firefox so that it installs the PC's current KidsCtrl extension. Firefox reads the force-installed .xpi only
/// when it starts, so an open Firefox keeps the old one after an update. The restart uses Windows' Restart Manager, like
/// Windows Update: Firefox closes without asking, and Windows starts it with -os-restarted, which restores every window
/// and tab. Only a Firefox in this session that started before the new version, with a profile on an older one, is
/// restarted, once per version, so an .xpi that Firefox refuses cannot cause restart loops. A Firefox that Windows could
/// not start again is left open.
/// </summary>
[SupportedOSPlatform("windows")]
static class FirefoxRestart
{
    /// <summary>"0.8.1 2026-10-15T…": each version and time is handled once.</summary>
    static string? _handled;

    /// <summary>On the UI thread. A restart runs in the background.</summary>
    public static void Check(TrayStatus status, Action<string, string> log)
    {
        if (status.FirefoxExtensionVersion is not { } version || status.FirefoxExtensionSince is not { } since) return;
        var key = $"{version} {since:O}";
        if (_handled == key) return;
        _handled = key;
        _ = Task.Run(() =>
        {
            try { Run(version, since, log); }
            catch (Exception ex) { log(LogLevels.Warn, $"Restarting Firefox for the KidsCtrl extension {version} failed: {ex.Message}"); }
        });
    }

    sealed record Browser(int Pid, long Started, string? Exe);

    static void Run(string version, DateTimeOffset since, Action<string, string> log)
    {
        var open = OpenSince(since);
        if (open.Count == 0) return; // none open from before then: Firefox installs it when it starts
        var firefoxDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mozilla", "Firefox");
        var old = FirefoxExtension.ProfileDirs(firefoxDir).Where(InUse).Select(FirefoxExtension.InstalledVersion)
            .Where(v => v is null || FirefoxExtension.CompareVersions(v, version) < 0).ToList();
        if (old.Count == 0) return; // it has this version or a newer one (from the server's update_url) already
        var had = old.OfType<string>().FirstOrDefault() is { } v ? $"it had {v}" : "it didn't have it";
        Restart(open, $"Firefox was restarted to install the KidsCtrl extension {version} ({had})", log);
    }

    /// <summary>The Firefox processes with windows in this session that started before <paramref name="since"/>.</summary>
    static List<Browser> OpenSince(DateTimeOffset since)
    {
        var session = Process.GetCurrentProcess().SessionId;
        var found = new List<Browser>();
        foreach (var p in Process.GetProcessesByName("firefox"))
            using (p)
            {
                try
                {
                    // The main process has the windows. Content and helper processes have none.
                    if (p.SessionId != session || p.MainWindowHandle == IntPtr.Zero) continue;
                    if (Started(p.Id) is { } started && DateTimeOffset.FromFileTime(started.Created) < since) found.Add(new Browser(p.Id, started.Created, started.Exe));
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception) { /* it ended meanwhile */ }
            }
        return found;
    }

    /// <summary>A running Firefox keeps its profile's parent.lock open without sharing. The file stays after it closes.</summary>
    static bool InUse(string profileDir)
    {
        var lockFile = Path.Combine(profileDir, "parent.lock");
        if (!File.Exists(lockFile)) return false;
        try
        {
            using var _ = new FileStream(lockFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    /// <summary>FILETIME, UTC, and the program file. Null when it cannot be opened.</summary>
    static (long Created, string? Exe)? Started(int pid)
    {
        using var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid || !GetProcessTimes(h, out var created, out _, out _, out _)) return null;
        var name = new StringBuilder(1024);
        uint size = (uint)name.Capacity;
        return (created, QueryFullProcessImageNameW(h, 0, name, ref size) ? name.ToString() : null);
    }

    static void Restart(List<Browser> browsers, string done, Action<string, string> log)
    {
        int rc = RmStartSession(out var session, 0, new StringBuilder(CCH_RM_SESSION_KEY + 1));
        if (rc != 0) throw new Win32Exception(rc);
        try
        {
            var processes = browsers.Select(b => new RM_UNIQUE_PROCESS
            {
                dwProcessId = b.Pid,
                ProcessStartTime = new FILETIME { dwLowDateTime = (int)(b.Started & 0xFFFFFFFF), dwHighDateTime = (int)(b.Started >> 32) },
            }).ToArray();
            rc = RmRegisterResources(session, 0, null, (uint)processes.Length, processes, 0, null);
            if (rc != 0) throw new Win32Exception(rc);

            // Only when Windows can start each one again with its windows and tabs (unless toolkit.winRegisterApplicationRestart is off).
            uint count = 0, reasons = 0;
            rc = RmGetList(session, out var needed, ref count, null, ref reasons);
            var apps = Array.Empty<RM_PROCESS_INFO>();
            if (rc == ERROR_MORE_DATA)
            {
                apps = new RM_PROCESS_INFO[needed];
                count = needed;
                rc = RmGetList(session, out needed, ref count, apps, ref reasons);
            }
            if (rc != 0) throw new Win32Exception(rc);
            if (apps.Take((int)count).Any(a => !a.bRestartable))
            {
                log(LogLevels.Info, "Firefox has an older KidsCtrl extension but isn't registered with Windows to be restarted, so it was left open; it installs the new one when it next starts.");
                return;
            }

            // Firefox saves its windows and tabs and closes. RmShutdownOnlyRegistered closes nothing if one could not come back.
            int shutdown = RmShutdown(session, RmShutdownOnlyRegistered, IntPtr.Zero);
            // Whatever did close comes back, also after a partial failure.
            int restart = RmRestart(session, 0, IntPtr.Zero);
            if (shutdown != 0)
            {
                log(LogLevels.Warn, $"Firefox didn't close to install the new KidsCtrl extension ({new Win32Exception(shutdown).Message}); it installs it when it next starts.");
                return;
            }
            if (restart != 0)
            {
                // Like Windows would start it: -os-restarted restores the session Firefox saved.
                foreach (var exe in browsers.Select(b => b.Exe).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
                    try { Process.Start(new ProcessStartInfo(exe, "-os-restarted") { UseShellExecute = false })?.Dispose(); }
                    catch (Exception ex) { log(LogLevels.Warn, $"Starting Firefox again failed: {ex.Message}"); }
                log(LogLevels.Warn, $"{done}, but Windows couldn't start it again ({new Win32Exception(restart).Message}); the tray started it.");
                return;
            }
            log(LogLevels.Info, done + "; Windows started it again with its windows and tabs.");
        }
        finally { RmEndSession(session); }
    }

    // ---------------- Windows' Restart Manager and process facts ----------------
    const int CCH_RM_SESSION_KEY = 32;
    const int ERROR_MORE_DATA = 234;
    const uint RmShutdownOnlyRegistered = 0x10;
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    static extern int RmStartSession(out uint sessionHandle, int sessionFlags, StringBuilder sessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    static extern int RmRegisterResources(uint sessionHandle, uint nFiles, string[]? fileNames, uint nApplications, [In] RM_UNIQUE_PROCESS[] applications,
        uint nServices, string[]? serviceNames);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    static extern int RmGetList(uint sessionHandle, out uint procInfoNeeded, ref uint procInfo, [In, Out] RM_PROCESS_INFO[]? affectedApps, ref uint rebootReasons);

    [DllImport("rstrtmgr.dll")]
    static extern int RmShutdown(uint sessionHandle, uint actionFlags, IntPtr status);

    [DllImport("rstrtmgr.dll")]
    static extern int RmRestart(uint sessionHandle, int restartFlags, IntPtr status);

    [DllImport("rstrtmgr.dll")]
    static extern int RmEndSession(uint sessionHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder name, ref uint size);
}
