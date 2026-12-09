using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using KidsCtrl.Agent.Core;
using KidsCtrl.Shared;

namespace KidsCtrl.Agent;

/// <summary>What the guard enforces right now. Replaced as a whole when a new policy arrives.</summary>
public sealed class GuardPolicy(Policy policy, ProgramMatcher matcher, bool audit)
{
    public Policy Policy { get; } = policy;
    public ProgramMatcher Matcher { get; } = matcher;
    public bool Audit { get; } = audit;
    public bool HasPackageRules { get; } = matcher.HasPackageRules;
    /// <summary>The guard then reads each process's parents (<see cref="ProcessTree"/>).</summary>
    public bool NeedsAncestors { get; } = matcher.NeedsAncestors;
}

/// <summary>
/// A process the guard closed, failed to close, or (audit mode) would have closed, or a child's program that started and
/// runs (<see cref="IGuardSink.Started"/>).
/// </summary>
public sealed class GuardHit
{
    public required ProgramFacts Facts { get; init; }
    public required Decision Decision { get; init; }
    /// <summary>"start event", "poll", "already running", "re-check +150 ms", "policy change" or "downtime".</summary>
    public required string Source { get; init; }
    public bool Audit { get; init; }
    public bool Killed { get; init; }
    /// <summary>It ended before it could be closed, so it ran. For the log only.</summary>
    public bool Exited { get; init; }
    public string? Error { get; init; }
    /// <summary>UTC, if it could be read before it was closed.</summary>
    public DateTime? Created { get; init; }
    /// <summary>From noticing the process to finishing with it.</summary>
    public double HandlingMs { get; init; }
    /// <summary>For packaged apps, so that the program can be started again after a parent allows it.</summary>
    public string? AppUserModelId { get; init; }
    /// <summary>The parent process (null when unreadable), for the log, the card, the event and a request.</summary>
    public ProgramFacts? Parent { get; init; }
    public string? CommandLine { get; init; }
    /// <summary>Its time-limit category is used up. Closed in audit mode too.</summary>
    public LimitAsk? Limit { get; init; }
}

/// <summary>The console (offline test mode) or the service (tray, server, log).</summary>
public interface IGuardSink
{
    void OnHit(GuardHit hit);
    /// <summary>Once per new process start, allowed or blocked, so that the host can spot new programs.</summary>
    void OnStart(ProgramFacts facts, Decision decision) { }
    /// <summary>Every allowed process start, only when the guard runs verbose.</summary>
    void Verbose(string message);
    /// <summary>Something that can keep the guard from closing a program, for the log.</summary>
    void Problem(string message) { }
    /// <summary>Whether <see cref="Started"/> is wanted. Reading a start's details costs a little.</summary>
    bool LogsStarts => false;
    /// <summary>A child's program started and runs. <paramref name="why"/>: the rule, an allowance or an install.</summary>
    void Started(GuardHit start, string why) { }
    /// <summary>
    /// A parent-allowed program started (<paramref name="allowedBy"/>: "rule", "temporary", "password" or "built-in"). An
    /// installer among them starts an install whose new programs are allowed too.
    /// </summary>
    void ParentAllowed(ProgramFacts facts, string allowedBy, TemporaryAllows.Allowance? allowance) { }
    /// <summary>A program the rules would close ran as part of an allowed install or Windows Installer's work. For the log.</summary>
    void PartOfInstall(ProgramFacts facts, string why) { }
}

/// <summary>Why a program the rules would close runs anyway: part of an allowed install, or of Windows Installer's work.</summary>
/// <param name="Helper">
/// Windows Installer ran it from a folder without installed programs (a custom action's copy in Temp). It is not recorded
/// as a program, or the parent would see it as new.
/// </param>
public sealed record InstallStep(string Why, bool Helper = false);

