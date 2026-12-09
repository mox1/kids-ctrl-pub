using System.Collections.Concurrent;
using KidsCtrl.Agent.Core;
using KidsCtrl.Shared;
using Microsoft.Win32.SafeHandles;

namespace KidsCtrl.Agent;

/// <summary>
/// The processes under an "until downtime" allowance (<see cref="TemporaryAllows"/>): the allowed program's own, and what
/// they start meanwhile, so that an installer's helpers work too. Programs that a parent's own rule blocks stay blocked.
/// Only the default and the utility switches give way.
/// A handle is held to every allowed process, so Windows cannot give its ID to another process while it is tracked.
/// Exited ones are kept for a minute (a launcher that starts the real installer and exits). While an allowance exists,
/// every start is noted, and a child of a tracked process is tracked at once, because some launchers exit within
/// milliseconds. A child of an untracked parent looks further up its ancestors.
/// Not covered: what the Windows Installer service starts for a package (its parent is the service).
/// </summary>
public sealed class AllowedProcesses(TemporaryAllows allows, Action<string>? log = null, Action<string>? debug = null) : IDisposable
{
    sealed record Entry(SafeProcessHandle Handle, int Pid, TemporaryAllows.Allowance Allowance)
    {
        public long ExitedMs;
    }

    static readonly TimeSpan KeepExited = TimeSpan.FromMinutes(1);
    const int MaxDepth = 8;
    readonly ConcurrentDictionary<int, Entry> _procs = new();
    /// <summary>Process ID -> its parent and start time (FILETIME, UTC), while an allowance exists.</summary>
    readonly ConcurrentDictionary<int, (int Parent, long Created)> _starts = new();
    static readonly long KeepStartsTicks = TimeSpan.FromMinutes(2).Ticks;

    /// <summary>
    /// The guard's start event, before the process is looked at. While an allowance exists: notes its parent, and tracks it
    /// at once when its parent is tracked or it is the allowed program itself.
    /// </summary>
    public void Started(int pid, int? parentPid, long created)
    {
        if (!allows.Any)
        {
            if (!_starts.IsEmpty) _starts.Clear();
            return;
        }
        if (parentPid is int parent)
        {
            _starts[pid] = (parent, created);
            if (_procs.TryGetValue(parent, out var e) && allows.Current().Contains(e.Allowance)) { Track(pid, e.Allowance); return; }
        }
        // The allowed program itself. A quick look at the path first, because most starts are not it.
        var facts = ProcessInspector.Get(pid);
        if (facts.ImagePath is string path && allows.Current().Any(a => string.Equals(WinPath.Normalize(a.Path), WinPath.Normalize(path), StringComparison.OrdinalIgnoreCase))
            && FindOwn(path, facts.UserSid) is { } own)
            Track(pid, own);
        if (_starts.Count > 5000)
            foreach (var (k, v) in _starts)
                if (created - v.Created > KeepStartsTicks) _starts.TryRemove(k, out _);
    }

    /// <summary>
    /// Whether a process that the rules would close can run under an allowance. <paramref name="parentPid"/>: from the
    /// start event, else looked up. <paramref name="why"/>: which allowance.
    /// </summary>
    public bool Allows(ProgramFacts p, Decision d, int? parentPid, out string why) => Allows(p, d, parentPid, out why, out _);

    /// <param name="own">The allowance is for this program itself, not for a parent process.</param>
    public bool Allows(ProgramFacts p, Decision d, int? parentPid, out string why, out TemporaryAllows.Allowance? own)
    {
        own = null;
        var allowed = AllowsCore(p, d, parentPid, out why, out var allowance, out bool itself);
        if (allowed && allowance != null)
        {
            if (itself) own = allowance;
            else if (p.ImagePath is { } path) AllowedUnder?.Invoke(allowance, path);
        }
        return allowed;
    }

    /// <summary>A process in an allowed program's tree ran.</summary>
    public event Action<TemporaryAllows.Allowance, string>? AllowedUnder;

