using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.RegularExpressions;
using KidsCtrl.Agent.Core;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// The utility switches that Windows enforces itself (builtin-rules.json "userPolicy", for example DisableCMD = 2). While
/// one is blocked in enforce mode, its value is set in each child account's HKEY_USERS\&lt;SID&gt;\Software\Policies,
/// which only administrators can change.
/// - Loaded hives are checked every 2 seconds, so a child who signs in gets the value within moments. It stays after sign-out.
/// - Only values KidsCtrl wrote (noted in agent.db) are removed again. An unloaded account loses it at its next sign-in.
///   A value someone else set (the family's own Group Policy) is left alone.
/// - Uninstalling removes KidsCtrl's values everywhere, loading the hives of accounts that are not signed in.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class UserPolicies(AgentStore store, Func<GuardPolicy?> policy, ILogger<UserPolicies> log)
{
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(2);
    const string NotesKey = "userPolicies";   // agent.db meta: the values KidsCtrl set, as "<SID>|<utility ID>"

    readonly Lock _lock = new();
    readonly HashSet<string> _told = new(StringComparer.OrdinalIgnoreCase); // "left alone" and failures, logged once each
    bool _stopped;

    // Local, Microsoft and Entra accounts, not "<SID>_Classes" hives or service accounts (as UserProfiles).
    [GeneratedRegex(@"^S-1-(5-21|12-1)(-\d+)+$")]
    private static partial Regex UserSid();

    static IEnumerable<BuiltInUtility> PolicyUtilities => BuiltInRules.Current.Utilities.Where(u => u.UserPolicy != null);

    /// <summary>A few registry reads when nothing changed.</summary>
    public void Check()
    {
        lock (_lock)
        {
            if (_stopped) return;
            try
            {
                var gp = policy();
                var notes = ReadNotes();
                bool changed = false;
                foreach (var sid in LoadedAccounts())
                    foreach (var u in PolicyUtilities)
                    {
                        bool want = gp is { Audit: false } && gp.Matcher.AppliesToUser(sid) && gp.Matcher.BlockedUtilities.Any(b => b.Id == u.Id);
                        changed |= Bring(sid, sid, u, want, notes);
                    }
                if (changed) WriteNotes(notes);
            }
            catch (Exception ex)
            {
                // On a 2-second timer: log it once, and nothing can escape.
                if (_told.Add("check:" + ex.Message)) log.LogWarning("Setting Windows' policies for the child accounts failed: {Error}", ex.Message);
            }
        }
    }

    /// <summary>Uninstall: removes every value KidsCtrl set, also from accounts that are not signed in, and stops checking.</summary>
    public void RemoveAll()
    {
        lock (_lock)
        {
            _stopped = true;
            var notes = ReadNotes();
            if (notes.Count == 0) return;
            var loaded = LoadedAccounts().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var profiles = UserProfiles.All();
            foreach (var group in notes.GroupBy(n => n.Split('|')[0], StringComparer.OrdinalIgnoreCase).ToList())
            {
                var sid = group.Key;
                var utilities = group.Select(n => BuiltInRules.Current.Utility(n.Split('|')[1])).OfType<BuiltInUtility>().Where(u => u.UserPolicy != null).ToList();
                try
                {
                    if (loaded.Contains(sid))
                        foreach (var u in utilities) Bring(sid, sid, u, false, notes);
                    else if (profiles.FirstOrDefault(p => p.Sid.Equals(sid, StringComparison.OrdinalIgnoreCase)) is { } profile &&
                             Path.Combine(profile.Path, "NTUSER.DAT") is var file && File.Exists(file))
                    {
                        using var hive = OfflineHive.Load("KidsCtrl-" + sid, file);
                        foreach (var u in utilities) Bring(hive.Name, sid, u, false, notes);
                    }
                    else notes.ExceptWith(group);   // the account is gone
                }
                catch (Exception ex) { log.LogWarning("Removing Windows' policies from {Account} failed: {Error}", AccountName(sid), ex.Message); }
            }
            WriteNotes(notes);
        }
    }

    /// <summary>
    /// The uninstall without the service: removes KidsCtrl's exact values from every account, loaded or not. Without the
    /// service's notes, a value someone else set to the same data goes too.
    /// </summary>
    public static void RemoveEverywhere(Action<string> log)
    {
        var loaded = LoadedAccounts().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in UserProfiles.All())
        {
            try
            {
                if (loaded.Contains(profile.Sid)) RemoveFrom(profile.Sid, profile.Sid, log);
                else if (Path.Combine(profile.Path, "NTUSER.DAT") is var file && File.Exists(file))
                {
                    using var hive = OfflineHive.Load("KidsCtrl-" + profile.Sid, file);
                    RemoveFrom(hive.Name, profile.Sid, log);
                }
            }
            catch (Exception ex) { log($"Couldn't check {AccountName(profile.Sid)}: {ex.Message}"); }
        }
    }

    static void RemoveFrom(string hive, string sid, Action<string> log)
    {
        foreach (var u in PolicyUtilities)
        {
            var p = u.UserPolicy!;
            using var key = Registry.Users.OpenSubKey(hive + @"\" + p.Key, true);
            if (key?.GetValue(p.Value) as int? != p.Data) continue;
            key!.DeleteValue(p.Value, false);
            log($"{u.Label}: removed KidsCtrl's {p.Value} from {AccountName(sid)}");
        }
    }

    /// <summary>
    /// Sets (<paramref name="want"/>) or removes one utility's value in the hive at HKEY_USERS\<paramref name="hive"/>. True
    /// when the notes changed.
    /// </summary>
    bool Bring(string hive, string sid, BuiltInUtility u, bool want, HashSet<string> notes)
    {
        var p = u.UserPolicy!;
        var note = sid + "|" + u.Id;
        bool ours = notes.Contains(note);
        using var key = want ? Registry.Users.CreateSubKey(hive + @"\" + p.Key, true) : Registry.Users.OpenSubKey(hive + @"\" + p.Key, true);
        var now = key?.GetValue(p.Value) as int?;
        // Otherwise silent: such a value stays also while KidsCtrl is off (agent.db replaced, or the family's own policy).
        if (!ours && now == p.Data && _told.Add("own:" + note))
            log.LogInformation("{Utility}: {Account} has {Value} = {Data}, which KidsCtrl didn't set; KidsCtrl leaves it as it is",
                u.Label, AccountName(sid), p.Value, p.Data);
        if (want)
        {
            if (now == p.Data) return false;
            if (now is int other && other != 0 && !ours)
            {
                if (_told.Add("own:" + note))
                    log.LogInformation("{Utility}: {Account} has {Value} = {Data} from another policy; KidsCtrl leaves it as it is",
                        u.Label, AccountName(sid), p.Value, other);
                return false;
            }
            key!.SetValue(p.Value, p.Data, RegistryValueKind.DWord);
            log.LogInformation("{Utility} is blocked for {Account} by Windows' own policy ({Value} = {Data})", u.Label, AccountName(sid), p.Value, p.Data);
            return notes.Add(note);
        }
        if (!ours) return false;
        if (now == p.Data) key!.DeleteValue(p.Value, false);
        log.LogInformation("{Utility} is no longer blocked for {Account}: KidsCtrl's {Value} was removed", u.Label, AccountName(sid), p.Value);
        return notes.Remove(note);
    }

    static IEnumerable<string> LoadedAccounts() => Registry.Users.GetSubKeyNames().Where(n => UserSid().IsMatch(n));

    static string AccountName(string sid)
    {
        try { return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value; }
        catch { return sid; }
    }

    HashSet<string> ReadNotes()
    {
        try { return new HashSet<string>(KcJson.Deserialize<List<string>>(store.GetMeta(NotesKey) ?? "[]") ?? [], StringComparer.OrdinalIgnoreCase); }
        catch { return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
    }

    void WriteNotes(HashSet<string> notes) => store.SetMeta(NotesKey, notes.Count == 0 ? null : KcJson.Serialize(notes.Order().ToList()));

    /// <summary>
    /// A signed-out account's NTUSER.DAT, loaded under HKEY_USERS\&lt;name&gt; until disposed. Needs the backup and restore
    /// privileges, which SYSTEM and elevated administrators have.
    /// </summary>
    sealed class OfflineHive : IDisposable
    {
        public string Name { get; }
        OfflineHive(string name) => Name = name;

        public static OfflineHive Load(string name, string file)
        {
            EnablePrivilege("SeBackupPrivilege");
            EnablePrivilege("SeRestorePrivilege");
            int rc = RegLoadKey(HKEY_USERS, name, file);
            if (rc != 0) throw new Win32Exception(rc, $"Loading {file}: {new Win32Exception(rc).Message}");
            return new OfflineHive(name);
        }

        public void Dispose() => RegUnLoadKey(HKEY_USERS, Name);

        static readonly IntPtr HKEY_USERS = new(unchecked((int)0x80000003));
        const uint TOKEN_ADJUST_PRIVILEGES = 0x20, TOKEN_QUERY = 0x8, SE_PRIVILEGE_ENABLED = 0x2;

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public long Luid; public uint Attributes; }

        static void EnablePrivilege(string name)
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token)) throw new Win32Exception();
            try
            {
                if (!LookupPrivilegeValue(null, name, out var luid)) throw new Win32Exception();
                var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
                if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) || Marshal.GetLastWin32Error() != 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"{name} isn't available");
            }
            finally { CloseHandle(token); }
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int RegLoadKey(IntPtr hKey, string lpSubKey, string lpFile);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int RegUnLoadKey(IntPtr hKey, string lpSubKey);

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CloseHandle(IntPtr handle);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool LookupPrivilegeValue(string? system, string name, out long luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool AdjustTokenPrivileges(IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, ref TOKEN_PRIVILEGES state,
            uint length, IntPtr previous, IntPtr returnLength);
    }
}
