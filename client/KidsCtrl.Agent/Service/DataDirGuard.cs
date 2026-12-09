using System.Security.AccessControl;
using System.Security.Principal;
using KidsCtrl.Agent.Core;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// Looks after C:\ProgramData\KidsCtrl with Windows permissions: SYSTEM full control, Administrators read only, nobody
/// else any access. This is proportionate protection for a family PC, not a defense against a determined administrator,
/// who can always take ownership. An administrator child account is supported with less protection (DESIGN.md §9).
///
/// Watchers notice the folder or agent.db being deleted, renamed, re-permissioned or given a new owner, and a check every
/// minute catches what they missed. Then the ACL and owner are re-applied, a missing database is written back from the
/// copy the service holds open, and a tamper event goes to the server. Other files (logs\) are ignored.
/// </summary>
public sealed class DataDirGuard(string dir, AgentStore store, ILogger log)
{
    FileSystemWatcher? _folderWatcher;
    FileSystemWatcher? _dbWatcher;
    Action<AgentEvent>? _onTamper;
    DateTimeOffset _lastRepair = DateTimeOffset.MinValue;
    Timer? _recheck;
    readonly object _lock = new();

    public string Dir { get; } = dir;

    static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>Creates the folder if needed.</summary>
    public static void Ensure(string dir)
    {
        Directory.CreateDirectory(dir);
        if (OperatingSystem.IsWindows()) ApplyAcl(dir);
    }

    static void ApplyAcl(string dir)
    {
        var info = new DirectoryInfo(dir);
        var security = new DirectorySecurity();
        // No inheritance from the parent, so that no other account slips in.
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(System);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(System, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        // Administrators can read, so a parent can inspect the folder, but not write. The child gets nothing.
        security.AddAccessRule(new FileSystemAccessRule(Admins, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    /// <summary>Exactly the protected ACL, and SYSTEM as the owner.</summary>
    public bool AclIsIntact()
    {
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            var security = new DirectoryInfo(Dir).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            if (!security.AreAccessRulesProtected) return false;
            // A new owner can rewrite the permissions at will (takeown is the first step of every ACL change).
            if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !owner.Equals(System)) return false;
            var rules = security.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
            bool onlyOurs = rules.All(r => r.IdentityReference.Equals(System) || r.IdentityReference.Equals(Admins));
            bool adminsReadOnly = rules.Where(r => r.IdentityReference.Equals(Admins))
                .All(r => r.AccessControlType == AccessControlType.Allow && (r.FileSystemRights & FileSystemRights.Write) == 0);
            bool systemFull = rules.Any(r => r.IdentityReference.Equals(System) && r.FileSystemRights.HasFlag(FileSystemRights.FullControl));
            return onlyOurs && adminsReadOnly && systemFull;
        }
        catch (Exception ex) { log.LogWarning("Could not read the data-folder ACL: {Error}", ex.Message); return false; }
    }

    public void StartWatching(Action<AgentEvent> onTamper)
    {
        if (!OperatingSystem.IsWindows()) return;
        _onTamper = onTamper;
        var parent = Directory.GetParent(Dir)?.FullName;
        if (parent is null) return;

        // The folder itself: watched from its parent, for this one name only.
        _folderWatcher = new FileSystemWatcher(parent, Path.GetFileName(Dir))
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.Security,
        };
        _folderWatcher.Deleted += (_, e) => OnChange("was deleted", e.FullPath);
        _folderWatcher.Renamed += (_, e) => OnChange("was renamed", e.OldFullPath);
        _folderWatcher.Changed += (_, e) => OnChange("had its permissions changed", e.FullPath);

        // agent.db and its -wal and -shm files.
        _dbWatcher = new FileSystemWatcher(Dir, "agent.db*")
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Security,
        };
        _dbWatcher.Deleted += (_, e) => OnChange("lost " + e.Name, e.FullPath);
        _dbWatcher.Renamed += (_, e) => OnChange("had " + e.OldName + " renamed", e.OldFullPath);
        _dbWatcher.Changed += (_, e) => OnChange("had the permissions of " + e.Name + " changed", e.FullPath);

        foreach (var w in new[] { _folderWatcher, _dbWatcher })
        {
            w.Error += (_, e) => log.LogWarning("Data-folder watcher error: {Error}", e.GetException().Message);
            w.EnableRaisingEvents = true;
        }
        log.LogInformation("Watching {Dir} for tampering", Dir);
    }

    void OnChange(string what, string path)
    {
        lock (_lock)
        {
            // Events right after a repair are mostly its own echo. A real change can come in the same burst (takeown, then
            // icacls a second later), so look again once it is quiet instead of dropping it.
            if (DateTimeOffset.UtcNow - _lastRepair < TimeSpan.FromSeconds(2))
            {
                _recheck ??= new Timer(_ => Recheck(what, path), null, TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
                return;
            }
            _lastRepair = DateTimeOffset.UtcNow;
        }
        log.LogWarning("Settings folder {What} ({Path}); repairing", what, path);
        var detail = Repair();
        _onTamper?.Invoke(new AgentEvent { Type = EventTypes.Tamper, Path = Dir, Message = $"The settings folder {what}. {detail}" });
    }

    void Recheck(string what, string path)
    {
        lock (_lock)
        {
            _recheck?.Dispose();
            _recheck = null;
        }
        if (!NeedsRepair()) return; // only the repair's own echo
        lock (_lock) _lastRepair = DateTimeOffset.MinValue;
        OnChange(what, path);
    }

    bool NeedsRepair() => !Directory.Exists(Dir) || !AclIsIntact() || !File.Exists(store.FilePath);

    /// <summary>
    /// A safety net for changes that the watchers missed (a watcher can overflow). One ACL read, so it runs every minute.
    /// </summary>
    public void CheckNow()
    {
        if (!OperatingSystem.IsWindows() || _onTamper is null) return;
        try { if (NeedsRepair()) OnChange("was found changed", Dir); }
        catch (Exception ex) { log.LogWarning("Checking the protected data folder failed: {Error}", ex.Message); }
    }

    /// <summary>The database comes from the copy the service keeps open.</summary>
    public string Repair()
    {
        var steps = new List<string>();
        try
        {
            if (!Directory.Exists(Dir)) { Directory.CreateDirectory(Dir); steps.Add("folder recreated"); }
            if (OperatingSystem.IsWindows() && !AclIsIntact()) { ApplyAcl(Dir); steps.Add("permissions restored"); }
            if (!File.Exists(store.FilePath))
            {
                // The open handle keeps the data after the file is deleted, so write it back out.
                store.BackupTo(store.FilePath);
                steps.Add("database rewritten");
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Repairing the data folder failed");
            return "Repair failed: " + ex.Message;
        }
        return steps.Count == 0 ? "Nothing needed repairing." : "Repaired: " + string.Join(", ", steps) + ".";
    }

    public void Stop()
    {
        lock (_lock)
        {
            _recheck?.Dispose();
            _recheck = null;
        }
        _folderWatcher?.Dispose();
        _dbWatcher?.Dispose();
        _folderWatcher = null;
        _dbWatcher = null;
    }
}