    bool AllowsCore(ProgramFacts p, Decision d, int? parentPid, out string why, out TemporaryAllows.Allowance? allowance, out bool itself)
    {
        why = "";
        allowance = null;
        itself = false;
        if (!allows.Any) { Prune(all: _procs.Count > 0); return false; }
        Prune(all: false);
        if (p.ImagePath is not string path) return false;

        // Already known to run under an allowance.
        if (_procs.TryGetValue(p.Pid, out var known) && allows.Current().Contains(known.Allowance)
            && (known.Allowance.Path.Equals(path, StringComparison.OrdinalIgnoreCase) || d.Rule is null && d.Level is DecisionLevel.Default or DecisionLevel.Utility))
        {
            why = $"allowed until {known.Allowance.Until:u} by {known.Allowance.By} (with {WinPath.FileName(known.Allowance.Path)})";
            allowance = known.Allowance;
            itself = known.Allowance.Path.Equals(path, StringComparison.OrdinalIgnoreCase);
            return true;
        }

        // 1. The allowed program itself, the same file as when it was allowed.
        if (FindOwn(path, p.UserSid) is { } own)
        {
            Track(p.Pid, own);
            why = $"allowed until {own.Until:u} by {own.By}";
            allowance = own;
            itself = true;
            return true;
        }

        // 2. Started by an allowed process of the same account (directly or further up), unless a parent's own rule blocks it.
        if (d.Rule != null || d.Level is not (DecisionLevel.Default or DecisionLevel.Utility)) return false;
        var chain = new List<string>();
        if (Ancestor(p.Pid, parentPid, chain) is not { } a || !string.Equals(a.UserSid, p.UserSid, StringComparison.OrdinalIgnoreCase))
        {
            debug?.Invoke($"{path} (process {p.Pid}) isn't under an allowance; started by {(chain.Count == 0 ? "?" : string.Join(" <- ", chain))}");
            return false;
        }
        Track(p.Pid, a);
        allowance = a;
        why = $"started by {WinPath.FileName(a.Path)}, allowed until {a.Until:u} by {a.By}";
        log?.Invoke($"{path} (process {p.Pid}) runs under the allowance for {a.Path}: started by {string.Join(" <- ", chain)}");
        return true;
    }

    /// <summary>
    /// The allowance of the nearest ancestor under one. Each ancestor must be older than the process below it, so a reused
    /// process ID does not count.
    /// </summary>
    TemporaryAllows.Allowance? Ancestor(int pid, int? parentPid, List<string> chain)
    {
        var current = allows.Current();
        long? childCreated = Created(pid);
        int? next = parentPid ?? Native.ParentProcessId(pid);
        for (int depth = 0; depth < MaxDepth && next is int pp && pp > 4; depth++)
        {
            if (_procs.TryGetValue(pp, out var e))
            {
                chain.Add($"{pp} {WinPath.FileName(e.Allowance.Path)} (allowed)");
                return current.Contains(e.Allowance) ? e.Allowance : null;
            }
            var created = Created(pp);
            if (created is null)
            {
                // Exited already (a launcher that quit): use its start note, if recent. Start events can arrive late and out
                // of order, so give the parent's a moment.
                (int Parent, long Created) started = default;
                bool known = false;
                for (int wait = 0; wait < 10 && !(known = _starts.TryGetValue(pp, out started)); wait++) Thread.Sleep(50);
                if (!known || childCreated is { } c0 && started.Created > c0)
                {
                    chain.Add($"{pp} (gone)");
                    return null;
                }
                chain.Add($"{pp} (exited)");
                childCreated = started.Created;
                next = started.Parent;
                continue;
            }
            if (childCreated is { } c && created > c)   // the ID belongs to a newer process now
            {
                chain.Add($"{pp} (newer)");
                return null;
            }
            var facts = ProcessInspector.Get(pp);
            chain.Add($"{pp} {(facts.ImagePath is { } ip ? WinPath.FileName(ip) : "?")}");
            if (facts.ImagePath is string path && FindOwn(path, facts.UserSid) is { } own)
            {
                Track(pp, own);
                return own;
            }
            childCreated = created;
            next = Native.ParentProcessId(pp);
        }
        return null;
    }

    TemporaryAllows.Allowance? FindOwn(string path, string? userSid)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? allows.Find(path, userSid, fi.Length, new DateTimeOffset(fi.LastWriteTimeUtc)) : null;
        }
        catch { return null; }
    }

    static long? Created(int pid) => Native.ProcessCreated(pid);

    /// <summary>Runs, or ran in the last minute, under <paramref name="a"/>.</summary>
    public bool IsTracked(int pid, TemporaryAllows.Allowance a) => _procs.TryGetValue(pid, out var e) && e.Allowance == a;

    /// <summary>The allowed program and what it started that are still alive.</summary>
    public int Running(TemporaryAllows.Allowance a) => _procs.Values.Count(e => e.Allowance == a && !Native.HasExited(e.Handle));

    /// <summary>From now on, for example an installer allowed by a rule as it starts.</summary>
    public void Track(int pid, TemporaryAllows.Allowance a)
    {
        if (_procs.ContainsKey(pid)) return;
        var h = Native.OpenProcess(Native.SYNCHRONIZE | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h.IsInvalid) { h.Dispose(); return; }
        if (!_procs.TryAdd(pid, new Entry(h, pid, a))) h.Dispose();
    }

    /// <summary>Processes that exited a while ago, or (<paramref name="all"/>) everything once no allowance is left.</summary>
    void Prune(bool all)
    {
        var now = Environment.TickCount64;
        foreach (var (pid, e) in _procs)
        {
            bool drop = all;
            if (!drop && Native.HasExited(e.Handle))
            {
                if (e.ExitedMs == 0) e.ExitedMs = now;
                drop = now - e.ExitedMs > KeepExited.TotalMilliseconds;
            }
            if (drop && _procs.TryRemove(new(pid, e))) e.Handle.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var e in _procs.Values) e.Handle.Dispose();
        _procs.Clear();
        _starts.Clear();
    }
}
