using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using KidsCtrl.Shared;
using Microsoft.Win32;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// The PC's user profiles, from the registry's profile list. The service runs as SYSTEM, whose own profile, Start menu and
/// HKEY_CURRENT_USER are not the children's, so this is how it finds the real users' folders.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class UserProfiles
{
    public sealed record Profile(string Sid, string Path);

    // Local, domain and Microsoft accounts (S-1-5-21-...) and Entra accounts (S-1-12-1-...). Not service accounts, and not
    // the ".bak" entries Windows leaves for a broken profile.
    [GeneratedRegex(@"^S-1-(5-21|12-1)(-\d+)+$")]
    private static partial Regex UserSid();

    public static List<Profile> All()
    {
        var list = new List<Profile>();
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            if (key is null) return list;
            foreach (var sid in key.GetSubKeyNames())
            {
                if (!UserSid().IsMatch(sid)) continue;
                using var entry = key.OpenSubKey(sid);
                if (entry?.GetValue("ProfileImagePath") is not string raw) continue;
                var path = Environment.ExpandEnvironmentVariables(raw);
                if (Directory.Exists(path)) list.Add(new Profile(sid, path));
            }
        }
        catch { /* no profiles found: machine-wide locations are still scanned */ }
        return list;
    }

    /// <summary>Null for machine-wide locations.</summary>
    public static string? OwnerOf(string path, IEnumerable<Profile> profiles) =>
        profiles.FirstOrDefault(p => WinPath.IsUnder(path, p.Path))?.Sid;
}