/// <summary>
/// Reactive enforcement: subscribes to process-start events (WMI Win32_ProcessStartTrace, ETW-backed) and ends anything
/// the policy blocks. Works on every Windows edition, but the process starts briefly before it is killed.
/// <paramref name="fileFacts"/>: a program file's facts for the rules (from agent.db).
/// <paramref name="downtime"/>: downtime locks the PC now. The children's Task Manager is then closed, in audit mode too,
/// because it is the way from the downtime screen (Ctrl+Alt+Del) back to the desktop.
/// <paramref name="allowed"/>: what is allowed "until downtime" without a rule, and what it starts.
/// <paramref name="installing"/>: why a program is part of an allowed install or Windows Installer's work, or null.
/// <paramref name="limit"/>: the used-up time-limit category that closes an allowed program (audit mode too), or null.
/// </summary>
public sealed class ProcessGuard(Func<GuardPolicy?> current, IGuardSink sink, Func<string, FileFacts> fileFacts, bool verbose = false,
    Func<bool>? downtime = null, AllowedProcesses? allowed = null, Func<ProgramFacts, Decision, int?, InstallStep?>? installing = null,
    Func<ProgramFacts, LimitAsk?>? limit = null) : IDisposable
{
    const int ERROR_INVALID_PARAMETER = 87;
    /// <summary>The <see cref="Decision.BuiltIn"/> of a downtime decision, so that the host can tell it apart.</summary>
    public const string DowntimeLabel = "Task Manager (downtime)";
    /// <summary>The start of a time-limit close's <see cref="Decision.BuiltIn"/>, followed by the category's name.</summary>
    public const string LimitLabel = "time limit: ";
    static readonly string[] ClosedInDowntime = ["taskmgr.exe"];

    /// <summary>
    /// The backstop for a start that Windows did not report, and for what stops being allowed while it runs. What it closes
    /// is logged as a warning. A sweep takes about 30 ms (20 ms CPU) for ~180 processes on a 2-CPU PC (kidsctrl-agent
    /// bench). Longer is cheaper, but a missed start runs up to this long.
    /// </summary>
    public static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(33);

    ManagementEventWatcher? _watcher;
    volatile bool _listening;
    Timer? _timer;
    int _kills;
    int _sweeping;
    readonly ProcessTree _tree = new(fileFacts);
    string? _sweepAgain;   // what asked for a sweep while one ran (it runs next)
    /// <summary>Process ID -> done, so that a start can wait for its parent's (<see cref="ParentWait"/>).</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource> _deciding = new();
    /// <summary>
    /// How long a program that would be closed waits for its parent's start to be decided. An allowed installer begins
    /// its install then, so what it started runs with it. Starts are handled in parallel, and a big installer takes longer
    /// to look at than its first helper (vcredist's 14 MB bundle starts its 0.7 MB Temp copy at once).
    /// </summary>
    static readonly TimeSpan ParentWait = TimeSpan.FromSeconds(3);

    public int Kills => _kills;

    public void Start()
    {
        // Enabling SeDebugPrivilege (as Task Manager does) lets the guard inspect and close other users' processes.
        try { Process.EnterDebugMode(); }
        catch (Exception ex) { sink.Problem("Could not enable SeDebugPrivilege, so other accounts' programs may not be closed: " + ex.Message); }

        // 1. Sweep processes that are already running.
        Sweep("already running", quiet: false);

        // 2. Subscribe to new process starts.
        Listen();

        // 3. The sweep, which also subscribes again if Windows stopped reporting starts.
        _timer = new Timer(_ => Poll(), null, SweepInterval, SweepInterval);
    }

    void Poll()
    {
        if (!_listening)
            try { Listen(); sink.Problem("Windows reports process starts again"); }
            catch (Exception ex) { sink.Problem($"Listening for process starts failed ({ex.Message}); trying again at the next sweep"); }
        Sweep("poll", quiet: true);
    }

    /// <summary>
    /// When Windows ends the subscription (WMI restarted, too many events queued), the next sweep subscribes again.
    /// </summary>
    void Listen()
    {
        var watcher = new ManagementEventWatcher(new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace"));
        watcher.Stopped += (_, e) =>
        {
            if (_watcher != watcher) return;   // Dispose stopped it
            _listening = false;
            sink.Problem($"Windows stopped reporting process starts ({e.Status}); until they are back, only the sweep every {SweepInterval.TotalSeconds:0} s closes programs");
        };
        watcher.EventArrived += (_, e) =>
        {
            var t0 = Stopwatch.GetTimestamp();
            int pid;
            int? parent = null;
            long created;
            string name;
            try
            {
                pid = Convert.ToInt32(e.NewEvent["ProcessID"]);
                name = e.NewEvent["ProcessName"]?.ToString() ?? "?";
                try { parent = Convert.ToInt32(e.NewEvent["ParentProcessID"]); } catch { }
                try { created = Convert.ToInt64(e.NewEvent["TIME_CREATED"]); } catch { created = DateTime.UtcNow.ToFileTimeUtc(); }
            }
            catch { return; }
            // First: a process started by a program allowed until downtime is tracked while it still runs.
            if (allowed != null) Guarded(() => allowed.Started(pid, parent, created));
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _deciding[pid] = done;   // here, not on the pool thread: a parent's start is reported before its children's
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { Guarded(() => Handle(pid, name, "start event", t0, parentPid: parent)); }
                finally { _deciding.TryRemove(new(pid, done)); done.SetResult(); }
            });
        };
        var old = _watcher;
        _watcher = watcher;
        old?.Dispose();
        watcher.Start();
        _listening = true;
    }

    /// <summary>
    /// For example after a policy change blocked more programs. Sweeps do not overlap: a request during one runs once more
    /// when it finishes, so that a policy change is never skipped.
    /// </summary>
    public void Sweep(string source, bool quiet)
    {
        if (Interlocked.Exchange(ref _sweeping, 1) == 1) { Volatile.Write(ref _sweepAgain, source); return; }
        try
        {
            _sweepAgain = null;
            for (string? next = source; next != null; next = Interlocked.Exchange(ref _sweepAgain, null))
            {
                var running = new HashSet<int>();
                foreach (var p in Process.GetProcesses())
                    using (p)
                    {
                        running.Add(p.Id);
                        Guarded(() => Handle(p.Id, p.ProcessName, next, Stopwatch.GetTimestamp(), quiet));
                    }
                _tree.Keep(running);
                quiet = true;
            }
        }
        finally { Volatile.Write(ref _sweeping, 0); }
    }

    // An exception on a thread-pool thread would end the whole service, so log it. A process that exited (or cannot be
    // opened) meanwhile is normal. Anything else goes in the parents' log.
    void Guarded(Action handle)
    {
        try { handle(); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception) { sink.Verbose("[guard] " + ex.Message); }
        catch (Exception ex) { sink.Problem($"checking a process failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
        var watcher = _watcher;
        _watcher = null;
        try { watcher?.Stop(); } catch { }
        watcher?.Dispose();
    }

    void Handle(int pid, string name, string source, long t0, bool quiet = false, int? parentPid = null)
    {
        var state = current();
        if (state is null) return;
        if (pid <= 4 || pid == Environment.ProcessId) return;
        ProgramFacts facts;
        try { facts = ProcessInspector.Get(pid); }
        catch (Exception ex) { if (verbose) sink.Verbose($"[guard] pid {pid} {name}: cannot inspect: {ex.Message}"); return; }

        // Windows Installer opening an .msi: unless a rule blocks Windows Installer itself, the package is the program the
        // rules decide, and closing msiexec stops it.
        if (facts.ImagePath is { } image && MsiPackages.IsWindowsInstaller(image) && state.Matcher.AppliesToUser(facts.UserSid)
            && !state.Matcher.Evaluate(facts, () => fileFacts(image)).Block && MsiPackages.PackageOf(pid, image) is { } package)
            facts = new ProgramFacts { Pid = facts.Pid, ImagePath = package, UserSid = facts.UserSid, UserName = facts.UserName, SessionId = facts.SessionId };

        // For AllowChildren rules: read the parents now, while they still run.
        if (state.NeedsAncestors)
        {
            var self = facts;
            self.Ancestors = new Lazy<IReadOnlyList<ProgramAncestor>>(() => _tree.Above(self, parentPid));
            if (source == "start event") _ = self.Ancestors.Value;
        }

        bool downtimeClose = facts.ImagePath != null && downtime?.Invoke() == true && state.Matcher.AppliesToUser(facts.UserSid)
            && ClosedInDowntime.Contains(WinPath.FileName(facts.ImagePath), StringComparer.OrdinalIgnoreCase);
        var d = downtimeClose
            ? new Decision(true, null, "Task Manager is closed for children during downtime", DecisionLevel.Utility, [], DowntimeLabel)
            : state.Matcher.Evaluate(facts, () => fileFacts(facts.ImagePath!));
        // An allowed program in a time-limit category whose time is used up today.
        var timeLimit = !d.Block && facts.ImagePath != null && limit != null && state.Matcher.AppliesToUser(facts.UserSid) ? limit(facts) : null;
        if (timeLimit != null)
            d = new Decision(true, null, $"Time limit reached for {timeLimit.Name} today", DecisionLevel.Utility, [], LimitLabel + timeLimit.Name);
        bool forced = downtimeClose || timeLimit != null;
        if (quiet && !d.Block) return; // the poll only reports what the event stream missed

        // Allowed "until downtime", or started by such a program.
        string? allowedWhy = null;
        TemporaryAllows.Allowance? own = null;
        bool allowedNow = false;
        InstallStep? step = null;
        void Exceptions()
        {
            allowedNow = d.Block && !forced && allowed != null && allowed.Allows(facts, d, parentPid, out allowedWhy, out own);
            // Part of an allowed install, or of Windows Installer removing or repairing an installed program.
            step = d.Block && !forced && !allowedNow ? installing?.Invoke(facts, d, parentPid) : null;
        }
        Exceptions();
        if (d.Block && !forced && !allowedNow && step is null && source == "start event" && parentPid is int pp
            && _deciding.TryGetValue(pp, out var parentDecided) && parentDecided.Task.Wait(ParentWait))
            Exceptions();
        // Every start is recorded so that the host spots new programs, except a Windows Installer helper from Temp.
        if (source == "start event" && facts.ImagePath != null && step?.Helper != true) sink.OnStart(facts, d);
        // The debugging log at "everything": every child program that runs, and why it can.
        if (source == "start event" && facts.ImagePath != null && state.Matcher.AppliesToUser(facts.UserSid) && (!d.Block || allowedNow || step != null) && sink.LogsStarts)
            sink.Started(new GuardHit { Facts = facts, Decision = d, Source = source, Parent = ParentOf(facts, parentPid), CommandLine = Native.ProcessCommandLine(pid) },
                allowedNow ? $"it is {allowedWhy}" : step != null ? $"it is {step.Why}" : d.Reason);

        // Package rules exist and the package identity was not readable yet: look again soon instead of waiting for the sweep.
        if (!d.Block && source == "start event" && state.HasPackageRules && facts.PackageFamilyName is null && facts.ImagePath != null)
        {
            foreach (var delay in new[] { 150, 600 })
                _ = Task.Delay(delay).ContinueWith(_ => Guarded(() => Handle(pid, name, $"re-check +{delay} ms", Stopwatch.GetTimestamp(), quiet: true)));
        }

        if (allowedNow)
        {
            if (verbose) sink.Verbose($"[guard] pid={pid} {facts.ImagePath} would be closed ({d.Reason}), but it is {allowedWhy}");
            if (own != null && source == "start event") sink.ParentAllowed(facts, own.By == TemporaryAllows.ByPassword ? "password" : "temporary", own);
            return;
        }
        if (step != null)
        {
            sink.Verbose($"[guard] pid={pid} {facts.ImagePath} would be closed ({d.Reason}), but it is {step.Why}");
            if (source != "poll") sink.PartOfInstall(facts, step.Why);
            return;
        }

        if (!d.Block)
        {
            if (source == "start event" && facts.ImagePath != null && (d.Rule?.Source is RuleSource.Parent or RuleSource.Request || d.StartsInstalls))
                sink.ParentAllowed(facts, d.StartsInstalls ? "built-in" : "rule", null);
            if (verbose && source != "already running")
                sink.Verbose($"[guard] start pid={pid} {facts.ImagePath ?? name} user={facts.UserName} pkg={facts.PackageFamilyName ?? "-"}{(facts.PackageFromPath ? " (from folder)" : "")} -> allow ({d.Reason})");
            return;
        }

        var aumid = facts.PackageFamilyName != null ? ProcessInspector.AppUserModelId(pid) : null;
        if (state.Audit && !forced)
        {
            // Audit mode reports a process when it starts or at the first sweep, not on later sweeps. The agent folds
            // repeats into one event per program and day.
            if (source is not ("start event" or "already running")) return;
            Interlocked.Increment(ref _kills);
            sink.OnHit(new GuardHit
            {
                Facts = facts, Decision = d, Source = source, Audit = true, AppUserModelId = aumid,
                Parent = ParentOf(facts, parentPid), CommandLine = sink.LogsStarts ? Native.ProcessCommandLine(pid) : null,
            });
            return;
        }

        // For the log: read the parent process while it still runs.
        parentPid ??= Native.ParentProcessId(pid);
        var commandLine = Native.ProcessCommandLine(pid);

        bool killed = false, exited = false;
        string? err = null;
        DateTime? created = null;
        using (var h = Native.OpenProcess(Native.PROCESS_TERMINATE | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid))
        {
            if (h.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == ERROR_INVALID_PARAMETER) exited = true; // already gone
                else err = new System.ComponentModel.Win32Exception(error).Message;
            }
            else
            {
                if (Native.GetProcessTimes(h, out var c, out _, out _, out _)) created = DateTime.FromFileTimeUtc(c);
                killed = Native.TerminateProcess(h, 1);
                if (!killed)
                {
                    var error = Marshal.GetLastPInvokeError();
                    // Only a live process is a failure. A gone one exited by itself or another handler closed it.
                    if (Native.GetExitCodeProcess(h, out var code) && code != Native.STILL_ACTIVE) exited = true;
                    else err = new System.ComponentModel.Win32Exception(error).Message;
                }
            }
        }
        // The start event and a sweep can both reach a process. A gone process is reported once, by its start event,
        // because it most likely ran to its end before the guard got to it.
        if (exited && source != "start event") return;
        if (killed) Interlocked.Increment(ref _kills);
        if (source == "poll")
            sink.Problem($"the sweep {(killed ? "closed" : "couldn't close")} {facts.ImagePath} (process {pid}) for {facts.UserName}, " +
                         $"which wasn't closed when it started (Windows didn't report the start, or what allowed it ended): {d.Reason}");
        // Not Guarded's quiet "process went away": the program is closed, so a failure here loses its card and event.
        try
        {
            sink.OnHit(new GuardHit
            {
                Facts = facts, Decision = d, Source = source, Killed = killed, Exited = exited, Error = err, Created = created,
                HandlingMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds, AppUserModelId = aumid,
                Parent = ParentOf(facts, parentPid), CommandLine = commandLine, Limit = timeLimit,
            });
        }
        catch (Exception ex) { sink.Problem($"recording the close of {facts.ImagePath} failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>
    /// The parent process that the rules looked at (it can have quit since), else read now. Null if unknown.
    /// </summary>
    static ProgramFacts? ParentOf(ProgramFacts facts, int? parentPid)
    {
        if (facts.Ancestors is { IsValueCreated: true, Value: [var first, ..] }) return first.Facts;
        try { return (parentPid ?? Native.ParentProcessId(facts.Pid)) is int p and > 4 ? ProcessInspector.Get(p) : null; }
        catch { return null; }
    }
}
