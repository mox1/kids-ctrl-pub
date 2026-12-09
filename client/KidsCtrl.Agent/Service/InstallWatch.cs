using System.Collections.Concurrent;
using System.Runtime.Versioning;
using KidsCtrl.Agent.Core;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// Allowed installers and what they install (DESIGN.md §5, "What an allowed installer installs"). When a parent-allowed
/// program starts for a child and looks like an installer (<see cref="Installs.LooksLikeInstaller"/>,
/// <see cref="InstallerFrameworks"/>), an install begins:
///   - its process tree runs while the install lasts (<see cref="AllowedProcesses"/>), except what a parent's rule blocks;
///   - every install check, new programs are attributed (<see cref="Installs.Attribute"/>). The agent applies their
///     rules at once, offline too, and reports the install, which the server turns into policy rules;
///   - it is over when its tree has exited, 5 minutes after the installer itself exited (Steam keeps running after
///     SteamSetup), or after 2 hours.
/// Installs are kept in agent.db. One interrupted by a service restart ends at the next start. Windows Installer removing
/// or repairing a program needs no install (<see cref="Allows"/>).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class InstallWatch(AgentEngine engine, AgentStore store, InventoryItems items, AllowedProcesses allowed,
    Func<string?, ProgramMatcher?> matcherWithout, Action rulesChanged, ILogger log)
{
    static readonly TimeSpan MaxLength = TimeSpan.FromHours(2), AfterInstaller = TimeSpan.FromMinutes(5);
    /// <summary>A little before its installer was seen to start, because the start event can be late.</summary>
    static readonly TimeSpan StartSlack = TimeSpan.FromSeconds(5);

    sealed class Session(LocalInstall install, TemporaryAllows.Allowance allowance, bool ownAllowance, SafeProcessHandle? root)
    {
        public LocalInstall Install { get; } = install;
        public TemporaryAllows.Allowance Allowance { get; } = allowance;
    /// <summary>Made for the install (a rule allowed the installer), so it ends with the install.</summary>
        public bool OwnAllowance { get; } = ownAllowance;
        public SafeProcessHandle? Root { get; } = root;
        public DateTimeOffset? RootExited { get; set; }
    /// <summary>Programs in the install's process tree.</summary>
        public ConcurrentDictionary<string, byte> Ran { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    readonly ConcurrentDictionary<string, Session> _open = new(StringComparer.Ordinal);
    readonly object _lock = new();

    /// <summary>Null when none runs.</summary>
    public DateTimeOffset? Since => _open.Values is { Count: > 0 } open ? open.Min(s => s.Install.Report.Started) : null;

    /// <summary>
    /// If it is an installer, an install begins. <paramref name="allowance"/>: its "until downtime" allowance, if that allowed it.
    /// </summary>
    public void ParentAllowed(ProgramFacts facts, string allowedBy, TemporaryAllows.Allowance? allowance)
    {
        if (facts.ImagePath is not string path || !engine.Registered || !ProgramMatcher.IsUserAccount(facts.UserSid)) return;
        try { Start(facts, path, allowedBy, allowance); }
        catch (Exception ex) { log.LogWarning("Starting the install of {Path} failed: {Error}", path, ex.Message); }
    }

    void Start(ProgramFacts facts, string path, string allowedBy, TemporaryAllows.Allowance? allowance)
    {
        // Windows Installer itself is never the installer: the package it opens is, and a rule on msiexec.exe must not make
        // every package an install.
        if (MsiPackages.IsWindowsInstaller(path)) return;
        var item = items.Describe(path, "launch");
        if (item is null) return;
        // The name first, because it is free. The file's markers only when the name does not say.
        string? framework = null;
        if (!Installs.LooksLikeInstaller(item) && (framework = InstallerFrameworks.Detect(path, item)) is null) return;
        Session? session;
        lock (_lock)
        {
            // The same installer again while its install runs is part of that install.
            session = _open.Values.FirstOrDefault(s => string.Equals(s.Install.Report.Installer.Path, item.Path, StringComparison.OrdinalIgnoreCase)
                                                       && string.Equals(s.Install.Report.UserSid, facts.UserSid, StringComparison.OrdinalIgnoreCase));
            if (session != null)
            {
                allowed.Track(facts.Pid, session.Allowance);
                return;
            }
            var now = DateTimeOffset.UtcNow;
            bool own = false;
            // A rule-allowed program gets an allowance for its tree while the install lasts. One allowed until downtime has
            // one already, and keeps it after the install.
            allowance ??= engine.Allows.Find(item.Path, facts.UserSid, item.Size, item.Modified);
            if (allowance is null)
            {
                allowance = new TemporaryAllows.Allowance(item.Path, facts.UserSid, item.Size > 0 ? item.Size : null, item.Modified, now,
                    now + MaxLength, null, TemporaryAllows.ByInstall);
                engine.Allows.Add(allowance);
                own = true;
            }
            var root = Native.OpenProcess(Native.SYNCHRONIZE | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, facts.Pid);
            if (root.IsInvalid) { root.Dispose(); root = null; }
            var install = new LocalInstall
            {
                Report = new InstallReport
                {
                    Id = Guid.NewGuid().ToString("N"), Installer = item, Name = Installs.NameOf(item), UserSid = facts.UserSid,
                    UserName = facts.UserName, AllowedBy = allowedBy, Started = now - StartSlack,
                },
            };
            session = new Session(install, allowance, own, root);
            allowed.Track(facts.Pid, allowance);
            store.SaveInstall(install); // kept on the PC only until it has installed something
            _open[install.Report.Id] = session;
        }
        framework ??= InstallerFrameworks.Detect(path, item);
        var detected = framework is null ? "Installer detected by its name" : $"{framework} installer detected";
        log.LogInformation("{Detected}: {Path} for {User}", detected, item.Path, facts.UserName);
        engine.Enqueue(new AgentEvent
        {
            Type = EventTypes.InstallerDetected, Path = item.Path, DisplayName = item.Title, Publisher = item.Signer?.DisplayName ?? item.CompanyName,
            UserSid = facts.UserSid, UserName = facts.UserName, Message = detected,
        });
        log.LogInformation("Install started: {Path} for {User} (allowed by {By}); what it installs will be allowed too", item.Path, facts.UserName, allowedBy);
    }

    /// <summary>
    /// The guard asks before it closes a program for the default or a utility switch. It runs anyway when the Windows
    /// Installer service runs it for the current transaction (event 1040), and that transaction either belongs to a running
    /// install's process tree (an .msi's custom actions), or names an installed product (Windows Installer removes, repairs
    /// or changes a program, with steps from its cached package). For an install, also (default only) a program in a new
    /// install folder that is admin-only or whose publisher signed the installer. Returns why, or null.
    /// </summary>
    public InstallStep? Allows(ProgramFacts p, Decision d, int? parentPid, Func<string, FileFacts> fileFacts)
    {
        if (p.ImagePath is not string path || d.Rule != null || d.Level is not (DecisionLevel.Default or DecisionLevel.Utility)) return null;
        var sessions = _open.Values.Where(s => string.Equals(s.Install.Report.UserSid, p.UserSid, StringComparison.OrdinalIgnoreCase)).ToList();
        try
        {
            if (WindowsInstallerAncestor(p.Pid, parentPid) && CurrentTransaction() is { } t)
            {
                // A copy in Temp is the transaction's helper, not a program the PC has.
                bool helper = !AppFolders.Of(path).RuleFolder;
                foreach (var s in sessions.Where(s => allowed.IsTracked(t.Client, s.Allowance)))
                {
                    s.Ran.TryAdd(path, 0);
                    allowed.Track(p.Pid, s.Allowance); // what it starts is the install's too
                    return new($"run by Windows Installer for the install of {s.Install.Report.Installer.FileName} (its transaction's client is process {t.Client})", helper);
                }
                if (t.ProductCode is { } code)
                    return new($"run by Windows Installer while it removes or repairs {MsiPackages.ProductName(code, p.UserSid) ?? "an installed program"} ({code})", helper);
            }
            if (sessions.Count == 0 || d.Level != DecisionLevel.Default) return null;
            var file = fileFacts(path);
            var signer = file.IsSigned ? file.Signer?.RuleValue() : null;
            // The install that made the folder: one with a running program first, then the latest (Installs.OwnerOf).
            foreach (var s in sessions.OrderByDescending(s => allowed.Running(s.Allowance) > 0).ThenByDescending(s => s.Install.Report.Started))
            {
                if (Installs.NewFolder(path, s.Install.Report.Started, FolderCreated) is not { } made) continue;
                bool adminOnly = WinPath.IsAdminOnlyFolder(made.Folder);
                var installerSigner = s.Install.Report.Installer.ToFileFacts().Signer?.RuleValue();
                if (!adminOnly && (signer is null || !string.Equals(signer, installerSigner, StringComparison.OrdinalIgnoreCase))) break;
                s.Ran.TryAdd(path, 0);
                allowed.Track(p.Pid, s.Allowance);
                return new($"in {made.Folder}, which the install of {s.Install.Report.Installer.FileName} created");
            }
        }
        catch (Exception ex) { log.LogWarning("Checking {Path} against Windows Installer's work and the running installs failed: {Error}", path, ex.Message); }
        return null;
    }

    /// <summary>Up to 4 parents up: msiexec.exe in Windows' folders, started by services.exe.</summary>
    static bool WindowsInstallerAncestor(int pid, int? parentPid)
    {
        int? next = parentPid ?? Native.ParentProcessId(pid);
        for (int depth = 0; depth < 4 && next is int pp && pp > 4; depth++)
        {
            var image = ProcessInspector.Get(pp).ImagePath;
            if (image != null && IsWindowsFile(image, "msiexec.exe") && Native.ParentProcessId(pp) is int grand
                && ProcessInspector.Get(grand).ImagePath is { } g && IsWindowsFile(g, "services.exe"))
                return true;
            next = Native.ParentProcessId(pp);
        }
        return false;
    }

    static bool IsWindowsFile(string path, string name) =>
        WinPath.FileName(path).Equals(name, StringComparison.OrdinalIgnoreCase)
        && (WinPath.IsUnder(path, Environment.SystemDirectory) || WinPath.IsUnder(path, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64")));

    /// <summary>
    /// From events 1040 (begin) and 1042 (end) in the Application log. Windows Installer runs one transaction at a time.
    /// Null when the newest of the two is an end, or the log cannot be read.
    /// </summary>
    static Installs.MsiTransaction? CurrentTransaction()
    {
        var query = new System.Diagnostics.Eventing.Reader.EventLogQuery("Application", System.Diagnostics.Eventing.Reader.PathType.LogName,
            "*[System[Provider[@Name='MsiInstaller'] and (EventID=1040 or EventID=1042)]]") { ReverseDirection = true };
        using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(query);
        using var newest = reader.ReadEvent();
        if (newest is null || newest.Id != 1040) return null;
        if (DateTime.Now - (newest.TimeCreated ?? DateTime.MinValue) > TimeSpan.FromHours(2)) return null;
        return Installs.TransactionOf(newest.Properties.Select(x => x.Value?.ToString()).ToList());
    }

    /// <summary>Noted for its install.</summary>
    public void RanUnder(TemporaryAllows.Allowance a, string path)
    {
        foreach (var s in _open.Values)
            if (s.Allowance == a) s.Ran.TryAdd(path, 0);
    }

    /// <summary>
    /// After each install check's scan: what the running installs brought, and which are over. Returns whether any rules
    /// changed. The caller reports the inventory after this, so that the server knows which new programs came with an install.
    /// </summary>
    public bool Check()
    {
        bool changed = false;
        var now = DateTimeOffset.UtcNow;
        foreach (var s in _open.Values.ToList())
        {
            try
            {
                bool running = allowed.Running(s.Allowance) > 0;
                if (s.RootExited is null && (s.Root is null || Native.HasExited(s.Root))) s.RootExited = now;
                bool over = now - s.Install.Report.Started >= MaxLength
                            || s.RootExited is { } exited && (!running || now - exited >= AfterInstaller);
                changed |= Update(s.Install, s.Ran, over ? now : null);
                if (over) End(s);
            }
            catch (Exception ex) { log.LogWarning("Checking the install of {Path} failed: {Error}", s.Install.Report.Installer.Path, ex.Message); }
        }
        return changed;
    }

    /// <summary>At start: installs interrupted by a restart end now, with what they brought.</summary>
    public void FinishInterrupted()
    {
        foreach (var install in store.Installs().Where(i => !i.Ended))
        {
            try
            {
                Update(install, new ConcurrentDictionary<string, byte>(), DateTimeOffset.UtcNow);
                log.LogInformation("The install of {Path} was cut short by a restart of KidsCtrl; it brought {Count} programs", install.Report.Installer.Path, install.Report.Programs.Count);
            }
            catch (Exception ex) { log.LogWarning("Finishing the install of {Path} failed: {Error}", install.Report.Installer.Path, ex.Message); }
        }
    }

    void End(Session s)
    {
        _open.TryRemove(s.Install.Report.Id, out _);
        if (s.OwnAllowance) engine.Allows.Remove(s.Allowance);
        s.Root?.Dispose();
        var r = s.Install.Report;
        log.LogInformation("Install over: {Path} installed {Count} programs in {Folders}", r.Installer.Path, r.Programs.Count,
            r.Folders.Count == 0 ? "no new folder" : string.Join(", ", r.Folders));
    }

    /// <summary>Programs first seen since it began (<see cref="Installs.Attribute"/>). Reports changes.</summary>
    bool Update(LocalInstall install, ConcurrentDictionary<string, byte> ran, DateTimeOffset? ended)
    {
        var report = install.Report;
        // What decides a program without this install's own rules: the policy, and other installs not in it yet.
        var matcher = matcherWithout(report.Id);
        // Two installs at once: a new folder belongs to the one that made it, unless this one ran the program.
        var installs = Overlapping(report);
        var candidates = store.InventorySince(report.Started)
            .Select(item => (Item: item, New: Installs.NewFolder(item.Path, report.Started, FolderCreated)))
            .Select(x => new InstallCandidate(x.Item, x.New?.Created, ran.ContainsKey(x.Item.Path),
                matcher != null && matcher.Evaluate(x.Item.ToProgramFacts(report.UserSid), x.Item.ToFileFacts).Level != DecisionLevel.Default, x.New?.Folder))
            .Where(c => c.RanInInstall || c.FolderCreated is not { } created || installs.Count == 1 || Installs.OwnerOf(created, installs) == report.Id).ToList();
        var found = Installs.Attribute(report.Id, report.Installer, report.Started, candidates);
        // Once something is the install's, it stays, also after the rules allow it.
        var programs = report.Programs.Union(found.Programs, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        bool more = programs.Count != report.Programs.Count;
        if (!more && ended is null) return false;
        if (more)
        {
            var all = store.InventorySince(report.Started).Where(i => programs.Contains(i.Path, StringComparer.OrdinalIgnoreCase))
                .Select(i => new InstallCandidate(i, report.Started, true, false, Installs.NewFolder(i.Path, report.Started, FolderCreated)?.Folder));
            var rebuilt = Installs.Attribute(report.Id, report.Installer, report.Started, all);
            report.Programs = programs;
            report.Folders = rebuilt.Folders.Union(report.Folders, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            report.Rules = rebuilt.Rules;
        }
        report.Ended = ended;
        // An installer that installed nothing new (a repair, or closed) stays on the PC only.
        if (report.Programs.Count > 0 || install.Sent || install.Revision != null) engine.ReportInstall(install);
        else store.SaveInstall(install);
        if (more)
        {
            log.LogInformation("The install of {Path} brought {Count} programs so far, allowed by its rules: {Rules}", report.Installer.Path,
                report.Programs.Count, string.Join("; ", report.Rules.Select(r => r.ToString())));
            rulesChanged();
        }
        return more;
    }

    /// <summary>For <see cref="Installs.OwnerOf"/>, with whether a program of each still runs.</summary>
    List<Installs.Running> Overlapping(InstallReport report) =>
        store.Installs().Where(i => i.Report.Id == report.Id || i.Report.Ended is null || i.Report.Ended > report.Started)
            .Select(i => new Installs.Running(i.Report.Id, i.Report.Started,
                _open.TryGetValue(i.Report.Id, out var s) && allowed.Running(s.Allowance) > 0))
            .ToList();

    /// <summary>Null when it cannot be read.</summary>
    static DateTimeOffset? FolderCreated(string folder)
    {
        try { return Directory.Exists(folder) ? new DateTimeOffset(Directory.GetCreationTimeUtc(folder), TimeSpan.Zero) : null; }
        catch { return null; }
    }

    /// <summary>
    /// Tags each program with its install (the installer, what it installed, or a helper it unpacked into AppData or
    /// Temp), so that the server does not count them as new.
    /// </summary>
    public void Tag(IEnumerable<InventoryItem> programs)
    {
        var installs = store.Installs();
        if (installs.Count == 0) return;
        var byPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in _open.Values)
            foreach (var p in s.Ran.Keys) byPath[p] = s.Install.Report.Id;
        foreach (var i in installs)
        {
            byPath[i.Report.Installer.Path] = i.Report.Id;
            foreach (var p in i.Report.Programs) byPath[p] = i.Report.Id;
        }
        foreach (var p in programs) if (byPath.TryGetValue(p.Path, out var id)) p.InstallId = id;
    }
}
