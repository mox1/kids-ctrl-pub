using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using KidsCtrl.Shared;
using Microsoft.Win32;

namespace KidsCtrl.Agent.Service;

/// <summary>OS, installed browsers, local accounts. Shared by the scanner and the CLI.</summary>
[SupportedOSPlatform("windows")]
public static class SystemFacts
{
    public static OsInfo Os()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var cv = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        // ProductName still says "Windows 10 ..." on Windows 11; build 22000+ is Windows 11.
        var product = cv?.GetValue("ProductName")?.ToString() ?? "Windows";
        if (int.TryParse(cv?.GetValue("CurrentBuild")?.ToString(), out var build) && build >= 22000 && product.StartsWith("Windows 10"))
            product = "Windows 11" + product["Windows 10".Length..];
        return new OsInfo
        {
            Product = product,
            Edition = cv?.GetValue("EditionID")?.ToString(),
            DisplayVersion = cv?.GetValue("DisplayVersion")?.ToString(),
            Build = $"{cv?.GetValue("CurrentBuild")}.{cv?.GetValue("UBR")}",
            ComputerName = Environment.MachineName,
        };
    }

    /// <summary>
    /// Machine-wide installs, and per-user ones (Chrome, Brave, Firefox) in each user's AppData.
    /// </summary>
    public static List<BrowserInfo> Browsers(IEnumerable<UserProfiles.Profile>? profiles = null)
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = (profiles ?? UserProfiles.All()).Select(p => Path.Combine(p.Path, @"AppData\Local")).ToList();
        (string Name, IEnumerable<string> Paths)[] candidates =
        [
            ("Firefox", [$@"{pf}\Mozilla Firefox\firefox.exe", $@"{pf86}\Mozilla Firefox\firefox.exe", .. local.Select(l => $@"{l}\Mozilla Firefox\firefox.exe")]),
            ("Firefox Developer Edition", [$@"{pf}\Firefox Developer Edition\firefox.exe", $@"{pf86}\Firefox Developer Edition\firefox.exe"]),
            ("Firefox Nightly", [$@"{pf}\Firefox Nightly\firefox.exe", $@"{pf86}\Firefox Nightly\firefox.exe"]),
            ("Chrome", [$@"{pf}\Google\Chrome\Application\chrome.exe", $@"{pf86}\Google\Chrome\Application\chrome.exe", .. local.Select(l => $@"{l}\Google\Chrome\Application\chrome.exe")]),
            ("Edge", [$@"{pf86}\Microsoft\Edge\Application\msedge.exe", $@"{pf}\Microsoft\Edge\Application\msedge.exe"]),
            ("Brave", [$@"{pf}\BraveSoftware\Brave-Browser\Application\brave.exe", .. local.Select(l => $@"{l}\BraveSoftware\Brave-Browser\Application\brave.exe")]),
        ];
        var list = new List<BrowserInfo>();
        foreach (var (name, paths) in candidates)
        {
            var found = paths.FirstOrDefault(File.Exists);
            if (found is null) continue;
            string? version = null;
            try { version = System.Diagnostics.FileVersionInfo.GetVersionInfo(found).ProductVersion; } catch { }
            list.Add(new BrowserInfo { Name = name, Path = found, Version = version });
        }
        return list;
    }

    /// <summary>
    /// Members of the local Administrators group, found by its well-known SID so that localized names work. Null if they
    /// cannot be read. Includes members whose accounts no longer resolve.
    /// </summary>
    public static HashSet<string>? LocalAdminSids()
    {
        string group;
        try
        {
            group = ((NTAccount)new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Translate(typeof(NTAccount))).Value;
            group = group[(group.IndexOf('\\') + 1)..];
        }
        catch { return null; }
        if (Native.NetLocalGroupGetMembers(null, group, 0, out var buffer, Native.MAX_PREFERRED_LENGTH, out var count, out _, IntPtr.Zero) != Native.NERR_Success)
            return null;
        try
        {
            // LOCALGROUP_MEMBERS_INFO_0 is a single PSID, so the buffer is an array of SID pointers.
            var sids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < count; i++)
            {
                var sid = Marshal.ReadIntPtr(buffer, i * IntPtr.Size);
                if (sid != IntPtr.Zero) sids.Add(new SecurityIdentifier(sid).Value);
            }
            return sids;
        }
        catch { return null; }
        finally { Native.NetApiBufferFree(buffer); }
    }

    /// <summary>
    /// Null if the accounts or the administrators among them cannot be read. An empty or guessed list would make the server
    /// drop the children, or treat an administrator as a child.
    /// </summary>
    public static List<DeviceUser>? LocalUsers()
    {
        var admins = LocalAdminSids();
        if (admins is null) return null;
        var users = new List<DeviceUser>();
        try
        {
            using var search = new ManagementObjectSearcher("SELECT Name, SID, Disabled FROM Win32_UserAccount WHERE LocalAccount = TRUE");
            foreach (ManagementObject u in search.Get())
            {
                var sid = u["SID"]?.ToString();
                if (string.IsNullOrEmpty(sid)) continue;
                users.Add(new DeviceUser { Sid = sid, Name = u["Name"]?.ToString() ?? sid, IsAdmin = admins.Contains(sid), Disabled = (bool)(u["Disabled"] ?? false) });
            }
        }
        catch { return null; }
        return users.Count > 0 ? users : null;
    }
}
