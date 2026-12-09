using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using KidsCtrl.Agent.Core;
using KidsCtrl.Shared;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;

namespace KidsCtrl.Agent.Service;

/// <summary>
/// The KidsCtrl service (LocalSystem). It ties together the parts that must live in one SYSTEM process:
///   - AgentEngine: server link, policy sync, outbox, requests
///   - ProcessGuard: closes blocked programs, or logs would-blocks in audit mode
///   - InventoryScanner: full scans, and the install check every minute
///   - DataDirGuard: the protected settings folder and tamper watch
///   - TrayBroker and TrayKeeper: block cards and setup in each session, and a tray in every session
///   - UsageClock, DowntimeClock, InstallWatch, SiteChecker and the children's web activity
///   - its own upkeep: the record of each run, its start type and the watchdog task (<see cref="Watchdog"/>)
/// agent.db (<see cref="AgentStore"/>) is its only store and its only cache.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ServiceHost : BackgroundService, IAgentHost, IGuardSink, ITrayHost
{
    public const string ServiceName = "KidsCtrlAgent";
    const string LastFullScanKey = "last_full_scan";
    /// <summary>The provisioned Store packages (JSON list), and whether the server has the current list.</summary>
    const string WindowsPackagesKey = "windows_packages", WindowsPackagesSentKey = "windows_packages_sent";

    readonly ILogger<ServiceHost> _log;
    readonly AgentStore _store;
    readonly DataDirGuard _dataGuard;
    readonly AgentEngine _engine;
    readonly TrayBroker _tray;
    readonly TrayKeeper _keeper;
    readonly AllowedProcesses _allowed;
    readonly ProcessGuard _guard;
    readonly InventoryItems _items;
    readonly InventoryScanner _scanner;
    readonly UsageClock _usage;
    readonly DowntimeClock _downtime;
    readonly LimitClock _limits;
    /// <summary>When each session last got a limit card for a category, so that a game's helpers get none.</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<(uint Session, string Category), DateTimeOffset> _limitCards = new();
    readonly FamilyClock _clock;
    readonly FirefoxInstaller _firefox;
    /// <summary>
    /// The guard applies "Block non-Firefox browsers" only while Firefox is installed. Checked at start, every
    /// <see cref="FirefoxCheckMinutes"/>, and when KidsCtrl's own Firefox install ends.
    /// </summary>
    volatile bool _firefoxInstalled = FirefoxInstaller.Installed();
    readonly InstallWatch _installs;
    readonly SiteChecker _sites;
    readonly AiSiteChecker _aiSites;
    readonly UserPolicies _userPolicies;
    readonly ILoggerFactory _loggers;
    readonly ServerLog _serverLog;
    readonly string _installDir;
    readonly SemaphoreSlim _scanLock = new(1, 1);

    volatile GuardPolicy? _guardPolicy;
    /// <summary>As the server sent it. While KidsCtrl is turned off, the guard has its lifted copy.</summary>
    volatile Policy? _serverPolicy;
    /// <summary>Applies the policy again when a "turn off" ends.</summary>
    Timer? _offTimer;
    bool _wasOff;
    volatile IReadOnlyCollection<string> _windowsPackages = [];
    bool? _appliedAiChat;            // null at start: the first policy sets the AI-Chat shortcut once
    (bool AiChat, bool Firefox)? _appliedPins;   // the taskbar's KidsCtrl pins as last set (null at start: set once)
    string _appliedBrowserHash = ""; // not kept on purpose: the first policy load rewrites removed keys
    volatile bool _scanning;
    int _fullScanQueued;   // 1 from a full-scan request until that scan ends
    long _scanStartedMs;   // Unix ms when the running full scan started, 0 when none runs
    static readonly TimeSpan ScanProgressEvery = TimeSpan.FromSeconds(15);
    /// <summary>Days kept once the server has them. A week's limits need seven.</summary>
    const int UsageDaysKept = 35;
    CancellationTokenSource? _stopping;

    /// <summary>Set once the watchdog task was seen, so that finding it gone later is someone's doing.</summary>
    const string WatchdogSeenKey = "watchdog_task_seen";
    /// <summary>"0.8.1 2026-10-15T…Z": the version Firefox must install, and since when (<see cref="NoteFirefoxExtension"/>).</summary>
    const string FirefoxExtensionKey = "firefox_extension";
    sealed record ForcedExtension(string Version, DateTimeOffset Since);
    volatile ForcedExtension? _firefoxExtension;
    ServiceRun _run = new();
    int _upkeepTicks;
    const int FirefoxCheckMinutes = 30;
    // A stop that KidsCtrl itself announced (its update or uninstall), and until when that counts.
    string? _expectedStop;
    DateTimeOffset _expectedStopUntil;

    public ServiceHost(ILogger<ServiceHost> log, ILoggerFactory loggerFactory, ServerLog serverLog)
    {
        _log = log;
        _loggers = loggerFactory;
        _serverLog = serverLog;
        _installDir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppContext.BaseDirectory;

        DataDirGuard.Ensure(Util.DataDir);
        _store = OpenStore(Path.Combine(Util.DataDir, "agent.db"), log);
        _dataGuard = new DataDirGuard(Util.DataDir, _store, loggerFactory.CreateLogger<DataDirGuard>());
        _items = new InventoryItems(_store);
        _scanner = new InventoryScanner(_store, _items, loggerFactory.CreateLogger<InventoryScanner>());
        _engine = new AgentEngine(_store, this, loggerFactory.CreateLogger<AgentEngine>());
        serverLog.Attach(_engine);
        _tray = new TrayBroker(this, loggerFactory.CreateLogger<TrayBroker>());
        _tray.ClientsChanged += () => _engine.StatusChanged();
        _clock = new FamilyClock(_store, log);
        _firefox = new FirefoxInstaller(_store, log);
        _downtime = new DowntimeClock(_engine, () => _guardPolicy, _tray, Path.Combine(_installDir, "kidsctrl-tray.exe"),
            loggerFactory.CreateLogger<DowntimeClock>(), () => Task.Run(() => _guard?.Sweep("downtime", quiet: true)));
        _keeper = new TrayKeeper(_tray, Path.Combine(_installDir, "kidsctrl-tray.exe"), loggerFactory.CreateLogger<TrayKeeper>());
        _allowed = new AllowedProcesses(_engine.Allows, m => _log.LogInformation("Allowance: {Message}", m), m => _log.LogDebug("Allowance: {Message}", m));
        _installs = new InstallWatch(_engine, _store, _items, _allowed, install => _guardPolicy?.Policy is { } p ? BuildMatcher(p, install) : null,
            RebuildGuard, loggerFactory.CreateLogger<InstallWatch>());
        _allowed.AllowedUnder += _installs.RanUnder;
        try { _windowsPackages = KcJson.Deserialize<List<string>>(_store.GetMeta(WindowsPackagesKey) ?? "[]") ?? []; } catch { }
        _limits = new LimitClock(_engine, () => _guardPolicy, _tray, (facts, limit) => LimitCard(facts, limit),
            source => _guard?.Sweep(source, quiet: true), loggerFactory.CreateLogger<LimitClock>());
        _guard = new ProcessGuard(() => _guardPolicy, this, _items.FileFacts, downtime: () => _downtime.Active, allowed: _allowed,
            installing: (facts, d, parent) => _installs?.Allows(facts, d, parent, _items.FileFacts), limit: _limits.LimitFor);
        _usage = new UsageClock(new UsageTracker(_store, TimeProvider.System), () => _guardPolicy, _items, _engine.UsageRecorded,
            loggerFactory.CreateLogger<UsageClock>(), () => _downtime.Active, _limits.Counted);
        var doh = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10), ConnectTimeout = SiteChecker.Timeout });
        _sites = new SiteChecker(_store, () => _guardPolicy?.Policy.Categories, new HttpDohClient(doh), TimeProvider.System,
            loggerFactory.CreateLogger<SiteChecker>());
        _aiSites = new AiSiteChecker(_store, (host, ct) => _engine.SiteInfoAsync(host, ct), TimeProvider.System);
        _userPolicies = new UserPolicies(_store, () => _guardPolicy, loggerFactory.CreateLogger<UserPolicies>());
    }

    /// <summary>
    /// A damaged database is moved aside and replaced by an empty one, so that it cannot stop the service. The PC then
    /// shows "not set up" and must be paired again. Any other error (a locked or full disk, a failed migration) stops the
    /// service, which Windows starts again, so the PC keeps its pairing and rules.
    /// </summary>
    static AgentStore OpenStore(string path, ILogger log)
    {
        try
        {
            var store = new AgentStore(path, new DpapiProtector());
            var check = store.QuickCheck();
            if (check == "ok") return store;
            store.Dispose();
            log.LogError("agent.db failed its integrity check: {Result}", check);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is SQLitePCL.raw.SQLITE_CORRUPT or SQLitePCL.raw.SQLITE_NOTADB)
        {
            log.LogError(ex, "agent.db is damaged");
        }
        catch (Exception ex)
        {
            log.LogCritical(ex, "agent.db could not be opened; the service stops and Windows starts it again");
            throw;
        }
        var aside = $"{path}.broken-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { if (File.Exists(path + suffix)) File.Move(path + suffix, aside + suffix); }
            catch (Exception ex) { log.LogError("Could not move {File} aside: {Error}", path + suffix, ex.Message); }
        log.LogError("Started with an empty agent.db (the damaged one is {Aside}). Pair this PC again.", aside);
        return new AgentStore(path, new DpapiProtector());
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var ct = _stopping.Token;
        _log.LogInformation("KidsCtrl agent {Version} starting; data folder {Dir}", Util.Version, Util.DataDir);
        RemoveReplacedFiles();
        // Read how the last run ended before this run's record replaces it.
        var lastRun = ServiceRun.Read(_store);
        var started = DateTimeOffset.UtcNow;
        var boot = started - TimeSpan.FromMilliseconds(Environment.TickCount64);
        _run = new ServiceRun { State = ServiceRun.Running, Started = started, Alive = started, Boot = boot, Version = Util.Version };
        WriteRun();

        _dataGuard.StartWatching(e => _engine.Enqueue(e));
        _tray.Start();
        _keeper.Start();
        // The stored policy first, so that the guard's first sweep enforces it.
        await _engine.StartAsync(ct);
        _installs.FinishInterrupted();
        _guard.Start();
        _ = InventoryScanner.RunInBackground(() => RefreshWindowsPackages());
        new FileHasher(_store, () => _serverPolicy?.HashPrograms == true, _loggers.CreateLogger<FileHasher>()).Start(ct);
        _usage.Start();
        _downtime.Start();
        _engine.Enqueue(new AgentEvent { Type = EventTypes.AgentStarted, Message = $"agent {Util.Version}" });
        // What happened to the service since its last run, for the parents' log. Then the watchdog task, which every start
        // puts back if it is gone.
        _ = Task.Run(() => ReportLastRun(lastRun, started, boot));

        using var installTimer = new Timer(_ => { _dataGuard.CheckNow(); Upkeep(); _ = RunInstallCheck(ct); }, null, TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(60));
        // Hourly: the first full scan if pairing's did not finish. Later scans only when a parent asks.
        using var fullScanTimer = new Timer(_ => { if (FullScanDue()) _ = RunFullScan(ct); }, null, TimeSpan.FromMinutes(2), TimeSpan.FromHours(1));
        using var pruneTimer = new Timer(_ => Prune(), null, TimeSpan.FromMinutes(10), TimeSpan.FromHours(12));
        // Windows' own policies for the child accounts (Command Prompt), also for an account that just signed in.
        using var userPolicyTimer = new Timer(_ => _userPolicies.Check(), null, TimeSpan.Zero, UserPolicies.CheckEvery);

        try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }

        // First, while there is time: record how this run ends, for the next start. A stop that is not a Windows shutdown
        // or KidsCtrl's own update or uninstall is someone stopping the service.
        var end = !WindowsServiceHelpers.IsWindowsService() || ServiceSignals.WindowsShuttingDown ? ServiceRun.Shutdown
            : _expectedStop != null && DateTimeOffset.UtcNow < _expectedStopUntil ? _expectedStop
            : ServiceRun.Stopped;
        _run.State = end;
        _run.Ended = _run.Alive = DateTimeOffset.UtcNow;
        WriteRun();
        if (ServiceRuns.AtStop(end) is { } stopNote) Note(stopNote);
        _log.LogInformation("KidsCtrl agent stopping ({Why})", end);
        _downtime.Dispose();
        _usage.Dispose();
        _guard.Dispose();
        _allowed.Dispose();
        _keeper.Dispose();
        _tray.Dispose();
        _dataGuard.Stop();
        _engine.Enqueue(new AgentEvent
        {
            Type = EventTypes.AgentStopped,
            Message = end switch
            {
                ServiceRun.Stopped => "The service was stopped while Windows kept running.",
                ServiceRun.Update => "Stopped for an update.",
                ServiceRun.Uninstall => "Stopped by its uninstall.",
                _ => WindowsServiceHelpers.IsWindowsService() ? "Windows is shutting down." : null,
            },
        });
        _serverLog.Flush();   // the line about this stop goes out with the rest
        await _engine.FlushAsync(TimeSpan.FromSeconds(5));
        await _engine.DisposeAsync();
        _store.Dispose();
    }

    // ------------------------------------------------------------------ the service's own upkeep (see Watchdog)

    void WriteRun()
    {
        try { _run.Write(_store); }
        catch (Exception ex) { _log.LogDebug("Keeping the service's run record failed: {Error}", ex.Message); }
    }

    void Note(RunNote note) => _log.Log(note.Level == LogLevels.Warn ? LogLevel.Warning : LogLevel.Information, "{Message}", note.Message);

    /// <summary>
    /// At start: how long the service was off, who changed its start type meanwhile (from Windows' System log), and the
    /// watchdog task.
    /// </summary>
    void ReportLastRun(ServiceRun? last, DateTimeOffset started, DateTimeOffset boot)
    {
        try
        {
            var watchdog = WatchdogStart.FromArgs(ServiceSignals.StartArgs);
            if (ServiceRuns.AtStart(last, started, boot, watchdog) is { } note) Note(note);
            // Since the last run was last alive, never further back than a week (a day on a first start).
            var since = last?.Alive ?? started.AddDays(-1);
            if (since < started.AddDays(-7)) since = started.AddDays(-7);
            foreach (var c in Enumerable.Reverse(Watchdog.StartTypeChanges(since)))
                _log.LogWarning("The KidsCtrl service's start type was changed{Change} by {Account} at {Time:yyyy-MM-dd HH:mm}",
                    c.From != null && c.To != null ? $" from {c.From} to {c.To}" : "", c.Account ?? "an unknown account", c.Time.ToLocalTime());
            CheckStartType();
            CheckWatchdogTask();
        }
        catch (Exception ex) { _log.LogWarning("Checking how the service's last run ended failed: {Error}", ex.Message); }
    }

    /// <summary>
    /// Every minute: the run record and the start type. Every 15 minutes: the watchdog task. All cheap.
    /// </summary>
    void Upkeep()
    {
        // Not while the service stops: an update's setup stops it, and its "started" would read as a failed update.
        if (_stopping?.IsCancellationRequested == true) return;
        try
        {
            _run.Alive = DateTimeOffset.UtcNow;
            WriteRun();
            CheckStartType();
            if (++_upkeepTicks % Watchdog.EveryMinutes == 0) CheckWatchdogTask();
            if (_upkeepTicks % FirefoxCheckMinutes == 0) CheckFirefox();
            // In this order: RunUpdate lets go of _updating only after the setup's stop began.
            if (Volatile.Read(ref _updating) == 0 && _stopping?.IsCancellationRequested != true) NoteUpdateOutcome();
            CheckUpdate();
        }
        catch (Exception ex) { _log.LogWarning("The service's check of itself failed: {Error}", ex.Message); }
    }

    // ------------------------------------------------------------------ updates (Policy.Update): a parent's, or the server's automatic one

    /// <summary>"&lt;version&gt; &lt;asked at&gt; started|done": the request this PC last ran the setup for. Each is tried once.</summary>
    const string ClientUpdateKey = "client_update";
    /// <summary>
    /// An automatic update waits until no session was in use for this long. With <see cref="UsageRules.IdleAfter"/>, that
    /// is 15 minutes without keyboard or mouse.
    /// </summary>
    static readonly TimeSpan UpdateWhenUnused = TimeSpan.FromMinutes(10);
    int _updating;
    /// <summary>As last logged: a wait is logged when it starts or its reason changes.</summary>
    string? _updateWait;
    static string UpdateDir => Path.Combine(Util.DataDir, "update");
    /// <summary>Where KidsCtrl-Setup.exe --quiet writes the installer's output when it fails (SYSTEM's temp folder).</summary>
    static string SetupLog => Path.Combine(Path.GetTempPath(), "KidsCtrl-Setup.log");

    /// <summary>
    /// A newer KidsCtrl in the policy: the setup is downloaded into the data folder (only SYSTEM can write there), checked
    /// against the signed policy's SHA-256 and KidsCtrl's code signature (<see cref="UpdateSignature"/>), and run with
    /// --quiet, which stops this service and starts the new version. A request is tried once, so that a failed setup does
    /// not run again and again. A broken download is tried again a minute later.
    /// </summary>
    void CheckUpdate()
    {
        if (_serverPolicy?.Update is not { } u || !Version.TryParse(u.Version, out var target) || target <= ApiVersion.ProductVersion) return;
        var request = u.Version + " " + Timestamps.ToText(u.RequestedAt) + " ";
        if (_store.GetMeta(ClientUpdateKey)?.StartsWith(request, StringComparison.Ordinal) == true) return;
        var unused = _usage.UnusedFor;
        bool downtime = _downtime.Active, idle = unused >= UpdateWhenUnused;
        var how = !u.AtDowntime ? "now, as a parent asked" : u.WhenIdle ? "automatically, once nobody uses the PC or at downtime" : "at the next downtime, as a parent asked";
        var why = !_engine.Connected ? "the server can't be reached"
            : u.DueFor(ApiVersion.ProductVersion, downtime, idle) ? null
            : u.WhenIdle ? "the PC is in use" : "downtime isn't on";
        if (why != null)
        {
            if (_updateWait == request + why) return;
            _updateWait = request + why;
            _log.LogInformation("The update to KidsCtrl {Version} ({How}, asked {Asked:yyyy-MM-dd HH:mm}) waits: {Why}{Detail}", u.Version, how,
                u.RequestedAt.ToLocalTime(), why, why == "the PC is in use"
                    ? $" (unused for {unused.TotalMinutes:0} of {UpdateWhenUnused.TotalMinutes:0} minutes; in use = keyboard or mouse in the last {UsageRules.IdleAfter.TotalMinutes:0} minutes, a video or a full-screen program, in any account)"
                    : "");
            return;
        }
        if (Interlocked.Exchange(ref _updating, 1) == 1) return;
        _updateWait = null;
        _log.LogInformation("The update to KidsCtrl {Version} ({How}) starts: {Reason}. This PC runs {Running}", u.Version, how,
            !u.AtDowntime ? "a parent asked for it now" : downtime ? "downtime (or a parent's lock) is on" : $"nobody used the PC for {unused.TotalMinutes:0} minutes",
            Util.Version);
        _ = Task.Run(async () =>
        {
            try { await RunUpdate(u, request); }
            catch (Exception ex) { _log.LogWarning("The update to KidsCtrl {Version} failed (tried again in a minute): {Error}", u.Version, ex.Message); }
            finally { Volatile.Write(ref _updating, 0); }
        });
    }

    async Task RunUpdate(ClientUpdate u, string request)
    {
        var ct = _stopping?.Token ?? CancellationToken.None;
        try { Directory.Delete(UpdateDir, recursive: true); } catch (DirectoryNotFoundException) { }
        Directory.CreateDirectory(UpdateDir);
        var setup = Path.Combine(UpdateDir, $"KidsCtrl-Setup-{u.Version}.exe");
        using (var download = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            download.CancelAfter(TimeSpan.FromMinutes(30));
            try { await _engine.DownloadUpdateAsync(u, setup, download.Token); }
            catch (Exception ex) when (ex is ServerRejectedException or InvalidDataException)
            {
                // Gone (the server offers a newer one now) or not the file named: the parent must ask again.
                _store.SetMeta(ClientUpdateKey, request + "done");
                UpdateFailed(u.Version, ": " + ex.Message);
                return;
            }
        }
        _log.LogInformation("Downloaded {Url} ({Size:0.0} MB), SHA-256 {Sha256} as the policy names", u.Url, new FileInfo(setup).Length / 1048576.0, u.Sha256);
        var sig = Authenticode.Verify(setup);
        var signer = sig.Chain.Count > 0 ? sig.Chain[0] : null;
        if (UpdateSignature.Refusal(sig.Status, sig.Kind, signer) is { } refused)
        {
            _store.SetMeta(ClientUpdateKey, request + "done");
            try { File.Delete(setup); } catch (IOException) { }
            UpdateFailed(u.Version, $": KidsCtrl refused the setup because {refused}");
            return;
        }
        _log.LogInformation("The setup's signature is KidsCtrl's: {Subject}, certificate {Thumbprint}, issued by {Issuer}, valid until {NotAfter:yyyy-MM-dd}",
            signer!.Subject, signer.Thumbprint, signer.Issuer, signer.NotAfter);
        _log.LogInformation("Running KidsCtrl-Setup-{Version}.exe --quiet: the service stops for the update", u.Version);
        try { File.Delete(SetupLog); } catch (IOException) { }
        _store.SetMeta(ClientUpdateKey, request + "started");
        PrepareUpdate();
        using var p = Process.Start(new ProcessStartInfo(setup, "--quiet") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = UpdateDir })!;
        // Normally the setup stops this service. If the setup ends first, it failed before it installed anything.
        try { await p.WaitForExitAsync(ct); } catch (OperationCanceledException) { return; }
        _log.LogWarning("KidsCtrl-Setup-{Version}.exe ended with exit code {Code} before it stopped the service", u.Version, p.ExitCode);
        NoteUpdateOutcome();
    }

    /// <summary>If this is not the version the setup installs, the parents hear why from its log.</summary>
    void NoteUpdateOutcome()
    {
        if (_store.GetMeta(ClientUpdateKey) is not { } v || !v.EndsWith(" started", StringComparison.Ordinal)) return;
        _store.SetMeta(ClientUpdateKey, v[..^"started".Length] + "done");
        var version = v.Split(' ')[0];
        if (Version.TryParse(version, out var target) && target <= ApiVersion.ProductVersion)
        {
            _log.LogInformation("Updated to KidsCtrl {Version}", Util.Version);
            return;
        }
        string why = "";
        try { why = ": " + string.Join(" ", File.ReadLines(SetupLog).Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(3)); }
        catch (IOException) { }
        UpdateFailed(version, why);
    }

    void UpdateFailed(string version, string why)
    {
        _log.LogWarning("The update to KidsCtrl {Version} didn't install{Why}", version, why);
        _engine.Enqueue(new AgentEvent { Type = EventTypes.Error, Message = $"The update to KidsCtrl {version} didn't install{why}" });
    }

    /// <summary>Sets the start type back, and the parents hear who changed it when Windows says.</summary>
    void CheckStartType()
    {
        if (!WindowsServiceHelpers.IsWindowsService()) return;
        if (Watchdog.StartType() is not { } type || type == System.ServiceProcess.ServiceStartMode.Automatic) return;
        var who = Watchdog.StartTypeChanges(DateTimeOffset.UtcNow.AddMinutes(-Watchdog.EveryMinutes)).FirstOrDefault();
        bool back = Watchdog.SetAutomatic();
        _log.LogWarning("The KidsCtrl service was set not to start with Windows (start type {Type}{By}). {Outcome}", type,
            who is null ? "" : $", changed by {who.Account ?? "an unknown account"} at {who.Time.ToLocalTime():HH:mm}",
            back ? "KidsCtrl set it back to Automatic." : "KidsCtrl could not set it back.");
    }

    /// <summary>Puts the task back when it is gone, switched off or changed.</summary>
    void CheckWatchdogTask()
    {
        if (!WindowsServiceHelpers.IsWindowsService()) return;
        var agent = Path.Combine(_installDir, ServiceControl.AgentExe);
        var state = Watchdog.CheckTask(agent);
        if (state == Watchdog.TaskState.Unknown) return;
        if (state == Watchdog.TaskState.Ok) { if (_store.GetMeta(WatchdogSeenKey) is null) _store.SetMeta(WatchdogSeenKey, "1"); return; }
        bool made = Watchdog.InstallTask(agent, out var error);
        string outcome = made ? "KidsCtrl put it back." : "KidsCtrl could not put it back: " + error;
        // Making it before it was ever seen (an update from a version without it) is not news.
        if (_store.GetMeta(WatchdogSeenKey) is null)
            _log.LogInformation("The scheduled task \"{Task}\" that turns the KidsCtrl service back on was not there yet. {Outcome}", Watchdog.TaskName, outcome);
        else
            _log.LogWarning("The scheduled task \"{Task}\" that turns the KidsCtrl service back on was {What}. {Outcome}", Watchdog.TaskName,
                state switch { Watchdog.TaskState.Missing => "deleted", Watchdog.TaskState.Disabled => "switched off", _ => "changed" }, outcome);
        if (made) _store.SetMeta(WatchdogSeenKey, "1");
    }

    /// <summary>
    /// Notes in agent.db which extension version Firefox must install and since when, so that a restarted service does
    /// not count it as new again. Firefox installs it only when it starts, so each tray restarts an older Firefox
    /// (<see cref="TrayStatus.FirefoxExtensionVersion"/>).
    /// </summary>
    void NoteFirefoxExtension(Policy policy)
    {
        var version = BrowserPolicies.ForcedXpi(policy.YouTube) is { } xpi ? FirefoxExtension.XpiVersion(xpi) : null;
        var stored = _store.GetMeta(FirefoxExtensionKey)?.Split(' ', 2);
        if (version is null)
        {
            _firefoxExtension = null;
            _store.SetMeta(FirefoxExtensionKey, null);
            return;
        }
        if (stored is [var known, var text] && known == version && Timestamps.TryParse(text) is { } since)
        {
            _firefoxExtension = new ForcedExtension(version, since);
            return;
        }
        var now = DateTimeOffset.UtcNow;
        _store.SetMeta(FirefoxExtensionKey, version + " " + Timestamps.ToText(now));
        _firefoxExtension = new ForcedExtension(version, now);
        _log.LogInformation("Firefox now gets the KidsCtrl extension {Version}{Was}; the trays restart a Firefox that is already open and has an older one",
            version, stored is [var old, _] ? $" (was {old})" : "");
    }

    public void PrepareUpdate()
    {
        _expectedStop = ServiceRun.Update;
        _expectedStopUntil = DateTimeOffset.UtcNow.AddMinutes(2);
    }

    /// <summary>An upgrade renames in-use program files (the tray's) to *.old-.... Deletes them once free.</summary>
    void RemoveReplacedFiles()
    {
        try
        {
            foreach (var old in Directory.EnumerateFiles(_installDir, "*.old-*"))
                try { File.Delete(old); } catch { /* still running somewhere: next start */ }
        }
        catch { }
    }

    void Prune()
    {
        try
        {
            _store.PruneBlocks(TimeSpan.FromDays(90));
            _store.PruneRequests(TimeSpan.FromDays(90));
            _store.PruneUsage(UsageRules.Day(DateTime.Now.AddDays(-UsageDaysKept)));
            _store.PruneLimits(UsageRules.Day(DateTime.Now.AddDays(-2)));
            _store.PruneGrants(DateTimeOffset.UtcNow.AddDays(-7));
            _store.PruneInstalls(DateTimeOffset.UtcNow.AddDays(-90));
            _sites.Prune();
        }
        catch (Exception ex) { _log.LogWarning("Pruning old rows from agent.db failed: {Error}", ex.Message); }
        if (Volatile.Read(ref _updating) == 0)
            try { Directory.Delete(UpdateDir, recursive: true); } catch { /* none, or the setup still runs: next time */ }
    }

    // ------------------------------------------------------------------ IAgentHost

    public string AgentVersion => Util.Version;
    public string DeviceName => Environment.MachineName;
    public OsInfo? GetOsInfo() => SystemFacts.Os();

    public void ApplyPolicy(Policy serverPolicy)
    {
        _serverPolicy = serverPolicy;
        var policy = TurnedOff(_engine.OffNow(serverPolicy)) ? serverPolicy.Lifted() : serverPolicy;
        var matcher = BuildMatcher(policy);
        _guardPolicy = new GuardPolicy(policy, matcher, policy.Mode == PolicyMode.Audit);
        _log.LogInformation("Policy revision {Rev} applied: {Mode}, {Rules} rules, scope {Scope}, blocked utilities: {Utilities}",
            policy.Revision, KcJson.EnumName(policy.Mode), policy.Programs.Rules.Count, matcher.ScopeDescription,
            matcher.BlockedUtilities.Count == 0 ? "none" : string.Join(", ", matcher.BlockedUtilities.Select(u => u.Id)));

        // Browser policies are rewritten only when the web or YouTube sections, the Edge block, or the AI redirect changed.
        var always = AlwaysAllowedSites(policy);
        bool firefoxDefault = OtherBrowsersBlocked(policy);
        var hash = BrowserHash(policy, always) + firefoxDefault;
        if (hash != _appliedBrowserHash)
        {
            try
            {
                BrowserPolicies.Apply(policy, always, m => _log.LogInformation("Browser policy: {Message}", m.Trim()), firefoxDefault);
                _appliedBrowserHash = hash;
            }
            catch (Exception ex) { _log.LogError(ex, "Applying browser policies failed"); }
            try { NoteFirefoxExtension(policy); }
            catch (Exception ex) { _log.LogWarning("Noting the Firefox extension's version failed: {Error}", ex.Message); }
        }

        // The AI-Chat shortcut and its taskbar pin follow AI chat. It is the server's setting, not a restriction.
        if (_appliedAiChat != (serverPolicy.AiChat == true))
        {
            try
            {
                AiChatShortcut.Apply(serverPolicy.AiChat == true, m => _log.LogInformation("AI-Chat: {Message}", m));
                _appliedAiChat = serverPolicy.AiChat == true;
            }
            catch (Exception ex) { _log.LogWarning("Setting up the AI-Chat shortcut failed: {Error}", ex.Message); }
        }
        // The taskbar: AI-Chat while AI chat is on, Firefox in Edge's place while the other browsers are blocked.
        var pins = (serverPolicy.AiChat == true, firefoxDefault);
        if (_appliedPins != pins)
        {
            try
            {
                TaskbarLayout.Apply(pins.Item1, pins.Item2, m => _log.LogInformation("{Message}", m));
                _appliedPins = pins;
            }
            catch (Exception ex) { _log.LogWarning("Setting KidsCtrl's taskbar pins failed: {Error}", ex.Message); }
        }

        // The Firefox extension gets its settings live, because Firefox reads policies only when it starts. Its asks go
        // again too, so an approval that this policy no longer carries stops showing.
        _tray.BroadcastExtensionConfig();
        _tray.BroadcastYouTubeAsks();
        // A new category filter version makes the old answers useless.
        try { _sites.Prune(); } catch (Exception ex) { _log.LogWarning("Forgetting the category filter's old answers failed: {Error}", ex.Message); }

        // Sweep once, so that a program the new policy blocks is closed without waiting for a restart.
        if (!_guardPolicy.Audit) Task.Run(() => _guard.Sweep("policy change", quiet: true));
        Task.Run(_userPolicies.Check);
        _tray.BroadcastStatus();
        _downtime.Changed();
        Task.Run(_limits.Check);
        CheckUpdate();
        _firefox.Apply(serverPolicy, () => { CheckFirefox(); _engine.StatusChanged(); });
        // The family's time zone, and a "Fix time zone!" to act on. tzutil can take a moment, so not on the sync loop.
        Task.Run(() =>
        {
            try { _clock.Apply(policy); }
            catch (Exception ex) { _log.LogWarning("Family time zone: {Error}", ex.Message); }
            _engine.StatusChanged();
            _tray.BroadcastStatus();
        });
    }

    /// <summary>
    /// Whether a "Turn off" is in force now. Logged when it starts and ends. A timer applies the policy again at its end
    /// (at most a day ahead, then it looks again), so the PC turns back on by itself, also offline.
    /// </summary>
    bool TurnedOff(TurnedOff? inForce)
    {
        var now = DateTimeOffset.UtcNow;
        bool off = inForce != null;
        var until = inForce?.Until;
        var timer = off && until is { } u ? new Timer(_ => { if (_serverPolicy is { } p) ApplyPolicy(p); }, null,
            TimeSpan.FromTicks(Math.Min((u - now).Ticks, TimeSpan.TicksPerDay)) + TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan) : null;
        Interlocked.Exchange(ref _offTimer, timer)?.Dispose();
        if (off && !_wasOff)
            _log.LogInformation("KidsCtrl was turned off by a parent {Until}: nothing is blocked, activity is still recorded",
                until is { } t ? "until " + t.ToLocalTime().ToString("g") : "until a parent turns it back on");
        else if (!off && _wasOff) _log.LogInformation("KidsCtrl is on again: the parents' settings apply");
        _wasOff = off;
        return off;
    }

    /// <summary>
    /// The policy's rules, plus the agent's own copy of install rules that the policy does not carry yet, and the
    /// provisioned Store apps. <paramref name="exceptInstall"/>: without that install's rules.
    /// </summary>
    ProgramMatcher BuildMatcher(Policy policy, string? exceptInstall = null)
    {
        var p = policy.Programs;
        var rules = p.Rules.Where(r => (exceptInstall is null || r.InstallId != exceptInstall) && (_firefoxInstalled || r.Source != RuleSource.Safety))
            .Concat(_engine.LocalInstallRules().Where(r => r.InstallId != exceptInstall)).ToList();
        return new ProgramMatcher(new ProgramSettings { Users = p.Users, AllUsers = p.AllUsers, DefaultAction = p.DefaultAction, Rules = rules, Utilities = p.Utilities },
            new MatcherOptions
            {
                OwnPaths = [_installDir.TrimEnd('\\') + "\\", Environment.ProcessPath ?? ""],
                ResolveUser = Util.ResolveSid,
                WindowsPackages = _windowsPackages,
            });
    }

    /// <summary>The rules are on and Firefox is there to use instead.</summary>
    bool OtherBrowsersBlocked(Policy p) => _firefoxInstalled && p.Programs.Rules.Any(r => r.Source == RuleSource.Safety && r.Action == RuleAction.Block);

    /// <summary>
    /// When the answer changed, the policy applies again: "Block non-Firefox browsers" and the default browser follow, and
    /// the parent page hears of it.
    /// </summary>
    void CheckFirefox()
    {
        bool now = FirefoxInstaller.Installed();
        if (now != _firefoxInstalled)
        {
            _firefoxInstalled = now;
            _log.LogInformation(now ? "Firefox is installed now: \"Block non-Firefox browsers\" applies, if it is on"
                                    : "Firefox isn't installed any more: the other browsers stay allowed until it is back");
            if (_serverPolicy is { } p) ApplyPolicy(p);
            _engine.StatusChanged();
        }
    }

    /// <summary>After an install found more, its rules moved into the policy, or the provisioned Store apps changed.</summary>
    void RebuildGuard()
    {
        if (_guardPolicy is not { } g) return;
        _guardPolicy = new GuardPolicy(g.Policy, BuildMatcher(g.Policy), g.Audit);
    }

    public void InstallsChanged() => RebuildGuard();

    /// <summary>
    /// When the provisioned list changed, the guard's rules are built again and the next inventory report carries it.
    /// Returns whether it changed.
    /// </summary>
    bool RefreshWindowsPackages()
    {
        List<string> list;
        try { list = WindowsPackages.Provisioned(); }
        catch (Exception ex) { _log.LogWarning("Listing the Store apps Windows installs for every account failed: {Error}", ex.Message); return false; }
        var json = KcJson.Serialize(list);
        if (json == _store.GetMeta(WindowsPackagesKey)) return false;
        _store.SetMeta(WindowsPackagesKey, json);
        _store.SetMeta(WindowsPackagesSentKey, null);
        _windowsPackages = list;
        RebuildGuard();
        _log.LogInformation("Windows installs {Count} Store apps for every account on this PC; they are allowed unless a rule decides otherwise", list.Count);
        return true;
    }

    /// <summary>Always in a full report. In a delta only when the server does not have it yet.</summary>
    List<string>? WindowsPackagesForReport(bool full) =>
        _store.GetMeta(WindowsPackagesKey) is { } json && (full || _store.GetMeta(WindowsPackagesSentKey) != json)
            ? KcJson.Deserialize<List<string>>(json) : null;

    void WindowsPackagesReported(InventoryReport report)
    {
        if (report.WindowsPackages != null) _store.SetMeta(WindowsPackagesSentKey, _store.GetMeta(WindowsPackagesKey));
    }

    /// <summary>
    /// For one user's Firefox, or null before the first policy. Web activity is counted only in the children's Firefox.
    /// </summary>
    public ExtensionConfig? ExtensionConfig(string? userSid)
    {
        if (_guardPolicy is not { Policy: var p } guard) return null;
        var config = _engine.YouTubeWithGrants(p).ToExtensionConfig(p.Web, p.Revision, AlwaysAllowedSites(p));
        config.UnlockPasswordSet = _engine.FamilyPasswordSet;
        config.CategoryCheck = p.Categories != null;
        config.Activity = userSid != null && guard.Matcher.AppliesToUser(userSid);
        // Only in the children's Firefox, like the web activity: a parent at the PC keeps the websites.
        config.AiRedirect = config.Activity ? p.AiRedirect : null;
        // Time limits with websites: used up or not, and the child's ask for more time today.
        if (config.Activity && p.Limits is { } limits)
        {
            var states = _limits.States(userSid);
            foreach (var c in limits.Categories.Where(c => c.Sites.Count > 0))
            {
                var ask = _engine.TodaysTimeAsk(c.Id, userSid);
                config.Limits.Add(new ExtensionLimit
                {
                    Id = c.Id, Name = c.Name, Sites = c.Sites.ToList(), Reached = states.Any(s => s.CategoryId == c.Id && s.Reached),
                    Ask = ask?.State, AskMessage = ask?.Message,
                });
            }
        }
        return config;
    }

    public Task<bool?> CheckSiteAsync(string? site, CancellationToken ct) => _sites.CheckAsync(site, ct);

    public Task<bool?> IsAiSiteAsync(string? site, CancellationToken ct) => _aiSites.IsAiAsync(site, ct);

    public Task<SiteInfo?> SiteInfoAsync(string site, CancellationToken ct) =>
        WebActivityRules.Host(site) is { } host ? _engine.SiteInfoAsync(host, ct) : Task.FromResult<SiteInfo?>(null);

    /// <summary>
    /// Kept for the PC's children only, in the hour it arrived, and sent to the server with the screen time.
    /// </summary>
    public void WebActivity(uint sessionId, string? userSid, string? userName, WebActivity activity)
    {
        if (userSid is null || _guardPolicy is not { } guard || !guard.Matcher.AppliesToUser(userSid)) return;
        userName = Native.SessionUser(sessionId) ?? userName;
        var local = DateTime.Now;
        var day = UsageRules.Day(local);
        var now = DateTimeOffset.Now;
        // A time in the future or long ago (a wrong clock in Firefox, an older extension) becomes the arrival time.
        DateTimeOffset When(DateTimeOffset? t) => t is { } v && v <= now.AddMinutes(5) && v >= now.AddDays(-1) ? (v > now ? now : v) : now;
        var sites = activity.Sites.Take(WebActivityRules.MaxPerMessage)
            .Select(w => (Host: WebActivityRules.Host(w.Host), w))
            .Where(x => x.Host != null && (x.w.Pages > 0 || x.w.Seconds > 0 || x.w.Blocked > 0))
            .GroupBy(x => x.Host!)
            .Select(g => new AgentStore.SiteUsage(day, local.Hour, userSid, userName, g.Key,
                g.Sum(x => Math.Clamp(x.w.Pages, 0, 1000)), g.Sum(x => Math.Clamp(x.w.Seconds, 0, 3600)), g.Sum(x => Math.Clamp(x.w.Blocked, 0, 1000)),
                g.Max(x => When(x.w.Last))))
            .ToList();
        var searches = activity.Searches.Take(WebActivityRules.MaxPerMessage)
            .Select(q => (Engine: WebActivityRules.Clip(q.Engine, WebActivityRules.MaxEngine), Query: WebActivityRules.Clip(q.Query, WebActivityRules.MaxQuery), q.Time))
            .Where(q => q.Engine != null && q.Query != null)
            .Select(q =>
            {
                var t = q.Time > now.AddMinutes(5) || q.Time < now.AddDays(-1) ? now : q.Time;
                return new AgentStore.SearchUsage(Guid.NewGuid().ToString("N"), t, UsageRules.Day(t.ToLocalTime().DateTime), userSid, userName,
                    q.Engine!.ToLowerInvariant(), q.Query!);
            })
            .ToList();
        // Per day. The latest title and names win. A bad video ID is dropped.
        var videos = activity.Videos.Take(WebActivityRules.MaxPerMessage)
            .Where(v => WebActivityRules.IsVideoId(v.VideoId) && WebActivityRules.VideoKind(v.Kind) != null && v.Seconds > 0)
            .GroupBy(v => (Kind: WebActivityRules.VideoKind(v.Kind)!, v.VideoId))
            .Select(g =>
            {
                var latest = g.Last();
                return new AgentStore.VideoUsage(day, userSid, userName, g.Key.Kind, g.Key.VideoId,
                    WebActivityRules.Clip(latest.Title, WebActivityRules.MaxTitle), WebActivityRules.Clip(latest.Channel, WebActivityRules.MaxName),
                    WebActivityRules.Clip(latest.Artist, WebActivityRules.MaxName), WebActivityRules.Clip(latest.Album, WebActivityRules.MaxName),
                    g.Sum(v => Math.Clamp(v.Seconds, 0, WebActivityRules.MaxVideoSeconds)), g.Max(v => When(v.Last)));
            })
            .ToList();
        try { _store.AddWebActivity(sites, searches, videos); }
        catch (Exception ex) { _log.LogWarning("Keeping web activity failed: {Error}", ex.Message); return; }
        _engine.UsageRecorded();
        _limits.SitesCounted(userSid, sites.Select(s => (s.Host, s.Seconds)));
    }

    public SetupInfo GetSetup() => new()
    {
        Accounts = SystemFacts.LocalUsers() ?? new(),
        FirefoxInstalled = FirefoxInstaller.Installed(),
    };

    public string? SetTimeZone()
    {
        var error = _clock.SetToFamily("the setup window");
        _engine.StatusChanged();
        _tray.BroadcastStatus();
        return error;
    }

    static string BrowserHash(Policy p, List<string> always) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(KcJson.Serialize(p.Web) + "|" + KcJson.Serialize(p.YouTube) + "|" + SafetyDefaults.BlocksEdge(p)
            + "|" + (p.Categories != null) + "|" + (p.AiRedirect != null) + "|" + string.Join(",", always))));

    /// <summary>
    /// The built-in ones, and the family's server at this PC's address for it and under the parent's name for it.
    /// </summary>
    List<string> AlwaysAllowedSites(Policy p) => BuiltInRules.Current.AlwaysAllowedSites(_engine.Registration?.ServerUrl, p.Family?.ServerAddress);

    public AgentStatus DescribeStatus() => new()
    {
        StartedAt = Process.GetCurrentProcess().StartTime.ToUniversalTime(),
        GuardRunning = _guardPolicy != null,
        Trays = _tray.Sessions().ToList(),
        Scanning = _scanning,
        LastScan = LastFullScan(),
        ScanStarted = Volatile.Read(ref _scanStartedMs) is > 0 and var ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null,
        ScanChecked = _scanning ? _scanner.FullScanFound : null,
        TimeZone = DowntimeClock.CurrentZone(),
        Family = _clock.Describe(),
        FirefoxInstalled = _firefoxInstalled,
        FirefoxInstalling = _firefox.Installing ? true : null,
        FirefoxError = _firefox.Error,
    };

    public void RescanRequested(bool reportOnly) => _ = RunFullScan(_stopping?.Token ?? CancellationToken.None, reportOnly);

    public IEnumerable<string> LogFiles() => [Util.ServiceLogPath + ".1", Util.ServiceLogPath, Watchdog.LogPath, SetupLog];

    public void RequestChanged(LocalRequest request)
    {
        if (request.Request.IsUnlock) _downtime.Changed(); // tells the downtime screens and trays where things stand
        else if (request.Request.IsYouTube) _tray.BroadcastYouTubeAsks(request.UserSid); // the asking user's Firefox
        else if (request.Request.IsTime)
        {
            // The card (if the ask came from one), the limit page in Firefox, and the limits themselves.
            if (request.BlockId.Length > 0) _tray.NotifyRequest(request);
            _tray.BroadcastExtensionConfig();
            Task.Run(_limits.Check);
        }
        else _tray.NotifyRequest(request);
    }

    public void ConnectionChanged()
    {
        _tray.BroadcastStatus();
        _tray.BroadcastDowntime();
    }

    // ------------------------------------------------------------------ IGuardSink (from the process guard)

    /// <summary>
    /// Stores a new or changed program in agent.db as not yet reported. The install check sends it within a minute. Only
    /// programs of real user accounts count. A program allowed by a rule on its parent process is tagged with the rule,
    /// because the server cannot tell what started it.
    /// </summary>
    public void OnStart(ProgramFacts facts, Decision decision)
    {
        if (facts.ImagePath is not string path || !ProgramMatcher.IsUserAccount(facts.UserSid) || !_engine.Registered) return;
        var startedByRule = decision.ByWhatStartedIt ? decision.Rule!.Id : null;
        Task.Run(() =>
        {
            try
            {
                if (_items.Describe(path, "launch") is { } item && startedByRule != null && item.StartedByRuleId != startedByRule)
                {
                    item.StartedByRuleId = startedByRule;
                    _store.UpdateInventoryItem(item);
                }
            }
            catch (Exception ex) { _log.LogDebug("Recording the launch of {Path}: {Error}", path, ex.Message); }
        });
    }

    public void OnHit(GuardHit hit)
    {
        var facts = hit.Facts;
        var d = hit.Decision;
        // The guard just looked the file up, so this comes from agent.db.
        var program = _items.Describe(facts.ImagePath!, "block") ?? new InventoryItem { Path = facts.ImagePath!, Source = "block" };
        program.PackageFamilyName = facts.PackageFamilyName ?? program.PackageFamilyName;
        program.AppUserModelId = hit.AppUserModelId;
        var displayName = program.Title;
        var publisher = program.ToFileFacts().Signer?.DisplayName;
        // The parent process (read before this one was closed), described like the program itself.
        var parent = hit.Parent?.ImagePath is { } parentPath ? _items.Describe(parentPath, "launch") : null;

        if (hit.Audit)
        {
            // Audit mode: report what would have been closed, close nothing. The engine folds repeats into one event a day.
            if (LogsStarts) _log.LogInformation("Would close (audit mode, so it runs) {Details}", Details(hit, program));
            _engine.Enqueue(new AgentEvent
            {
                Type = EventTypes.WouldBlock, Path = facts.ImagePath, DisplayName = displayName, Publisher = publisher,
                PackageFamilyName = facts.PackageFamilyName, UserSid = facts.UserSid, UserName = facts.UserName,
                RuleId = d.Rule?.Id, RuleText = d.RuleText, Reason = d.Reason, Revision = _engine.Revision, StartedBy = hit.Parent?.ImagePath,
            });
            return;
        }

        if (hit.Exited)
        {
            // Nothing was closed (no card, no event): it ran, which the log must say.
            _log.LogWarning("Too quick to close {Details}. It had already ended when KidsCtrl got to it", Details(hit, program));
            return;
        }

        if (!hit.Killed)
        {
            _log.LogWarning("Failed to close {Details}. Error: {Error}", Details(hit, program), hit.Error);
            _engine.Enqueue(new AgentEvent
            {
                Type = EventTypes.KillFailed, Path = facts.ImagePath, DisplayName = displayName, UserSid = facts.UserSid,
                UserName = facts.UserName, RuleText = d.RuleText, Message = hit.Error, StartedBy = hit.Parent?.ImagePath,
            });
            return;
        }

        if (d.BuiltIn == ProcessGuard.DowntimeLabel)
        {
            // During downtime: no block card, because the child is on the downtime screen.
            _log.LogWarning("Closed {Details}. No card: downtime", Details(hit, program));
            _engine.Enqueue(new AgentEvent
            {
                Type = EventTypes.Block, Path = facts.ImagePath, DisplayName = displayName, Publisher = publisher, UserSid = facts.UserSid,
                UserName = facts.UserName, RuleText = "downtime", Reason = d.Reason, Revision = _engine.Revision, StartedBy = hit.Parent?.ImagePath,
            });
            return;
        }

        if (hit.Limit is { } limit)
        {
            // The category's time is used up: the limit card (once for the category and its helpers).
            _engine.Enqueue(new AgentEvent
            {
                Type = EventTypes.Block, Path = facts.ImagePath, DisplayName = displayName, Publisher = publisher,
                PackageFamilyName = facts.PackageFamilyName, UserSid = facts.UserSid, UserName = facts.UserName,
                RuleText = ProcessGuard.LimitLabel + limit.Name, Reason = d.Reason, Revision = _engine.Revision, StartedBy = hit.Parent?.ImagePath,
            });
            _log.LogWarning("Closed {Details}. {Card}", Details(hit, program),
                LimitCard(facts, limit) ? "Limit card sent to the tray" : "No new card: one was shown for this time limit in the last 2 minutes, or no tray is connected");
            return;
        }

        AgentEvent BlockEvent(bool muted) => new()
        {
            Type = EventTypes.Block, Path = facts.ImagePath, DisplayName = displayName, Publisher = publisher,
            PackageFamilyName = facts.PackageFamilyName, UserSid = facts.UserSid, UserName = facts.UserName,
            RuleId = d.Rule?.Id, RuleText = d.RuleText, Reason = d.Reason, Revision = _engine.Revision, StartedBy = hit.Parent?.ImagePath,
            Muted = muted ? true : null,
        };

        if (d.Rule?.IsMuted == true)
        {
            // "Mute notifications": no card, but logged and reported as usual.
            _engine.Enqueue(BlockEvent(muted: true));
            _log.LogWarning("Closed {Details}. No card: the rule's notifications are muted", Details(hit, program));
            return;
        }

        var block = new BlockRecord
        {
            Notice = new BlockNotice
            {
                BlockId = Guid.NewGuid().ToString("N"), Time = DateTimeOffset.UtcNow, Path = facts.ImagePath!,
                DisplayName = displayName, Publisher = publisher ?? program.CompanyName, Version = program.FileVersion,
                AppUserModelId = hit.AppUserModelId, Reason = d.Reason, Why = WhyForChild(d), PasswordSet = _engine.FamilyPasswordSet,
                StartedBy = parent is null ? null : parent.Title + (parent.ToFileFacts().Signer?.DisplayName is { } by ? $" ({by})" : ""),
            },
            SessionId = facts.SessionId, UserSid = facts.UserSid, UserName = facts.UserName,
            RuleId = d.Rule?.Id, RuleText = d.RuleText,
            Program = program, StartedBy = parent,
        };
        _store.SaveBlock(block);
        // Every close gets a card (the tray folds repeats). The WARN says when there was no tray to show it.
        var card = _tray.NotifyBlocked(block) ? "Card sent to the tray" : $"No card: no KidsCtrl tray is connected in session {facts.SessionId}";
        _engine.Enqueue(BlockEvent(muted: false));
        _log.LogWarning("Closed {Details}. {Card}", Details(hit, program), card);
    }

    public bool LogsStarts => _engine.Logging.Allows(LogLevels.Info);

    public void Started(GuardHit start, string why) => _log.LogInformation("Started {Details}. Runs: {Why}", Details(start, null), why);

    /// <summary>
    /// For the debugging log, most useful first, because the server keeps <see cref="LogLimits.MaxMessage"/> characters.
    /// </summary>
    string Details(GuardHit hit, InventoryItem? program)
    {
        var f = hit.Facts;
        var d = hit.Decision;
        if (program is null && f.ImagePath != null) program = _items.Describe(f.ImagePath, "launch");
        var sb = new StringBuilder();
        sb.Append($"{f.ImagePath} (process {f.Pid}) for {f.UserName ?? "?"} ({f.UserSid ?? "?"}, session {f.SessionId})");
        if (hit.Created is { } created) sb.Append($", started {created.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}");
        sb.Append(hit.Parent is { } p ? $". Started by {p.ImagePath ?? "?"} (process {p.Pid}, {p.UserName ?? p.UserSid ?? "?"})" : ". Started by: unknown");
        sb.Append($". Command line: {(hit.CommandLine is { } cl ? LogLimits.Clip(cl, 600) : "unreadable")}");
        sb.Append($". Decision: {d.Reason} [{d.Level}; {d.RuleText}{(d.Rule?.Source is { } source ? "; " + source : "")}]");
        if (program != null)
            sb.Append($". File: {program.Title}; original name {program.OriginalFileName ?? "-"}; product {program.ProductName ?? "-"}; company " +
                      $"{program.CompanyName ?? "-"}; version {program.FileVersion ?? "-"}; {program.Size:N0} bytes; modified " +
                      $"{program.Modified?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "-"}; signature {program.SignatureStatus}" +
                      $"{(program.SignatureKind is { } kind ? " (" + kind + ")" : "")}; signer {program.Signer?.DisplayName ?? "-"}; issuer {program.Issuer?.DisplayName ?? "-"}" +
                      (program.UserWritable ? "; in a folder the child can change" : ""));
        if (f.PackageFamilyName != null) sb.Append($". Package: {f.PackageFamilyName}");
        sb.Append($". Noticed by: {hit.Source}");
        if (hit.HandlingMs > 0) sb.Append($", handled in {hit.HandlingMs:F0} ms");
        return sb.ToString();
    }

    public void ParentAllowed(ProgramFacts facts, string allowedBy, TemporaryAllows.Allowance? allowance) => _installs.ParentAllowed(facts, allowedBy, allowance);

    public void PartOfInstall(ProgramFacts facts, string why) => _log.LogInformation("Allowed {Path} (process {Pid}) for {User}: it is {Why}", facts.ImagePath, facts.Pid, facts.UserName, why);

    public void Verbose(string message) => _log.LogTrace("{Message}", message);

    public void Problem(string message) => _log.LogWarning("Process guard: {Message}", message);

    /// <summary>In the child's words, for the block card. The parents see the rule itself.</summary>
    static string WhyForChild(Decision d) => d switch
    {
        { Level: DecisionLevel.Default } => "It's new, and your parents haven't allowed it yet.",
        { Level: DecisionLevel.Utility } => $"{d.BuiltIn ?? "This Windows tool"} is turned off for you.",
        { Rule.Source: RuleSource.Safety } => "This browser is blocked. Use Firefox instead.",
        { Rule: not null } => "Your parents blocked it.",
        _ => "That isn't allowed on this PC right now.",
    };

    // ------------------------------------------------------------------ ITrayHost (from the tray broker)

    public TrayStatus BuildTrayStatus(uint sessionId, string? userSid)
    {
        var reg = _engine.Registration;
        var family = _clock.Family();
        var guard = _guardPolicy;
        return new TrayStatus
        {
            Registered = _engine.Registered,
            Removed = _engine.DeviceRemoved,
            Connected = _engine.Connected,
            LastError = _engine.LastError,
            ServerUrl = reg?.ServerUrl,
            DeviceName = reg?.DeviceName ?? Environment.MachineName,
            Revision = _engine.Revision,
            Mode = guard?.Policy.Mode,
            Off = Off() != null,
            OffUntil = Off()?.Until,
            RulesApplyToYou = guard?.Matcher.AppliesToUser(userSid) ?? false,
            AgentVersion = Util.Version,
            AgentBuildDate = ApiVersion.BuildDate,
            Recent = _store.RecentBlocks(sessionId, 5).Select(WithRequest).ToList(),
            Scanning = _scanning,
            LastScan = LastFullScan(),
            ProgramCount = _store.InventoryCount(),
            ScreenTimeToday = userSid != null && guard?.Matcher.AppliesToUser(userSid) == true
                ? _store.ScreenTime(UsageRules.Day(DateTime.Now), userSid).ActiveMs / 1000 : null,
            FamilyTimeZone = family.Iana,
            FamilyTimeZoneName = family.Name,
            TimeZoneName = TimeZoneInfo.Local.DisplayName,
            TimeZoneMatches = _clock.Describe().TimeZoneMatches,
            FirefoxExtensionVersion = _firefoxExtension?.Version,
            FirefoxExtensionSince = _firefoxExtension?.Since,
        };
    }

    BlockNotice WithRequest(BlockRecord block)
    {
        var notice = block.Notice;
        var req = _store.RecentRequests(block.SessionId, 20).FirstOrDefault(r => r.BlockId == notice.BlockId);
        notice.Request = req?.ToUpdate();
        return notice;
    }

    public async Task<(bool Ok, string Message, LocalRequest? Request)> AllowWithPasswordAsync(string blockId, string? password, uint sessionId)
    {
        var block = _store.GetBlock(blockId);
        if (block is null || block.SessionId != sessionId) return (false, "Error, try opening the program again.", null);
        // PBKDF2 takes a moment: off the pipe's thread.
        var (result, req) = await Task.Run(() => _engine.AllowWithPassword(block, password));
        if (!result.Ok) _log.LogInformation("Allowing {Path} with the password refused in session {Session}: {Message}", block.Notice.Path, sessionId, result.Message);
        return (result.Ok, result.Message, req);
    }

    public LocalRequest? AskParents(string blockId, string? note, uint sessionId)
    {
        var block = _store.GetBlock(blockId);
        if (block is null || block.SessionId != sessionId) return null; // a session may only ask about its own blocks
        return _engine.AskParents(block, note);
    }

    public void UsageSampled(uint sessionId, UsageSample sample) => _usage.Sampled(sessionId, sample);

    // ------------------------------------------------------------------ time limits (the trays and Firefox)

    /// <summary>
    /// "Ask for more time" and, with the unlock password, "Add time…". One card per session and category every 2 minutes,
    /// so that a game and its helpers get one card. False when none was sent.
    /// </summary>
    bool LimitCard(ProgramFacts facts, LimitAsk limit)
    {
        var now = DateTimeOffset.UtcNow;
        var key = (facts.SessionId, limit.CategoryId);
        if (_limitCards.TryGetValue(key, out var last) && now - last < TimeSpan.FromMinutes(2)) return false;
        _limitCards[key] = now;
        var program = _items.Describe(facts.ImagePath!, "block") ?? new InventoryItem { Path = facts.ImagePath!, Source = "block" };
        program.PackageFamilyName = facts.PackageFamilyName ?? program.PackageFamilyName;
        var aumid = facts.PackageFamilyName != null ? ProcessInspector.AppUserModelId(facts.Pid) : null;
        program.AppUserModelId = aumid;
        // The app as the time limit names it ("Steam"), not whichever process closed first.
        var keys = LimitRules.AppKeys(facts.ImagePath!, facts.PackageFamilyName);
        var appName = _guardPolicy?.Policy.Limits?.Categories.FirstOrDefault(c => c.Id == limit.CategoryId)?.Apps.FirstOrDefault(a => keys.Contains(a.Key))?.Name;
        var block = new BlockRecord
        {
            Notice = new BlockNotice
            {
                BlockId = Guid.NewGuid().ToString("N"), Time = now, Path = facts.ImagePath!, DisplayName = appName ?? program.Title,
                Publisher = program.ToFileFacts().Signer?.DisplayName ?? program.CompanyName, Version = appName is null ? program.FileVersion : null, AppUserModelId = aumid,
                Reason = $"Time limit reached for {limit.Name} today", Why = $"Your time for {limit.Name} is up for today.",
                PasswordSet = _engine.FamilyPasswordSet, Limit = limit,
            },
            SessionId = facts.SessionId, UserSid = facts.UserSid, UserName = facts.UserName,
            RuleText = ProcessGuard.LimitLabel + limit.Name, Program = program,
        };
        _store.SaveBlock(block);
        return _tray.NotifyBlocked(block);
    }

    public List<LimitState> LimitStates(string? userSid) => _limits.States(userSid);

    public string? AskTime(uint sessionId, string? userSid, string? userName, LimitAsk limit)
    {
        if (_limits.States(userSid).FirstOrDefault(s => s.CategoryId == limit.CategoryId) is null) return "This time limit doesn't apply right now.";
        var req = _engine.AskTime(sessionId, userSid, Native.SessionUser(sessionId) ?? userName, limit, null, null);
        _log.LogInformation("More time asked for {Category} ({Request}) in session {Session}", limit.Name, req.Id, sessionId);
        _tray.BroadcastExtensionConfig();
        return req.State == LocalRequestState.Failed ? "Error, couldn't send the request: " + req.Message : null;
    }

    public async Task<(bool Ok, string Message)> AddTimeAsync(uint sessionId, string? userSid, string? userName, string? password, LimitAsk limit,
        int? minutes, string? blockId)
    {
        userName = Native.SessionUser(sessionId) ?? userName;
        var block = blockId is { Length: > 0 } ? _store.GetBlock(blockId) : null;
        if (block != null && block.SessionId != sessionId) block = null; // a session may only answer its own cards
        // PBKDF2 takes a moment: off the pipe's thread.
        var (result, _) = await Task.Run(() => _engine.AddTimeWithPassword(password, limit, minutes ?? 0, sessionId, userSid, userName, block?.Program, block?.Notice.BlockId));
        if (!result.Ok) _log.LogInformation("Add time with the password refused in session {Session}: {Message}", sessionId, result.Message);
        else
        {
            // The card shows the answer itself. Firefox's limit page sees the new config.
            _limits.Check();
            _tray.BroadcastExtensionConfig();
        }
        return (result.Ok, result.Message);
    }

    /// <summary>
    /// A line from the tray, the downtime screen or the Firefox host, logged like the service's own under that part's
    /// name, so that the log settings decide whether it reaches the server.
    /// </summary>
    public void ClientLog(string role, uint sessionId, string? userName, string level, string message)
    {
        var source = role switch
        {
            TrayMessage.RoleDowntime => "DowntimeScreen",
            TrayMessage.RoleExtension => "FirefoxHost",
            TrayMessage.RoleSetup => "Setup",
            _ => "Tray",
        };
        var log = _loggers.CreateLogger("KidsCtrl." + source);
        var who = Native.SessionUser(sessionId) ?? userName ?? $"session {sessionId}";
        var lvl = level switch { LogLevels.Error => LogLevel.Error, LogLevels.Warn => LogLevel.Warning, _ => LogLevel.Information };
        log.Log(lvl, "{Message} ({User})", LogLimits.Clip(message, LogLimits.MaxMessage), who);
    }

    // ------------------------------------------------------------------ downtime (from the downtime screen and the trays)

    public DowntimeNotice? DowntimeNotice(uint sessionId, string? userSid)
    {
        var guard = _guardPolicy;
        var muted = _store.MutedAudio(sessionId);
        bool concerns = guard?.Policy.Downtime != null && guard.Matcher.AppliesToUser(userSid);
        // A session with audio still muted hears about it even after downtime, so that it gets unmuted.
        if (!concerns && muted.Count == 0) return null;
        var notice = concerns ? _engine.DowntimeNotice(userSid) : new DowntimeNotice();
        notice.MutedAudio = muted;
        return notice;
    }

    public async Task<(bool Ok, string Message)> UnlockWithPasswordAsync(uint sessionId, string? userSid, string? userName, string? password, int? minutes, DateTimeOffset? until)
    {
        // PBKDF2 takes a moment: off the pipe's thread.
        userName = Native.SessionUser(sessionId) ?? userName; // "PC\name", like the guard's events
        var result = await Task.Run(() => _engine.UnlockWithPassword(password, minutes, until, userSid, userName));
        if (result.Ok) _downtime.Changed();
        else _log.LogInformation("Unlock with password refused in session {Session}: {Message}", sessionId, result.Message);
        return (result.Ok, result.Message);
    }

    TurnedOff? Off() => _serverPolicy is { } p ? _engine.OffNow(p) : null;

    public async Task<(bool Ok, string Message)> TurnOffAsync(uint sessionId, string? userSid, string? userName, string? password, int? minutes)
    {
        userName = Native.SessionUser(sessionId) ?? userName;
        var result = await Task.Run(() => _engine.TurnOffWithPassword(password, minutes, userSid, userName)); // PBKDF2: off the pipe's thread
        if (!result.Ok) _log.LogInformation("Disable refused in session {Session}: {Message}", sessionId, result.Message);
        return (result.Ok, result.Message);
    }

    public void TurnOn(uint sessionId, string? userName) => _engine.TurnOn(Native.SessionUser(sessionId) ?? userName);

    public async Task<(bool Ok, string Message)> CheckPasswordAsync(uint sessionId, string? userSid, string? userName, string? password)
    {
        userName = Native.SessionUser(sessionId) ?? userName;
        var result = await Task.Run(() => _engine.CheckFamilyPassword(password, userSid, userName)); // PBKDF2: off the pipe's thread
        if (!result.Ok) _log.LogInformation("Password refused in session {Session}: {Message}", sessionId, result.Message);
        return (result.Ok, result.Message);
    }

    public LocalRequest? AskUnlock(uint sessionId, string? userSid, string? userName, int? minutes, string? note)
    {
        if (_guardPolicy is not { } guard || guard.Policy.Downtime is not { Enabled: true } || !guard.Matcher.AppliesToUser(userSid)) return null;
        return _engine.AskUnlock(sessionId, userSid, Native.SessionUser(sessionId) ?? userName, minutes, note);
    }

    public string? AskYouTube(uint sessionId, string? userSid, string? userName, YouTubeAsk ask, string? note)
    {
        if (_guardPolicy is not { } guard) return "KidsCtrl isn't set up on this PC yet.";
        if (!YouTubeAsk.IsVideoId(ask.VideoId)) return "That isn't a YouTube video.";
        var req = _engine.AskYouTube(sessionId, userSid, Native.SessionUser(sessionId) ?? userName, ask, note);
        _log.LogInformation("YouTube ask {Request} for video {Video} ({Scope}) in session {Session}", req.Id, ask.VideoId, ask.Scope, sessionId);
        return req.State == LocalRequestState.Failed ? "Error, couldn't send the request: " + req.Message : null;
    }

    public async Task<(bool Ok, string Message)> ApproveYouTubeAsync(uint sessionId, string? userSid, string? userName, string? password, YouTubeAsk ask)
    {
        userName = Native.SessionUser(sessionId) ?? userName;
        // PBKDF2 takes a moment: off the pipe's thread.
        var result = await Task.Run(() => _engine.ApproveYouTubeWithPassword(password, ask, ask.ApprovedOnPc ?? YouTubeAsk.ScopeVideo, sessionId, userSid, userName));
        if (result.Ok) _tray.BroadcastExtensionConfig();
        else _log.LogInformation("YouTube approval with the password refused in session {Session}: {Message}", sessionId, result.Message);
        return (result.Ok, result.Message);
    }

    public List<YouTubeAskState> YouTubeAsks(string? userSid) => _engine.YouTubeAsks(userSid, _guardPolicy?.Policy);

    public Task<(string? Url, string? Error)> ChatLinkAsync(string? userSid, string? userName, CancellationToken ct) =>
        string.IsNullOrEmpty(userSid) ? Task.FromResult<(string?, string?)>((null, "Nobody is signed in to Windows here."))
            : _engine.ChatLinkAsync(userSid, userName, ct);

    public void DowntimeShown(uint sessionId, bool onTop) => _downtime.Shown(sessionId, onTop);

    public void AudioMuted(uint sessionId, List<string> audioSessions) => _store.SetMutedAudio(sessionId, audioSessions);

    public async Task PrepareUninstallAsync()
    {
        _log.LogWarning("KidsCtrl is being uninstalled by an administrator");
        _expectedStop = ServiceRun.Uninstall;
        _expectedStopUntil = DateTimeOffset.UtcNow.AddMinutes(2);
        // The Windows policies KidsCtrl set in the child accounts go too (Command Prompt opens again).
        try { _userPolicies.RemoveAll(); }
        catch (Exception ex) { _log.LogWarning("Removing Windows' policies from the child accounts failed: {Error}", ex.Message); }
        // The trays go too, and are not started again.
        _keeper.Dispose();
        _tray.SendExitToTrays();
        _engine.Enqueue(new AgentEvent { Type = EventTypes.Uninstalled, Message = "An administrator uninstalled KidsCtrl on this PC." });
        await _engine.FlushAsync(TimeSpan.FromSeconds(10));
    }

    public async Task<(bool Ok, string Message)> RegisterAsync(string serverUrl, string code, List<string>? children, bool? installExtension, bool? installFirefox)
    {
        try
        {
            // The setup window's choices: the children (the person installing is the parent) and the YouTube extension.
            // Without a list of children (the CLI), the server makes the standard accounts children.
            List<DeviceUser>? users = null;
            if (children != null && SystemFacts.LocalUsers() is { } local)
            {
                var chosen = children.ToHashSet(StringComparer.OrdinalIgnoreCase);
                users = local.Select(u => { u.IsChild = chosen.Contains(u.Sid); return u; }).ToList();
            }
            var reg = await _engine.RegisterAsync(serverUrl, code, users, installExtension, installFirefox: installFirefox);
            _ = RunFullScan(_stopping?.Token ?? CancellationToken.None);
            return (true, $"This PC is now paired with {reg.ServerUrl}.");
        }
        catch (PairingException ex)
        {
            _log.LogWarning("Pairing with {Server} failed: {Error}{Detail}", serverUrl, ex.Message, ex.Detail is { } d ? " (" + d + ")" : "");
            return (false, ex.Message);
        }
        catch (ServerRejectedException ex)
        {
            _log.LogWarning("Pairing with {Server} failed: {Error}", serverUrl, ex.Message);
            return (false, ex.Message);
        }
        catch (Exception ex) { _log.LogError(ex, "Pairing failed"); return (false, "Pairing failed: " + ex.Message); }
    }

    // ------------------------------------------------------------------ scanning

    DateTimeOffset? LastFullScan() => Timestamps.TryParse(_store.GetMeta(LastFullScanKey));

    bool FullScanDue() => _engine.Registered && LastFullScan() is null;

    /// <summary>
    /// One full scan at a time: a request while one is queued or running is covered by it. A running install check
    /// finishes first. The server hears the progress every 15 s. <paramref name="reportOnly"/>: a rescan for review, which
    /// agent.db keeps nothing from, so a program it finds still reaches the list when it first runs.
    /// </summary>
    async Task RunFullScan(CancellationToken ct, bool reportOnly = false)
    {
        if (Interlocked.CompareExchange(ref _fullScanQueued, 1, 0) != 0) return;
        try { await _scanLock.WaitAsync(ct); }
        catch (OperationCanceledException) { Interlocked.Exchange(ref _fullScanQueued, 0); return; }
        _scanning = true;
        Volatile.Write(ref _scanStartedMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _engine.StatusChanged();
        using var progress = new Timer(_ => _engine.StatusChanged(), null, ScanProgressEvery, ScanProgressEvery);
        try
        {
            var report = await InventoryScanner.RunInBackground(() =>
            {
                RefreshWindowsPackages();
                var r = _scanner.FullScan(ct, keep: !reportOnly);
                _installs.Check();
                return r;
            });
            if (reportOnly)
            {
                report.ReportOnly = true;
                report.Removed = [];
                _engine.EnqueueInventory(report);
                _engine.Enqueue(new AgentEvent { Type = EventTypes.ScanFinished, Count = report.Programs.Count });
                _log.LogInformation("Sent the results of a parent's scan ({Count} programs) for them to look at", report.Programs.Count);
                return;
            }
            _installs.Tag(report.Programs);
            report.WindowsPackages = WindowsPackagesForReport(full: true);
        // A full report replaces the queued ones and carries everything, so every row is now reported.
            _engine.EnqueueInventory(report);
            WindowsPackagesReported(report);
            _store.MarkReported(report.Programs.Select(p => p.Path));
            _store.RemoveInventory(report.Removed);
            _store.SetMeta(LastFullScanKey, Timestamps.ToText(DateTimeOffset.UtcNow));
            _engine.Enqueue(new AgentEvent { Type = EventTypes.ScanFinished, Count = report.Programs.Count });
            _log.LogInformation("Reported a full inventory of {Count} programs", report.Programs.Count);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log.LogError(ex, "Full scan failed"); }
        finally
        {
            progress.Change(Timeout.Infinite, Timeout.Infinite);
            _scanning = false;
            Volatile.Write(ref _scanStartedMs, 0);
            _scanLock.Release();
            Interlocked.Exchange(ref _fullScanQueued, 0);
            _engine.StatusChanged();
        }
    }

    /// <summary>
    /// Every minute: what was installed or removed, and during an allowed install what it created
    /// (<see cref="InventoryScanner.CheckInstalls"/>). Then reports what agent.db holds as not yet reported.
    /// </summary>
    async Task RunInstallCheck(CancellationToken ct)
    {
        if (!_engine.Registered || LastFullScan() is null) return; // the first full scan reports everything
        if (!await _scanLock.WaitAsync(0)) return;
        try
        {
            var removed = await InventoryScanner.RunInBackground(() =>
            {
                if (!_scanner.CheckInstalls(_installs.Since, ct)) return new List<string>();
                RefreshWindowsPackages();
                return _scanner.GoneFiles();
            });
            // Attribute what a running install brought before the report, so that the server knows it is not "new".
            if (_installs.Since != null) await InventoryScanner.RunInBackground(_installs.Check);
            var added = _store.UnreportedItems();
            var windows = WindowsPackagesForReport(full: false);
            if (added.Count == 0 && removed.Count == 0 && windows is null) return;
            _installs.Tag(added);
            var delta = new InventoryReport { Full = false, ScannedAt = DateTimeOffset.UtcNow, Programs = added, Removed = removed, WindowsPackages = windows };
            _engine.EnqueueInventory(delta);
            WindowsPackagesReported(delta);
            _store.MarkReported(added.Select(p => p.Path));
            _store.RemoveInventory(removed);
            _log.LogInformation("Reported {Added} new or changed programs and {Removed} removed ones", added.Count, removed.Count);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log.LogWarning("The check for newly installed programs failed: {Error}", ex.Message); }
        finally { _scanLock.Release(); }
    }
}
