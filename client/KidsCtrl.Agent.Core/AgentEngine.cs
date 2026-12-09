using System.IO.Compression;
using System.Net.WebSockets;
using System.Text;
using KidsCtrl.Shared;
using Microsoft.Extensions.Logging;

namespace KidsCtrl.Agent.Core;

/// <summary>What the Windows service, or a test, plugs into the engine.</summary>
public interface IAgentHost
{
    string AgentVersion { get; }
    string DeviceName { get; }
    OsInfo? GetOsInfo();
    /// <summary>The stored policy at start, then each new verified revision.</summary>
    void ApplyPolicy(Policy policy);
    /// <summary>Trays, guard, scans. The engine fills in versions and the revision.</summary>
    AgentStatus DescribeStatus();
    /// <summary>Results for the parent to review (<paramref name="reportOnly"/>), or a fresh inventory.</summary>
    void RescanRequested(bool reportOnly);
    /// <summary>Tell the child's tray.</summary>
    void RequestChanged(LocalRequest request);
    /// <summary>Connected, disconnected, paired or unpaired: refresh the trays.</summary>
    void ConnectionChanged();
    /// <summary>An install's rules moved into or out of the policy in force, so the guard's rules must be built again.</summary>
    void InstallsChanged() { }
    /// <summary>The PC's own log files, for a parent's bug report. Missing ones are skipped.</summary>
    IEnumerable<string> LogFiles() => [];
}

public sealed class EngineOptions
{
    /// <summary>For a new policy and request answers while the WebSocket is down.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>While the WebSocket is down.</summary>
    public TimeSpan RequestPollInterval { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>For event de-duplication windows. Tests use a fake one.</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;
    /// <summary>How often changed usage totals are sent while the PC is in use.</summary>
    public TimeSpan UsageInterval { get; set; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// The agent's link to its server, in two loops:
///   - the socket loop keeps the WebSocket open. Its messages only nudge ("fetch policy 12", "request X decided").
///   - the sync loop does all REST traffic, one thing at a time: fetch and verify the policy, send the outbox (events,
///     inventory, requests, which survive restarts), check open requests, and send changed usage totals.
/// Offline, the last verified policy stays in force and the outbox waits.
/// </summary>
public sealed class AgentEngine : IAsyncDisposable
{
    /// <summary>A queued item that the server keeps failing on (5xx) is dropped after this many attempts.</summary>
    const int MaxAttempts = 20;
    /// <summary>Per report and kind. A PC that was offline for days sends several reports.</summary>
    const int MaxUsageRows = 2000;

    readonly AgentStore _store;
    readonly IAgentHost _host;
    readonly ILogger _log;
    readonly EngineOptions _options;
    readonly EventFolder _folder;
    readonly AsyncSignal _syncSignal = new();
    readonly AsyncSignal _registrationSignal = new();
    readonly object _stateLock = new();
    readonly SemaphoreSlim _socketSendLock = new(1, 1);
    CancellationTokenSource? _cts;
    Task? _socketLoop, _syncLoop;
    ServerLink? _link;
    string? _linkFor;
    ClientWebSocket? _socket;
    long _wantRevision;
    volatile bool _statusDirty = true;
    volatile bool _reconnected;
    // Set when the WebSocket connects, so that answers given while it was down are fetched at once.
    volatile bool _pollRequestsNow;
    int _usageDue;                      // 1: send the changed usage totals on the next sync
    long _lastUsageSendMs;              // Unix ms of the last attempt
    long _usageRefusedUntilMs;          // a server without the usage endpoint: do not ask again before this

    public AgentEngine(AgentStore store, IAgentHost host, ILogger log, EngineOptions? options = null)
    {
        _store = store;
        _host = host;
        _log = log;
        _options = options ?? new EngineOptions();
        _folder = new EventFolder(store, _options.Time);
        Allows = new TemporaryAllows(_options.Time);
        Limits = new LimitTracker(store, _options.Time);
    }

    /// <summary>Each child's time per category today, and where each category stands.</summary>
    public LimitTracker Limits { get; }

    /// <summary>In memory only (see <see cref="TemporaryAllows"/>).</summary>
    public TemporaryAllows Allows { get; }

    public Policy? Policy { get; private set; }
    public long Revision { get; private set; }
    public bool Connected { get; private set; }
    public string? LastError { get; private set; }
    /// <summary>Removed on the parent page. The last policy stays in force.</summary>
    public bool DeviceRemoved { get; private set; }
    public DateTimeOffset? LastSync { get; private set; }
    public Registration? Registration => _store.GetRegistration();
    /// <summary>Cheap enough for every process start, because it does not decrypt the token.</summary>
    public bool Registered => _store.GetMeta("token") is { Length: > 0 };

    // ------------------------------------------------------------------ lifecycle

    public Task StartAsync(CancellationToken ct = default)
    {
        CheckRegistration();
        LoadStoredPolicy();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _socketLoop = Task.Run(() => SocketLoop(_cts.Token));
        _syncLoop = Task.Run(() => SyncLoop(_cts.Token));
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is null) return;
        _cts.Cancel();
        try { if (_socket is { } ws) ws.Abort(); } catch { }
        foreach (var t in new[] { _socketLoop, _syncLoop })
            if (t != null) try { await t; } catch { }
        _link?.Dispose();
        _cts.Dispose();
        _cts = null;
    }

    /// <summary>
    /// Re-saves the registration so that the token uses the current DPAPI scope. A token that cannot be decrypted (agent.db
    /// copied from another PC) makes the pairing forgotten, so the PC shows as not set up instead of never connecting.
    /// The last policy stays.
    /// </summary>
    void CheckRegistration()
    {
        try
        {
            if (_store.GetRegistration() is { Token.Length: > 0 } reg) _store.SaveRegistration(reg);
        }
        catch (Exception ex)
        {
            _log.LogError("The device token can't be decrypted on this PC ({Error}). Pair this PC again.", ex.Message);
            _store.ClearRegistration();
        }
    }

    /// <summary>So that enforcement starts before the server is reachable.</summary>
    void LoadStoredPolicy()
    {
        var stored = _store.GetPolicy();
        var key = _store.GetMeta("policy_key");
        if (stored is null || key is null) return;
        try
        {
            var policy = Verify(stored.Value.Envelope, key, _store.GetMeta("device_id"));
            Adopt(policy);
            _log.LogInformation("Loaded stored policy revision {Revision}", policy.Revision);
        }
        catch (PolicySignatureException ex)
        {
            // The stored copy was changed on disk. The server's copy replaces it on the next sync.
            _log.LogWarning("Stored policy rejected: {Error}", ex.Message);
            Enqueue(new AgentEvent { Type = EventTypes.Tamper, Message = "The policy stored on the PC failed its signature check: " + ex.Message });
        }
    }

    static Policy Verify(SignedPolicy env, string publicKey, string? deviceId)
    {
        using var key = PolicySigning.ImportPublicKey(publicKey);
        var policy = PolicySigning.Verify(env, key);
        if (deviceId != null && policy.DeviceId != deviceId)
            throw new PolicySignatureException($"The policy is for PC {policy.DeviceId}, not this PC ({deviceId}).");
        return policy;
    }

    void Adopt(Policy policy)
    {
        var logging = Policy is null ? null : Logging;
        Policy = policy;
        LoggingChanged(logging);
        Revision = policy.Revision;
        MarkInstallsInPolicy(policy);
        // The server has the tray's Disable/Enable now, so its policy says what is in force.
        if (PcOff is { Revision: long sent } && policy.Revision >= sent) _store.SetMeta(PcOffKey, null);
        _host.ApplyPolicy(policy);
        _statusDirty = true;
    }

    // ------------------------------------------------------------------ pairing

    /// <summary>See <see cref="ServerLink.EnrollAsync"/>. Starts syncing with the server.</summary>
    public async Task<Registration> RegisterAsync(string serverUrl, string code, List<DeviceUser>? users = null, bool? installYouTubeExtension = null,
        CancellationToken ct = default, bool? installFirefox = null)
    {
        var result = await ServerLink.EnrollAsync(serverUrl, code,
            new EnrollRequest { DeviceName = _host.DeviceName, Os = _host.GetOsInfo(), Users = users, InstallYouTubeExtension = installYouTubeExtension,
                InstallFirefox = installFirefox },
            _host.AgentVersion, ct);
        var reg = result.Registration;
        List<LocalRequest> abandoned;
        lock (_stateLock)
        {
            var previousDevice = _store.GetMeta("device_id");
            _store.ClearRegistration();
            _store.SaveRegistration(reg);
            // Pairing always makes a new PC on the server, with revisions from 1 again. The stored policy belongs to the old
            // PC (or a server with another key), so it is dropped. The policy in memory stays until the new one arrives.
            if (previousDevice != reg.DeviceId || _store.GetMeta("policy_key") != reg.PolicyPublicKey) _store.ClearPolicy();
            _store.SetMeta("policy_key", reg.PolicyPublicKey);
            _store.SetMeta("device_id", reg.DeviceId);
            DeviceRemoved = false;
            LastError = null;
            Allows.Clear();
            Revision = _store.GetPolicy()?.Revision ?? 0;
            Interlocked.Exchange(ref _wantRevision, 0);
            // Requests sent to the old PC cannot be answered through the new one.
            abandoned = _store.UnfinishedRequests();
            foreach (var req in abandoned)
            {
                req.State = LocalRequestState.Failed;
                req.Message = "This PC was paired again. Ask again.";
                _store.SaveRequest(req);
            }
        }
        foreach (var req in abandoned) _host.RequestChanged(req);
        // The open WebSocket belongs to the old PC: drop it so the socket loop connects as the new one.
        try { _socket?.Abort(); } catch { }
        _log.LogInformation("Paired with {Server} as {Device}{Pin}; its certificate: {Certificate}", reg.ServerUrl, reg.DeviceId,
            reg.ServerKeyPin is null ? " (publicly trusted certificate)" : " (server key pinned)", result.Certificate ?? "unknown");
        _registrationSignal.Set();
        _syncSignal.Set();
        _host.ConnectionChanged();
        return reg;
    }

    ServerLink? Link()
    {
        var reg = _store.GetRegistration();
        if (reg is null || reg.Token.Length == 0) return null;
        var id = reg.DeviceId + "|" + reg.ServerUrl + "|" + reg.ServerKeyPin;
        lock (_stateLock)
        {
            if (_link is null || _linkFor != id)
            {
                _link?.Dispose();
                _link = new ServerLink(reg, _host.AgentVersion);
                _linkFor = id;
            }
            return _link;
        }
    }

    /// <summary>
    /// Downloads the server's setup into <paramref name="path"/>. Only the server's own download, and only the file that
    /// the signed policy names by its SHA-256. Anything else is deleted and refused (InvalidDataException).
    /// </summary>
    public async Task DownloadUpdateAsync(ClientUpdate update, string path, CancellationToken ct)
    {
        if (!update.Url.StartsWith("/download/", StringComparison.Ordinal))
            throw new InvalidDataException($"{update.Url} isn't one of the server's downloads.");
        var link = Link() ?? throw new InvalidOperationException("This PC isn't paired.");
        var sha = await link.DownloadAsync(update.Url, path, ct);
        if (string.Equals(sha, update.Sha256, StringComparison.OrdinalIgnoreCase)) return;
        File.Delete(path);
        throw new InvalidDataException($"The download isn't the setup the server named (its SHA-256 is {sha}, not {update.Sha256}).");
    }

    // ------------------------------------------------------------------ what the host sends

    /// <summary>Repeats of a block or would-block are folded (see <see cref="EventFolder"/>).</summary>
    public void Enqueue(AgentEvent e)
    {
        var send = _folder.Admit(e);
        foreach (var ev in send) _store.Enqueue("event", KcJson.Serialize(ev));
        if (send.Count > 0) _syncSignal.Set();
    }

    /// <summary>A full report replaces the queued reports it supersedes. A rescan for review supersedes none.</summary>
    public void EnqueueInventory(InventoryReport report)
    {
        if (report.Full && !report.ReportOnly) _store.RemoveOutboxKind("inventory");
        _store.Enqueue("inventory", KcJson.Serialize(report));
        _syncSignal.Set();
    }

    /// <summary>
    /// Queues a request for a closed program. If the same user already has an open request for it, that one is returned.
    /// </summary>
    public LocalRequest AskParents(BlockRecord block, string? note)
    {
        if (block.Notice.Limit is { } limit) return AskTime(block.SessionId, block.UserSid, block.UserName, limit, block.Program, block.Notice.BlockId);
        lock (_stateLock)
        {
            // Offline, a request waits in the outbox, but a PC the server no longer knows can never deliver it.
            bool undeliverable = DeviceRemoved || !Registered;
            var open = undeliverable ? null : _store.FindOpenRequest(block.Program.Path, block.UserSid);
            if (open != null)
            {
                if (open.BlockId != block.Notice.BlockId)
                {
                    open.BlockId = block.Notice.BlockId;
                    _store.SaveRequest(open);
                }
                return open;
            }
            var now = DateTimeOffset.UtcNow;
            var req = new LocalRequest
            {
                Id = Guid.NewGuid().ToString("N"),
                BlockId = block.Notice.BlockId,
                SessionId = block.SessionId,
                UserSid = block.UserSid,
                State = LocalRequestState.Sending,
                Created = now,
                AppUserModelId = block.Notice.AppUserModelId,
                Request = new UnblockRequest
                {
                    Time = now,
                    UserSid = block.UserSid,
                    UserName = block.UserName,
                    Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
                    BlockedByRuleId = block.RuleId,
                    BlockedByRuleText = block.RuleText,
                    Reason = block.Notice.Reason,
                    Program = block.Program,
                    StartedBy = block.StartedBy,
                },
            };
            req.Request.Id = req.Id;
            if (undeliverable)
            {
                req.State = LocalRequestState.Failed;
                req.Message = RemovedMessage;
                _store.SaveRequest(req);
                return req;
            }
            _store.SaveRequest(req);
            _store.Enqueue("request", req.Id);
            _syncSignal.Set();
            return req;
        }
    }

    // ------------------------------------------------------------------ time limits

    /// <summary>Asks for more time count per day on the limits' clock.</summary>
    DateTimeOffset StartOfToday()
    {
        var local = TimeZoneInfo.ConvertTime(Now, Limits.Zone(Policy));
        return new DateTimeOffset(local.Date, local.Offset);
    }

    /// <summary>Answered or not.</summary>
    public LocalRequest? TodaysTimeAsk(string categoryId, string? userSid) => _store.LatestTimeRequest(categoryId, userSid, StartOfToday());

    /// <summary>Null when the policy has no such category.</summary>
    LimitAsk? KnownCategory(LimitAsk limit) =>
        Policy?.Limits?.Categories.FirstOrDefault(c => c.Id == limit.CategoryId) is { } c ? new LimitAsk { CategoryId = c.Id, Name = c.Name } : null;

    /// <summary>
    /// "Ask for more time" from a limit card or Firefox's limit page: one waiting ask per category and day. An answered one
    /// can be asked again. The parent chooses how much.
    /// </summary>
    public LocalRequest AskTime(uint sessionId, string? userSid, string? userName, LimitAsk limit, InventoryItem? program, string? blockId)
    {
        lock (_stateLock)
        {
            bool undeliverable = DeviceRemoved || !Registered;
            var category = KnownCategory(limit) ?? new LimitAsk { CategoryId = limit.CategoryId, Name = limit.Name };
            if (!undeliverable && _store.LatestTimeRequest(category.CategoryId, userSid, StartOfToday()) is { State: LocalRequestState.Sending or LocalRequestState.Waiting } open)
            {
                if (blockId != null && open.BlockId != blockId) { open.BlockId = blockId; _store.SaveRequest(open); }
                return open;
            }
            var now = Now;
            var req = new LocalRequest
            {
                Id = Guid.NewGuid().ToString("N"), BlockId = blockId ?? "", SessionId = sessionId, UserSid = userSid,
                State = LocalRequestState.Sending, Created = now,
                Request = new UnblockRequest
                {
                    Kind = RequestKinds.Time, Time = now, UserSid = userSid, UserName = userName, Limit = category,
                    Program = program ?? new InventoryItem(),
                },
            };
            req.Request.Id = req.Id;
            if (undeliverable)
            {
                req.State = LocalRequestState.Failed;
                req.Message = Registered ? RemovedMessage : "this PC isn't set up yet.";
                _store.SaveRequest(req);
                return req;
            }
            _store.SaveRequest(req);
            _store.Enqueue("request", req.Id);
            _syncSignal.Set();
            return req;
        }
    }

    /// <summary>
    /// A parent at the PC gives <paramref name="minutes"/> more today with the unlock password. It counts at once, and the
    /// server is told through an already approved request. Works offline.
    /// </summary>
    public (UnlockResult Result, LocalRequest? Request) AddTimeWithPassword(string? password, LimitAsk limit, int minutes, uint sessionId,
        string? userSid, string? userName, InventoryItem? program = null, string? blockId = null)
    {
        if (KnownCategory(limit) is not { } category) return (new(false, "This time limit doesn't exist any more."), null);
        if (userSid is null) return (new(false, "Time limits don't apply to this account."), null);
        if (minutes < 1 || minutes > LimitRules.RestOfDay) return (new(false, "Choose how much time to add."), null);
        if (FamilyPasswordHash is not { } hash) return (new(false, "Error, no unlock password set."), null);
        var now = Now;
        if (CheckPassword(password, hash, now, userSid, userName) is { } refused) return (refused, null);

        LocalRequest req;
        lock (_stateLock)
        {
            req = _store.LatestTimeRequest(category.CategoryId, userSid, StartOfToday()) is { State: LocalRequestState.Sending or LocalRequestState.Waiting } open
                ? open
                : new LocalRequest
                {
                    Id = Guid.NewGuid().ToString("N"), BlockId = blockId ?? "", SessionId = sessionId, UserSid = userSid, Created = now,
                    Request = new UnblockRequest { Kind = RequestKinds.Time, Time = now, UserSid = userSid, UserName = userName, Program = program ?? new InventoryItem() },
                };
            req.Request.Id = req.Id;
            if (blockId != null) req.BlockId = blockId;
            req.Request.Limit = new LimitAsk { CategoryId = category.CategoryId, Name = category.Name, AddedOnPc = minutes };
            req.State = LocalRequestState.Approved;
            req.Message = $"{LimitRules.Minutes(minutes)} more, added with the unlock password.";
            _store.AddLimitGrant(new ExtraTime { Id = req.Id, Day = Limits.Today(Policy), UserSid = userSid, CategoryId = category.CategoryId, Minutes = minutes }, now);
            _store.SaveRequest(req);
            // Sending the request again with AddedOnPc is safe, because it is the same request.
            if (Registered && !DeviceRemoved) { _store.Enqueue("request", req.Id); _syncSignal.Set(); }
        }
        _log.LogInformation("{Minutes} added to {Category} with the unlock password for {User}", LimitRules.Minutes(minutes), category.Name, userName);
        Enqueue(new AgentEvent
        {
            Type = EventTypes.Limit, UserSid = userSid, UserName = userName,
            Message = $"{LimitRules.Minutes(minutes)} more of {category.Name} today, added with the unlock password",
        });
        StatusChanged();
        return (new(true, minutes >= LimitRules.RestOfDay ? $"No limit for {category.Name} for the rest of the day." : $"{LimitRules.Minutes(minutes)} added to {category.Name}."), req);
    }

    // ------------------------------------------------------------------ downtime

    const string UnlockFailuresKey = "unlock_failures";      // "<count> <time of the last wrong password>"
    const string UnlockRefusedUntilKey = "unlock_refused_until";
    /// <summary>Wrong passwords further apart than this do not add up.</summary>
    static readonly TimeSpan FailuresForget = TimeSpan.FromDays(1);
    /// <summary>Tries sent at once are checked one after another.</summary>
    readonly object _passwordLock = new();
    /// <summary>The downtime screen shows the latest "Ask to unlock" while it is this recent.</summary>
    static readonly TimeSpan AskShownFor = TimeSpan.FromHours(12);

    DateTimeOffset Now => _options.Time.GetUtcNow();

    /// <summary>The schedule's own time zone, or the PC's if this PC does not know it.</summary>
    public TimeZoneInfo ScheduleZone => Policy?.Downtime is { } d ? DowntimeRules.Zone(d, _options.Time.LocalTimeZone) : _options.Time.LocalTimeZone;

    /// <summary>The policy's schedule and unlocks, and the password unlocks given on this PC.</summary>
    public DowntimeState Downtime()
    {
        var now = Now;
        var settings = Policy?.Downtime;
        return DowntimeRules.Evaluate(settings, now, _options.Time.LocalTimeZone, settings is { Enabled: true } ? _store.Grants(now) : null);
    }

    /// <summary>The host adds the muted audio.</summary>
    public DowntimeNotice DowntimeNotice(string? userSid, DowntimeState? state = null)
    {
        var now = Now;
        var latest = _store.LatestUnlockRequest(userSid);
        return new DowntimeNotice
        {
            State = state ?? Downtime(),
            ClockOffsetMinutes = (int)ScheduleZone.GetUtcOffset(now).TotalMinutes,
            PasswordSet = Policy?.Downtime?.UnlockPasswordHash != null,
            PasswordLockedUntil = PasswordRefusedUntil(now),
            CanAsk = Registered && !DeviceRemoved,
            Connected = Connected,
            Ask = latest is { } r && now - r.Created < AskShownFor
                ? new UnlockAsk { RequestId = r.Id, Time = r.Created, State = r.State, Minutes = r.Request.Minutes, Message = r.Message }
                : null,
        };
    }

    DateTimeOffset? PasswordRefusedUntil(DateTimeOffset now) =>
        Timestamps.TryParse(_store.GetMeta(UnlockRefusedUntilKey)) is { } t && t > now ? t : null;

    /// <summary>On the schedule's clock, for messages: "16:15".</summary>
    string ScheduleTime(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, ScheduleZone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    public sealed record UnlockResult(bool Ok, string Message);

    /// <summary>
    /// The downtime screen's "Unlock with password". Only the hash is on the PC, in the signed policy. Works offline. See
    /// <see cref="CheckPassword"/> for the wrong-password lockout.
    /// </summary>
    public UnlockResult UnlockWithPassword(string? password, int? minutes, DateTimeOffset? until, string? userSid, string? userName)
    {
        var now = Now;
        var settings = Policy?.Downtime;
        if (settings is not { Enabled: true }) return new(false, "Downtime is off on this PC.");
        if (settings.UnlockPasswordHash is not { } hash) return new(false, "Error, no unlock password set.");
        DateTimeOffset end;
        if (minutes is { } m && until is null)
        {
            if (m < 1 || m > DowntimeRules.MaxPasswordUnlock.TotalMinutes) return new(false, $"Choose between 1 minute and {DowntimeRules.MaxPasswordUnlock.TotalHours:0} hours.");
            end = now.AddMinutes(m);
        }
        else if (until is { } u && minutes is null)
        {
            if (u <= now) return new(false, "That time has already passed.");
            if (u > now + DowntimeRules.MaxPasswordUnlock) return new(false, $"The password unlocks for at most {DowntimeRules.MaxPasswordUnlock.TotalHours:0} hours.");
            end = u;
        }
        else return new(false, "Choose how long.");

        if (CheckPassword(password, hash, now, userSid, userName) is { } wrong) return wrong;

        lock (_stateLock) _store.AddGrant(new DowntimeGrant { Created = now, Until = end, UserSid = userSid, UserName = userName });
        _log.LogInformation("Downtime unlocked with the password until {Until} by {User}", end, userName);
        Enqueue(new AgentEvent
        {
            Type = EventTypes.Downtime, Reason = DowntimeEvents.PasswordUnlock, UserSid = userSid, UserName = userName,
            Message = $"Unlocked with the password until {ScheduleTime(end)}",
        });
        StatusChanged();
        return new(true, "Unlocked.");
    }

    /// <summary>The tray asks it before it offers "Delay next downtime". Same wrong-password count.</summary>
    public UnlockResult CheckFamilyPassword(string? password, string? userSid, string? userName) =>
        FamilyPasswordHash is not { } hash ? new(false, "Error, no unlock password set.")
            : CheckPassword(password, hash, Now, userSid, userName) ?? new(true, "");

    /// <summary>
    /// Null when the password is right (the wrong-password count resets), else why not. After
    /// <see cref="DowntimeRules.FreeTries"/> wrong tries in a row it is refused for a while, longer each time. The count is
    /// in agent.db, so a restart does not reset it. One check at a time, so that parallel tries are all counted.
    /// </summary>
    UnlockResult? CheckPassword(string? password, string hash, DateTimeOffset now, string? userSid, string? userName)
    {
        lock (_passwordLock)
        {
            if (PasswordRefusedUntil(now) is { } refused) return new(false, $"Too many wrong passwords. Try again {DowntimeRules.In(refused - now)}.");
            if (string.IsNullOrEmpty(password) || password.Length > DowntimeRules.MaxPasswordLength || !PasswordHash.Verify(password, hash))
            {
                int failures;
                TimeSpan wait;
                lock (_stateLock)
                {
                    var stored = (_store.GetMeta(UnlockFailuresKey) ?? "").Split(' ', 2);
                    failures = int.TryParse(stored[0], out var f) && stored.Length == 2 && Timestamps.TryParse(stored[1]) is { } last && now - last < FailuresForget ? f : 0;
                    failures++;
                    _store.SetMeta(UnlockFailuresKey, $"{failures} {Timestamps.ToText(now)}");
                    wait = DowntimeRules.Lockout(failures);
                    if (wait > TimeSpan.Zero) _store.SetMeta(UnlockRefusedUntilKey, Timestamps.ToText(now + wait));
                }
                if (wait == TimeSpan.Zero)
                {
                    var left = DowntimeRules.FreeTries - failures;
                    return new(false, $"Wrong password. {left} {(left == 1 ? "try" : "tries")} left.");
                }
                Enqueue(new AgentEvent
                {
                    Type = EventTypes.Downtime, Reason = DowntimeEvents.WrongPassword, UserSid = userSid, UserName = userName,
                    Message = $"{failures} wrong passwords in a row. The password is locked for {wait.TotalMinutes:0} min",
                });
                return new(false, $"Wrong password. Too many tries: try again {DowntimeRules.In(wait)}.");
            }
            lock (_stateLock)
            {
                _store.SetMeta(UnlockFailuresKey, null);
                _store.SetMeta(UnlockRefusedUntilKey, null);
            }
            return null;
        }
    }

    // ------------------------------------------------------------------ YouTube asks (the Firefox extension's "Ask a parent")

    /// <summary>How long the extension keeps showing a YouTube ask's answer.</summary>
    public static readonly TimeSpan YouTubeAskShownFor = TimeSpan.FromDays(7);

    // ------------------------------------------------------------------ the tray's Disable / Enable

    /// <summary>
    /// The tray's Disable or Enable, in force at once and kept in agent.db until a policy from the server carries it
    /// (<see cref="Revision"/>), so that it works offline.
    /// </summary>
    public sealed class TrayOff
    {
        public bool Off { get; set; }
        public DateTimeOffset Since { get; set; }
        public DateTimeOffset? Until { get; set; }
        public string? UserName { get; set; }
    /// <summary>Null while not sent yet.</summary>
        public long? Revision { get; set; }
    }

    const string PcOffKey = "tray_off";
    TrayOff? PcOff => _store.GetMeta(PcOffKey) is { } json ? KcJson.Deserialize<TrayOff>(json) : null;

    /// <summary>The tray's Disable/Enable until the server has it, else <paramref name="policy"/>'s.</summary>
    public TurnedOff? OffNow(Policy policy)
    {
        var off = PcOff is { } pc ? (pc.Off ? new TurnedOff { Since = pc.Since, Until = pc.Until } : null) : policy.Off;
        return off?.InForceAt(Now) == true ? off : null;
    }

    /// <summary>Off for <paramref name="minutes"/> (null: until turned back on).</summary>
    public UnlockResult TurnOffWithPassword(string? password, int? minutes, string? userSid, string? userName)
    {
        var now = Now;
        if (FamilyPasswordHash is not { } hash) return new(false, "Error, no unlock password set.");
        if (minutes is < 1 || minutes > TurnedOff.Longest.TotalMinutes)
            return new(false, $"Choose between 1 minute and {TurnedOff.Longest.TotalDays:0} days, or until it's turned back on.");
        if (CheckPassword(password, hash, now, userSid, userName) is { } wrong) return wrong;
        SetPcOff(new TrayOff { Off = true, Since = now, Until = minutes is { } m ? now.AddMinutes(m) : null, UserName = userName });
        return new(true, "");
    }

    /// <summary>Back on at once. No password, because it only gives the rules back.</summary>
    public void TurnOn(string? userName)
    {
        if (Policy is { } p && OffNow(p) != null) SetPcOff(new TrayOff { Off = false, Since = Now, UserName = userName });
    }

    void SetPcOff(TrayOff? pc)
    {
        lock (_stateLock) _store.SetMeta(PcOffKey, pc is null ? null : KcJson.Serialize(pc));
        if (pc is { Off: true })
            _log.LogInformation("Turned off with the tray's Disable {Until} by {User}",
                pc.Until is { } u ? "until " + u.ToLocalTime().ToString("g") : "until it's turned back on", pc.UserName);
        else if (pc != null) _log.LogInformation("Turned back on with the tray's Enable by {User}", pc.UserName);
        if (Policy is { } p) _host.ApplyPolicy(p);
        _statusDirty = true;
        _syncSignal.Set();
    }

    /// <summary>The policy that carries it then takes over (<see cref="Adopt"/>).</summary>
    async Task SendPcOff(ServerLink link, TrayOff pc, CancellationToken ct)
    {
        // It ran out while offline: nothing left to tell.
        if (pc.Off && pc.Until <= Now) { SetPcOff(null); return; }
        long revision;
        try { revision = await link.PutOffAsync(new PcTurnOff { Off = pc.Off, Until = pc.Until, UserName = pc.UserName }, ct); }
        catch (ServerRejectedException ex) when (ex.Status is >= 400 and < 500 and not 401 and not 426 and not 429)
        {
            _log.LogWarning("The server refused the tray's {Change}: {Error}", pc.Off ? "Disable" : "Enable", ex.Message);
            SetPcOff(null);
            return;
        }
        lock (_stateLock)
        {
            // A newer Disable/Enable that came while this one was on its way is sent next time.
            if (PcOff is not { Revision: null } now || now.Since != pc.Since) return;
            pc.Revision = revision;
            _store.SetMeta(PcOffKey, KcJson.Serialize(pc));
        }
        if (revision <= Revision) SetPcOff(null);   // nothing changed on the server (Enable when it was not off there)
        else await FetchPolicy(link, ct);
    }

    /// <summary>The policy's family section, else downtime's copy.</summary>
    string? FamilyPasswordHash => Policy?.Family?.UnlockPasswordHash ?? Policy?.Downtime?.UnlockPasswordHash;

    public bool FamilyPasswordSet => FamilyPasswordHash != null;

    static YouTubeAsk CleanAsk(YouTubeAsk a)
    {
        static string? C(string? s, int max) => s?.Trim() is { Length: > 0 } t ? (t.Length > max ? t[..max] : t) : null;
        return new YouTubeAsk
        {
            VideoId = a.VideoId?.Trim() ?? "", Title = C(a.Title, 300), ChannelId = C(a.ChannelId, 100), ChannelHandle = C(a.ChannelHandle, 100),
            ChannelName = C(a.ChannelName, 200), Scope = a.Scope == YouTubeAsk.ScopeChannel ? YouTubeAsk.ScopeChannel : YouTubeAsk.ScopeVideo,
        };
    }

    /// <summary>
    /// For the block page. Best effort and never queued: null offline or from a server that cannot say.
    /// </summary>
    public async Task<SiteInfo?> SiteInfoAsync(string host, CancellationToken ct)
    {
        if (Link() is not { } link) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        try { return await link.GetSiteInfoAsync(host, cts.Token); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or ServerRejectedException or System.Text.Json.JsonException)
        {
            _log.LogDebug("Site info for {Host}: {Error}", host, ex.Message);
            return null;
        }
    }

    /// <summary>A server answers 404 there to anything but a good code.</summary>
    const string ChatSignInPath = "chat/signin?c=";

    /// <summary>
    /// A sign-in address with a one-time code for this account, at this PC's server address, or why not. Never queued,
    /// because the child clicked and waits.
    /// </summary>
    public async Task<(string? Url, string? Error)> ChatLinkAsync(string userSid, string? userName, CancellationToken ct)
    {
        if (Link() is not { } link || _store.GetRegistration() is not { } reg) return (null, "This PC isn't paired with a KidsCtrl server.");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var code = await link.PostChatLinkAsync(new ChatLinkRequest { UserSid = userSid, UserName = userName }, cts.Token);
            return (new Uri(new Uri(reg.ServerUrl), ChatSignInPath + Uri.EscapeDataString(code)).ToString(), null);
        }
        catch (ServerRejectedException ex) when (ex.Status == 409) { return (null, ex.Message.Split(": ", 2) is [_, var why] ? why : ex.Message); }
        catch (ServerRejectedException ex) when (ex.Status == 404) { return (null, "The KidsCtrl server is too old for AI chat. Ask a parent to update it."); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or ServerRejectedException or System.Text.Json.JsonException)
        {
            _log.LogWarning("Asking the server for an AI chat link failed: {Error}", ex.Message);
            return (null, "The KidsCtrl server can't be reached right now. Try again in a moment.");
        }
    }

    public LocalRequest AskYouTube(uint sessionId, string? userSid, string? userName, YouTubeAsk ask, string? note)
    {
        ask = CleanAsk(ask);
        if (!YouTubeAsk.IsVideoId(ask.VideoId)) throw new ArgumentException("not a YouTube video ID");
        if (ask.Scope == YouTubeAsk.ScopeChannel && ask.ChannelKey is null) ask.Scope = YouTubeAsk.ScopeVideo;
        lock (_stateLock)
        {
            bool undeliverable = DeviceRemoved || !Registered;
            if (!undeliverable && _store.FindOpenYouTubeRequest(ask.VideoId, userSid) is { } open)
            {
                // Asking for the whole channel after the video (or a new note) updates the open ask.
                if (open.Request.YouTube is { } prev && (prev.Scope != ask.Scope || note != null && note != open.Request.Note) && open.State == LocalRequestState.Sending)
                {
                    open.Request.YouTube.Scope = ask.Scope;
                    open.Request.Note = note ?? open.Request.Note;
                    _store.SaveRequest(open);
                }
                return open;
            }
            var now = Now;
            var req = new LocalRequest
            {
                Id = Guid.NewGuid().ToString("N"),
                SessionId = sessionId,
                UserSid = userSid,
                State = LocalRequestState.Sending,
                Created = now,
                Request = new UnblockRequest
                {
                    Kind = RequestKinds.YouTube, Time = now, UserSid = userSid, UserName = userName, YouTube = ask,
                    Note = note?.Trim() is { Length: > 0 } n ? (n.Length > 500 ? n[..500] : n) : null,
                },
            };
            req.Request.Id = req.Id;
            if (undeliverable)
            {
                req.State = LocalRequestState.Failed;
                req.Message = Registered ? RemovedMessage : "this PC isn't set up yet.";
                _store.SaveRequest(req);
                return req;
            }
            _store.SaveRequest(req);
            _store.Enqueue("request", req.Id);
            _syncSignal.Set();
            return req;
        }
    }

    /// <summary>
    /// A parent at the PC approves a YouTube ask with the unlock password. It is allowed at once (a grant in agent.db
    /// until the policy carries it), and the server is told through an already approved request. Works offline.
    /// </summary>
    public UnlockResult ApproveYouTubeWithPassword(string? password, YouTubeAsk ask, string scope, uint sessionId, string? userSid, string? userName)
    {
        ask = CleanAsk(ask);
        if (!YouTubeAsk.IsVideoId(ask.VideoId)) return new(false, "That isn't a YouTube video.");
        scope = scope == YouTubeAsk.ScopeChannel ? YouTubeAsk.ScopeChannel : YouTubeAsk.ScopeVideo;
        if (scope == YouTubeAsk.ScopeChannel && ask.ChannelKey is null) return new(false, "Couldn't find this video's channel, so only the video can be allowed.");
        if (FamilyPasswordHash is not { } hash) return new(false, "Error, no unlock password set.");
        var now = Now;
        if (CheckPassword(password, hash, now, userSid, userName) is { } refused) return refused;

        ask.ApprovedOnPc = scope;
        lock (_stateLock)
        {
            _store.AddYouTubeGrant(ask, scope, now);
            var req = _store.FindOpenYouTubeRequest(ask.VideoId, userSid);
            if (req is null)
            {
                req = new LocalRequest
                {
                    Id = Guid.NewGuid().ToString("N"), SessionId = sessionId, UserSid = userSid, Created = now,
                    Request = new UnblockRequest { Kind = RequestKinds.YouTube, Time = now, UserSid = userSid, UserName = userName },
                };
                req.Request.Id = req.Id;
            }
            req.Request.YouTube = ask;
            req.State = LocalRequestState.Approved;
            req.Allowed = scope;
            req.Message = "Allowed with the unlock password.";
            _store.SaveRequest(req);
            // Sending the request again with ApprovedOnPc is safe, because it is the same request.
            if (Registered && !DeviceRemoved) { _store.Enqueue("request", req.Id); _syncSignal.Set(); }
        }
        _log.LogInformation("YouTube {Scope} {What} allowed with the unlock password by {User}", scope, scope == YouTubeAsk.ScopeChannel ? ask.ChannelKey : ask.VideoId, userName);
        return new(true, scope == YouTubeAsk.ScopeChannel ? $"{ask.ChannelName ?? "The channel"} is allowed." : "This video is allowed.");
    }

    // ------------------------------------------------------------------ the debugging log (the server's "View debugging logs")

    const string LogKind = "log";
    long _logsRefusedUntilMs;   // a server without the log endpoint: do not offer lines again before this

    /// <summary>The default until the first policy.</summary>
    public LogSettings Logging => Policy?.Logging ?? LogSettings.Default;

    /// <summary>
    /// Queues only the lines that the log settings allow. Off: nothing. At "warn": info lines stay in the PC's own log
    /// file. At most <see cref="LogLimits.Kept"/> newest lines wait while offline. Not before the PC is paired.
    /// </summary>
    public void Log(IReadOnlyCollection<LogEntry> entries)
    {
        if (entries.Count == 0 || !Registered || DeviceRemoved) return;
        if (_options.Time.GetUtcNow().ToUnixTimeMilliseconds() < Interlocked.Read(ref _logsRefusedUntilMs)) return;
        var settings = Logging;
        var sending = entries.Where(e => settings.Allows(e.Level)).ToList();
        if (sending.Count == 0) return;
        foreach (var e in sending) _store.Enqueue(LogKind, KcJson.Serialize(e));
        _store.TrimOutboxKind(LogKind, LogLimits.Kept);
        _syncSignal.Set();
    }

    /// <summary>
    /// Drops waiting lines that the new settings do not allow, so that switching the log off also stops what was queued.
    /// </summary>
    void LoggingChanged(LogSettings? before)
    {
        var after = Logging;
        if (after.SameAs(before)) return;
        if (before != null)
        {
            var drop = _store.OutboxOfKind(LogKind)
                .Where(i => KcJson.Deserialize<LogEntry>(i.Payload) is not { } e || !after.Allows(e.Level)).Select(i => i.Id).ToList();
            if (drop.Count > 0) _store.RemoveOutbox(drop);
        }
        _log.LogInformation("Debugging log: {State}", after.Enabled ? $"sending {after.MinLevel} and above to the server" : "off");
    }

    async Task SendLogs(ServerLink link, List<OutboxItem> batch, CancellationToken ct)
    {
        var entries = batch.Select(i => KcJson.Deserialize<LogEntry>(i.Payload)).Where(e => e != null).Select(e => e!).ToList();
        try { await link.PostLogsAsync(new LogBatch { Entries = entries }, ct); }
        catch (ServerRejectedException ex) when (ex.Status is 404 or 405)
        {
            // The server lacks the log endpoint: drop what waits, and offer lines again in an hour.
            Interlocked.Exchange(ref _logsRefusedUntilMs, _options.Time.GetUtcNow().AddHours(1).ToUnixTimeMilliseconds());
            _store.RemoveOutboxKind(LogKind);
            _log.LogDebug("The server doesn't take debugging logs (it is older than this agent)");
            return;
        }
        _store.RemoveOutbox(batch.Select(i => i.Id));
    }

    // ------------------------------------------------------------------ allowed until downtime

    /// <summary>See <see cref="DowntimeRules.TemporaryAllowEnd"/>.</summary>
    public DateTimeOffset TemporaryAllowEnd() => DowntimeRules.TemporaryAllowEnd(Policy?.Downtime is { Enabled: true } ? Downtime() : null, Now);

    void AllowTemporarily(InventoryItem program, string? userSid, DateTimeOffset until, string? requestId, string by)
    {
        Allows.Add(new TemporaryAllows.Allowance(program.Path, userSid, program.Size > 0 ? program.Size : null, program.Modified, Now, until, requestId, by));
        _log.LogInformation("{Path} is allowed for {User} until {Until} by {By} (no rule; until downtime or a restart)", program.Path, userSid, until, by);
    }

    /// <summary>
    /// A block card's "Parent password": allows the closed program until downtime with the unlock password (same lockout
    /// as the downtime screen, works offline). No rule is made: the allowance is in memory (<see cref="Allows"/>). The
    /// parents are told through an already answered request.
    /// </summary>
    public (UnlockResult Result, LocalRequest? Request) AllowWithPassword(BlockRecord block, string? password)
    {
        if (FamilyPasswordHash is not { } hash) return (new(false, "Error, no unlock password set."), null);
        var now = Now;
        if (CheckPassword(password, hash, now, block.UserSid, block.UserName) is { } refused) return (refused, null);

        var until = TemporaryAllowEnd();
        LocalRequest req;
        lock (_stateLock)
        {
            AllowTemporarily(block.Program, block.UserSid, until, null, TemporaryAllows.ByPassword);
            // Reuse an open ask for the same program, else make a new, already answered one.
            req = _store.FindOpenRequest(block.Program.Path, block.UserSid) ?? new LocalRequest
            {
                Id = Guid.NewGuid().ToString("N"), SessionId = block.SessionId, UserSid = block.UserSid, Created = now,
                AppUserModelId = block.Notice.AppUserModelId,
                Request = new UnblockRequest
                {
                    Time = now, UserSid = block.UserSid, UserName = block.UserName, BlockedByRuleId = block.RuleId,
                    BlockedByRuleText = block.RuleText, Reason = block.Notice.Reason, Program = block.Program, StartedBy = block.StartedBy,
                },
            };
            req.Request.Id = req.Id;
            req.BlockId = block.Notice.BlockId;
            req.Request.AllowedOnPcUntil = until;
            req.Until = until;
            req.State = LocalRequestState.Approved;
            req.Message = null;
            _store.SaveRequest(req);
            // Sending it again is safe: the server knows it by its ID.
            if (Registered && !DeviceRemoved) { _store.Enqueue("request", req.Id); _syncSignal.Set(); }
        }
        return (new(true, "Allowed until " + ScheduleTime(until) + "."), req);
    }

    /// <summary>
    /// A user's recent YouTube asks. An approval that the parents later took back is left out, with the older asks for that
    /// video, or the ask window would say yes and close without a way to ask again.
    /// </summary>
    /// <param name="policy">The policy in force, when the caller is applying it. Else the engine's.</param>
    public List<YouTubeAskState> YouTubeAsks(string? userSid, Policy? policy = null)
    {
        var settings = (policy ?? Policy) is { } p ? YouTubeWithGrants(p) : null;
        var seen = new HashSet<string>();
        var takenBack = new HashSet<string>();
        var asks = new List<YouTubeAskState>();
        foreach (var r in _store.RecentYouTubeRequests(userSid, Now - YouTubeAskShownFor))   // newest first
        {
            var video = r.Request.YouTube?.VideoId ?? "";
            if (seen.Add(video) && r.State == LocalRequestState.Approved && settings is { ChannelMode: not "off" } && r.Request.YouTube is { } ask
                && ask.AllowIn(KcJson.Deserialize<YouTubeSettings>(KcJson.Serialize(settings))!, r.Allowed ?? ask.Scope) != null)
                takenBack.Add(video);
            if (!takenBack.Contains(video)) asks.Add(r.ToAskState());
        }
        return asks;
    }

    /// <summary>
    /// The policy's YouTube settings, plus password grants that the policy does not carry yet. Grants the policy carries
    /// are forgotten.
    /// </summary>
    public YouTubeSettings YouTubeWithGrants(Policy policy)
    {
        var yt = KcJson.Deserialize<YouTubeSettings>(KcJson.Serialize(policy.YouTube))!;
        foreach (var g in _store.YouTubeGrants())
        {
            if (g.Ask.AllowIn(KcJson.Deserialize<YouTubeSettings>(KcJson.Serialize(policy.YouTube))!, g.Scope) is null && Now - g.Created > TimeSpan.FromMinutes(1))
                _store.RemoveYouTubeGrant(g.Key);   // the policy allows it now (or the channel mode makes it moot)
            else g.Ask.AllowIn(yt, g.Scope);
        }
        return yt;
    }

    /// <summary>
    /// Queues a request. An open one from the same user is returned instead. An approval carries the policy revision with
    /// the unlock, which is applied before the child is told.
    /// </summary>
    public LocalRequest AskUnlock(uint sessionId, string? userSid, string? userName, int? minutes, string? note)
    {
        lock (_stateLock)
        {
            bool undeliverable = DeviceRemoved || !Registered;
            var latest = _store.LatestUnlockRequest(userSid);
            if (!undeliverable && latest is { State: LocalRequestState.Sending or LocalRequestState.Waiting }) return latest;
            var now = Now;
            note = note?.Trim() is { Length: > 0 } n ? (n.Length > 500 ? n[..500] : n) : null;
            var req = new LocalRequest
            {
                Id = Guid.NewGuid().ToString("N"),
                SessionId = sessionId,
                UserSid = userSid,
                State = LocalRequestState.Sending,
                Created = now,
                Request = new UnblockRequest
                {
                    Kind = RequestKinds.Unlock, Time = now, UserSid = userSid, UserName = userName, Note = note,
                    Minutes = minutes is { } m ? Math.Clamp(m, 1, (int)DowntimeRules.MaxUnlock.TotalMinutes) : null,
                },
            };
            req.Request.Id = req.Id;
            if (undeliverable)
            {
                req.State = LocalRequestState.Failed;
                req.Message = Registered ? RemovedMessage : "this PC isn't set up yet.";
                _store.SaveRequest(req);
                return req;
            }
            _store.SaveRequest(req);
            _store.Enqueue("request", req.Id);
            _syncSignal.Set();
            return req;
        }
    }

    public void StatusChanged()
    {
        _statusDirty = true;
        _syncSignal.Set();
    }

    public void SyncNow() => _syncSignal.Set();

    /// <summary>
    /// Changed totals go to the server at most every <see cref="EngineOptions.UsageInterval"/>. They wait in agent.db, so
    /// nothing is lost offline.
    /// </summary>
    public void UsageRecorded()
    {
        var now = _options.Time.GetUtcNow().ToUnixTimeMilliseconds();
        if (now - Interlocked.Read(ref _lastUsageSendMs) < (long)_options.UsageInterval.TotalMilliseconds) return;
        Interlocked.Exchange(ref _lastUsageSendMs, now);
        Interlocked.Exchange(ref _usageDue, 1);
        _syncSignal.Set();
    }

    /// <summary>For example before the service stops. False if it did not finish in time.</summary>
    public async Task<bool> FlushAsync(TimeSpan timeout)
    {
        var until = DateTimeOffset.UtcNow + timeout;
        Interlocked.Exchange(ref _usageDue, 1);
        _syncSignal.Set();
        bool Done() => _store.OutboxCount() == 0 && (UsageRefused || _store.DirtyUsageCount() == 0);
        while (DateTimeOffset.UtcNow < until)
        {
            if (Done()) return true;
            await Task.Delay(200);
        }
        return Done();
    }

    bool UsageRefused => _options.Time.GetUtcNow().ToUnixTimeMilliseconds() < Interlocked.Read(ref _usageRefusedUntilMs);

    public AgentStatus BuildStatus()
    {
        var s = _host.DescribeStatus();
        s.AgentVersion = _host.AgentVersion;
        s.ApiVersion = ApiVersion.Current;
        s.AppliedRevision = Revision;
        s.Mode = Policy?.Mode;
        s.UnsupportedRules = Policy?.UnsupportedRules.Select(r => new UnsupportedRule
        {
            Id = r.Id, Text = r.ToString(),
            Reason = r.Type == RuleType.Unknown ? "unknown rule type" : r.Action == RuleAction.Unknown ? "unknown action" : "no value",
        }).ToList() ?? new();
        s.LastError ??= LastError;
        s.Downtime = Policy?.Downtime != null ? Downtime() : null;
        s.Limits = Policy?.Limits is { Categories.Count: > 0 } ? Limits.UsersToday(Policy).SelectMany(u => Limits.States(Policy, u)).ToList() : null;
        if (_store.GetRegistration() is { } reg)
        {
            s.Family ??= new FamilyStatus();
            s.Family.ServerAddress = new Uri(reg.ServerUrl).Authority;
            s.Family.AddressProblem = _addressProblem;
        }
        return s;
    }

    // ------------------------------------------------------------------ the server's name

    /// <summary>Before a server name that did not work from this PC is tried again.</summary>
    public static readonly TimeSpan AddressRetry = TimeSpan.FromMinutes(30);
    string? _addressTried;
    DateTimeOffset _addressTriedAt;
    string? _addressProblem;

    /// <summary>Null when the PC uses the server's name, or none is set.</summary>
    public string? AddressProblem => _addressProblem;

    /// <summary>
    /// Switches to the server name from the policy once the server answers there with the trusted key and accepts this PC's
    /// token. Until then, or if the name never resolves on this network, the PC keeps its address and its status says why.
    /// </summary>
    async Task CheckServerAddress(CancellationToken ct)
    {
        var reg = _store.GetRegistration();
        var target = Policy?.Family?.ServerAddress;
        if (reg is null) return;
        if (string.IsNullOrWhiteSpace(target)) { SetAddressProblem(null); return; }
        var current = new Uri(reg.ServerUrl).Authority;
        if (!Uri.TryCreate("https://" + target.Trim() + "/", UriKind.Absolute, out var wanted))
        {
            SetAddressProblem($"the server's name ({target}) isn't a valid address, so this PC keeps using {current}.");
            return;
        }
        if (string.Equals(wanted.Authority, current, StringComparison.OrdinalIgnoreCase)) { SetAddressProblem(null); return; }
        var now = _options.Time.GetUtcNow();
        if (_addressTried == wanted.Authority && now - _addressTriedAt < AddressRetry) return;
        _addressTried = wanted.Authority;
        _addressTriedAt = now;
        var probe = KcJson.Deserialize<Registration>(KcJson.Serialize(reg))!;
        probe.Token = reg.Token;
        probe.ServerUrl = wanted.ToString();
        using var link = new ServerLink(probe, _host.AgentVersion);
        try
        {
            await link.GetPolicyAsync(Revision, ct);   // the trusted key and this PC's token, at the new address
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var why = link.Explain(ex);
            var brief = link.CertificateProblemOf(ex) ?? why;   // the certificate's problem says more than .NET's message
            SetAddressProblem($"this PC can't reach the server as {wanted.Authority} ({(brief.Length > 160 ? brief[..160] + "…" : brief)}), so it keeps using {current}.");
            _log.LogInformation("Server name {Name} doesn't work from this PC: {Error}", wanted.Authority, why);
            return;
        }
        lock (_stateLock)
        {
            reg.ServerUrl = wanted.ToString();
            _store.SaveRegistration(reg);
        }
        _log.LogInformation("Now reaching the server as {New} (was {Old})", wanted.Authority, current);
        Enqueue(new AgentEvent { Type = EventTypes.ServerAddressChanged, Message = $"This PC now reaches the server as {wanted.Authority} (was {current})." });
        SetAddressProblem(null);
        try { _socket?.Abort(); } catch { }   // the socket loop reconnects at the new address
        _host.ConnectionChanged();
    }

    void SetAddressProblem(string? problem)
    {
        if (problem == _addressProblem) return;
        _addressProblem = problem;
        _statusDirty = true;
    }

    // ------------------------------------------------------------------ socket loop

    async Task SocketLoop(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        string? loggedSocketError = null;            // logged once until the live connection works again
        DateTimeOffset? socketFailingSince = null;   // the first failure of a run of them
        while (!ct.IsCancellationRequested)
        {
            var link = Link();
            if (link is null || DeviceRemoved)
            {
                await _registrationSignal.WaitAsync(Timeout.InfiniteTimeSpan, ct);
                continue;
            }
            try
            {
                using var ws = await link.ConnectSocketAsync(ct);
                _socket = ws;
                backoff = TimeSpan.FromSeconds(1);
                loggedSocketError = null;
                socketFailingSince = null;
                SetConnected(true);
                _reconnected = true;
                _pollRequestsNow = true;
                await SendSocket(ws, new WsMessage { Type = WsMessage.Hello, AgentStatus = BuildStatus() }, ct);
                _statusDirty = false;
                _syncSignal.Set();
                await ReceiveLoop(ws, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (ServerRejectedException ex) { OnRejected(ex); }
            catch (Exception ex)
            {
                // A live connection that keeps failing while syncing works is news, for example a proxy that does not pass
                // WebSockets on. Logged after 2 minutes with a good sync meanwhile, so a server restart or a refused
                // certificate (the sync's to report) is not.
                var why = link.Explain(ex);
                socketFailingSince ??= DateTimeOffset.UtcNow;
                if (why != loggedSocketError && LastError is null && LastSync > socketFailingSince
                    && DateTimeOffset.UtcNow - socketFailingSince >= TimeSpan.FromMinutes(2))
                {
                    _log.LogInformation("The live connection to the server failed while syncing works: {Error}", why);
                    loggedSocketError = why;
                }
                else _log.LogDebug("WebSocket: {Error}", why);
            }
            finally
            {
                _socket = null;
                SetConnected(false);
            }
            var jitter = TimeSpan.FromMilliseconds(Random.Shared.Next(0, 500));
            try { await Task.Delay(backoff + jitter, ct); } catch (OperationCanceledException) { break; }
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, _options.MaxBackoff.Ticks));
        }
    }

    async Task ReceiveLoop(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var text = await WsText.ReceiveAsync(ws, buffer, 1024 * 1024, ct);
            if (text is null) return; // closed, or a message far bigger than any the server sends
            var msg = WsMessage.Parse(text);
            if (msg is null) continue;
            switch (msg.Type)
            {
                case WsMessage.Welcome:
                case WsMessage.PolicyChanged:
                    if (msg.Revision is long rev && rev > Revision)
                    {
                        Interlocked.Exchange(ref _wantRevision, Math.Max(Interlocked.Read(ref _wantRevision), rev));
                        _syncSignal.Set();
                    }
                    break;
                case WsMessage.RequestDecided when msg.RequestId != null && msg.RequestStatus is RequestStatus status:
                    Decided(msg.RequestId, status, msg.Revision, msg.Message, msg.Scope, msg.Until);
                    break;
                case WsMessage.Rescan:
                    _host.RescanRequested(msg.ReportOnly == true);
                    break;
                case WsMessage.SendLogFiles:
                    _ = UploadLogFiles(ct);
                    break;
                case WsMessage.Ping:
                    await SendSocket(ws, new WsMessage { Type = WsMessage.Pong }, ct);
                    break;
                // Unknown types come from a newer server: ignore them.
            }
        }
    }

    /// <summary>The most of each log file that goes to the server: its newest part.</summary>
    public const int MaxLogFileBytes = 4 * 1024 * 1024;

    async Task UploadLogFiles(CancellationToken ct)
    {
        try
        {
            if (Link() is { } link) await link.PostLogFilesAsync(LogFilesZip(_host.LogFiles()), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning("Sending the log files for a bug report failed: {Error}", ex.Message);
        }
    }

    /// <summary>One zip entry per file that can be read, by its file name, at most its last <see cref="MaxLogFileBytes"/>.</summary>
    public static byte[] LogFilesZip(IEnumerable<string> paths)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var path in paths)
            {
                try
                {
                    // Still being written.
                    using var from = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (from.Length > MaxLogFileBytes) from.Seek(-MaxLogFileBytes, SeekOrigin.End);
                    using var to = zip.CreateEntry(Path.GetFileName(path)).Open();
                    from.CopyTo(to);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* missing or locked: the others still go */ }
            }
        }
        return ms.ToArray();
    }

    async Task SendSocket(ClientWebSocket ws, WsMessage msg, CancellationToken ct)
    {
        await _socketSendLock.WaitAsync(ct);
        try { await ws.SendAsync(Encoding.UTF8.GetBytes(msg.ToJson()), WebSocketMessageType.Text, true, ct); }
        finally { _socketSendLock.Release(); }
    }

    void SetConnected(bool connected)
    {
        if (Connected == connected) return;
        Connected = connected;
        _log.LogInformation(connected ? "Connected to the server" : "Disconnected from the server");
        _host.ConnectionChanged();
    }

    /// <summary>For a request that cannot reach a parent because the PC was removed.</summary>
    public const string RemovedMessage = "this PC was removed from KidsCtrl. Ask a parent to set it up again.";

    void OnRejected(ServerRejectedException ex)
    {
        LastError = ex.Message;
        if (ex.Status == 401 && !DeviceRemoved)
        {
            DeviceRemoved = true;
            _log.LogWarning("The server no longer knows this PC; the last policy stays in force until the PC is paired again");
            // Open requests belonged to the removed PC. Nobody will answer them, so say so instead of "waiting" forever.
            List<LocalRequest> stranded;
            lock (_stateLock)
            {
                stranded = _store.UnfinishedRequests();
                foreach (var req in stranded)
                {
                    req.State = LocalRequestState.Failed;
                    req.Message = RemovedMessage;
                    _store.SaveRequest(req);
                }
                _store.RemoveOutboxKind("request");
            }
            foreach (var req in stranded) _host.RequestChanged(req);
            _host.ConnectionChanged();
        }
    }

    // ------------------------------------------------------------------ request answers

    void Decided(string requestId, RequestStatus status, long? revision, string? message, string? scope = null, DateTimeOffset? until = null)
    {
        LocalRequest? changed = null;
        lock (_stateLock)
        {
            var req = _store.GetRequest(requestId);
            if (req is null || req.State is LocalRequestState.Approved or LocalRequestState.Denied) return;
            req.Message = message;
            if (status == RequestStatus.Denied) req.State = LocalRequestState.Denied;
            else if (status == RequestStatus.Approved && until is { } end && req.Request.IsProgram)
            {
                // "Allow until downtime": no rule and no new policy, only an allowance in memory, in force at once.
                req.Until = end;
                req.State = LocalRequestState.Approved;
                AllowTemporarily(req.Request.Program, req.UserSid, end, req.Id, TemporaryAllows.ByParent);
            }
            else if (status == RequestStatus.Approved)
            {
                req.Revision = revision;
                if (req.Request.IsYouTube) req.Allowed = scope ?? req.Request.YouTube?.Scope;
                // Tell the child only once the allowing rule is in force, so that "Open" works at once.
                if (revision is null || Revision >= revision) req.State = LocalRequestState.Approved;
                else
                {
                    req.State = LocalRequestState.Approving;
                    Interlocked.Exchange(ref _wantRevision, Math.Max(Interlocked.Read(ref _wantRevision), revision.Value));
                    _syncSignal.Set();
                }
            }
            else return;
            _store.SaveRequest(req);
            if (req.State != LocalRequestState.Approving) changed = req;
        }
        if (changed != null)
        {
            _log.LogInformation("Request {Request} for {Path}: {State}", changed.Id,
                changed.Request.IsUnlock ? "unlocking downtime" : changed.Request.IsYouTube ? "YouTube video " + changed.Request.YouTube?.VideoId
                : changed.Request.IsTime ? "more time for " + changed.Request.Limit?.Name : changed.Request.Program.Path, changed.State);
            _host.RequestChanged(changed);
        }
    }

    void ReleaseApprovals()
    {
        foreach (var req in _store.RequestsAwaitingPolicy())
        {
            if (req.Revision is long rev && Revision < rev) continue;
            lock (_stateLock)
            {
                req.State = LocalRequestState.Approved;
                _store.SaveRequest(req);
            }
            _host.RequestChanged(req);
        }
    }

    // ------------------------------------------------------------------ sync loop

    async Task SyncLoop(CancellationToken ct)
    {
        var lastFull = DateTimeOffset.MinValue;
        var lastRequestPoll = DateTimeOffset.MinValue;
        var backoff = TimeSpan.Zero;
        DateTimeOffset? failingSince = null;   // the first failed sync of a run of them
        string? loggedError = null;            // what this run of failures already put in the log
        while (!ct.IsCancellationRequested)
        {
            // Closed de-duplication windows become follow-up events, also offline (they wait in the outbox).
            try { foreach (var e in _folder.TakeClosed()) _store.Enqueue("event", KcJson.Serialize(e)); }
            catch (Exception ex) { _log.LogWarning("Folding repeated events failed: {Error}", ex.Message); }

            var link = Link();
            if (link != null && !DeviceRemoved)
            {
                try
                {
                    var now = DateTimeOffset.UtcNow;
                    bool full = now - lastFull >= _options.PollInterval;
                    if (full || Interlocked.Read(ref _wantRevision) > Revision) await FetchPolicy(link, ct);
                    if (full) lastFull = now;
                    await CheckServerAddress(ct);
                    await FlushOutbox(link, ct);
                    if (PcOff is { Revision: null } pcOff) await SendPcOff(link, pcOff, ct);
                    if (Interlocked.Exchange(ref _usageDue, 0) == 1) await SendUsage(link, ct);
                    if (_pollRequestsNow || (!Connected && now - lastRequestPoll >= _options.RequestPollInterval) || full)
                    {
                        _pollRequestsNow = false;
                        await PollRequests(link, ct);
                        lastRequestPoll = now;
                    }
                    ReleaseApprovals();
                    if (_statusDirty) await SendStatus(link, ct);
                    // Back after a while: what kept the server away goes in the debugging log. Short gaps (a server
                    // restart, the PC waking up) are not news.
                    if (failingSince is { } since && DateTimeOffset.UtcNow - since >= TimeSpan.FromMinutes(2))
                        _log.LogInformation("Reached the server again after {Minutes:0} min without it (the last error was: {Error})",
                            (DateTimeOffset.UtcNow - since).TotalMinutes, LastError);
                    failingSince = null;
                    loggedError = null;
                    LastSync = DateTimeOffset.UtcNow;
                    if (!Connected) LastError = null;
                    backoff = TimeSpan.Zero;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (ServerRejectedException ex) when (ex.Status is 401 or 426) { OnRejected(ex); }
                catch (Exception ex)
                {
                    LastError = link.Explain(ex);
                    failingSince ??= DateTimeOffset.UtcNow;
                    // A refused certificate does not fix itself, so log it at once. Other failures once they last 2 minutes.
                    // Each error once per outage.
                    bool certificate = link.CertificateProblemOf(ex) != null;
                    if (LastError != loggedError && (certificate || DateTimeOffset.UtcNow - failingSince >= TimeSpan.FromMinutes(2)))
                    {
                        _log.Log(certificate ? LogLevel.Warning : LogLevel.Information, "Can't reach the server at {Server}: {Error}",
                            new Uri(_store.GetRegistration()?.ServerUrl ?? "https://unknown/").Authority, LastError);
                        loggedError = LastError;
                    }
                    else _log.LogDebug("Sync failed: {Error}", LastError);
                    backoff = backoff == TimeSpan.Zero ? TimeSpan.FromSeconds(15) : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, _options.PollInterval.Ticks));
                }
            }
            // Wake on a nudge or when the next poll is due. After a failure, wait out the backoff first, unless the
            // WebSocket reconnects, which shows that the server is back.
            _reconnected = false;
            try
            {
                for (var waited = TimeSpan.Zero; waited < backoff && !_reconnected; waited += TimeSpan.FromMilliseconds(250))
                    await Task.Delay(250, ct);
            }
            catch (OperationCanceledException) { break; }
            if (_reconnected) continue;
            var wait = Connected ? _options.PollInterval : TimeSpan.FromTicks(Math.Min(_options.PollInterval.Ticks, _options.RequestPollInterval.Ticks));
            try { await _syncSignal.WaitAsync(wait, ct); } catch (OperationCanceledException) { break; }
        }
    }

    async Task FetchPolicy(ServerLink link, CancellationToken ct)
    {
        var env = await link.GetPolicyAsync(Revision, ct);
        if (env is null) return;
        var reg = _store.GetRegistration()!;
        Policy policy;
        try { policy = Verify(env, reg.PolicyPublicKey, reg.DeviceId); }
        catch (PolicySignatureException ex)
        {
            _log.LogError("The server's policy failed verification and was not applied: {Error}", ex.Message);
            Enqueue(new AgentEvent { Type = EventTypes.Error, Message = "Settings not applied: " + ex.Message });
            return;
        }
        if (policy.Revision < Revision)
        {
            _log.LogWarning("Ignoring policy revision {Old}: revision {Current} is already in force", policy.Revision, Revision);
            return;
        }
        if (policy.Revision == Revision && Policy != null) return;
        _store.SavePolicy(env, policy.Revision);
        Adopt(policy);
        _log.LogInformation("Applied policy revision {Revision} ({Mode}, {Rules} rules)", policy.Revision, KcJson.EnumName(policy.Mode), policy.Programs.Rules.Count);
        Enqueue(new AgentEvent { Type = EventTypes.PolicyApplied, Revision = policy.Revision });
    }

    async Task FlushOutbox(ServerLink link, CancellationToken ct)
    {
        _store.TrimOutboxEvents(20000);
        while (!ct.IsCancellationRequested)
        {
            var items = _store.PeekOutbox(200);
            if (items.Count == 0) return;
            var first = items[0];
            try
            {
                switch (first.Kind)
                {
                    case "event":
                    {
                        var batch = items.TakeWhile(i => i.Kind == "event").ToList();
                        var events = batch.Select(i => KcJson.Deserialize<AgentEvent>(i.Payload)).Where(e => e != null).Select(e => e!).ToList();
                        await link.PostEventsAsync(new EventBatch { Events = events }, ct);
                        _store.RemoveOutbox(batch.Select(i => i.Id));
                        break;
                    }
                    case "inventory":
                        await link.PutInventoryAsync(KcJson.Deserialize<InventoryReport>(first.Payload)!, ct);
                        _store.RemoveOutbox([first.Id]);
                        break;
                    case "request":
                        await SendRequest(link, first.Payload, ct);
                        _store.RemoveOutbox([first.Id]);
                        break;
                    case LogKind:
                        await SendLogs(link, items.TakeWhile(i => i.Kind == LogKind).Take(LogLimits.MaxBatch).ToList(), ct);
                        break;
                    case InstallKind:
                        await SendInstall(link, first.Payload, ct);
                        _store.RemoveOutbox([first.Id]);
                        break;
                    default:
                        _store.RemoveOutbox([first.Id]); // from a newer version: nothing to do with it
                        break;
                }
            }
            catch (ServerRejectedException ex) when (ex.Status is >= 400 and < 500 and not 401 and not 426 and not 429)
            {
                // The server will never accept this item, so it must not block everything behind it. Not a warning for log
                // lines, because that warning would be a log line itself.
                _log.Log(first.Kind == LogKind ? LogLevel.Debug : LogLevel.Warning, "Server refused queued {Kind}: {Error}", first.Kind, ex.Message);
                _store.RemoveOutbox(first.Kind is "event" or LogKind ? items.TakeWhile(i => i.Kind == first.Kind).Select(i => i.Id) : [first.Id]);
                if (first.Kind == "request") FailRequest(first.Payload, ex.Message);
            }
            catch (ServerRejectedException ex) when (ex.Status >= 500)
            {
                // The server failed on this item. Try again later, but drop it after many failures so that it cannot hold
                // up the rest. Being offline never counts as a failure.
                if (_store.CountOutboxAttempt(first.Id) < MaxAttempts) throw;
                _log.Log(first.Kind == LogKind ? LogLevel.Debug : LogLevel.Warning, "Dropping queued {Kind} after {Attempts} server errors: {Error}", first.Kind, MaxAttempts, ex.Message);
                _store.RemoveOutbox(first.Kind is "event" or LogKind ? items.TakeWhile(i => i.Kind == first.Kind).Select(i => i.Id) : [first.Id]);
                if (first.Kind == "request") FailRequest(first.Payload, ex.Message);
            }
        }
    }

    /// <summary>
    /// Each row carries its whole total, so a lost or repeated report does no harm. Rows stay marked until the server takes
    /// their current totals.
    /// </summary>
    async Task SendUsage(ServerLink link, CancellationToken ct)
    {
        if (UsageRefused) return;
        while (!ct.IsCancellationRequested)
        {
            var (screen, programs) = _store.DirtyUsage(MaxUsageRows);
            var (sites, searches) = _store.DirtyWeb(MaxUsageRows);
            var videos = _store.DirtyVideos(MaxUsageRows);
            if (screen.Count == 0 && programs.Count == 0 && sites.Count == 0 && searches.Count == 0 && videos.Count == 0) return;
            var report = new UsageReport
            {
                Screen = screen.Select(s => new ScreenTimeRow
                {
                    Day = s.Day, Hour = s.Hour, UserSid = s.UserSid, UserName = s.UserName, Active = s.ActiveMs / 1000, Untracked = s.UntrackedMs / 1000,
                }).ToList(),
                Programs = programs.Select(p => new ProgramTimeRow
                {
                    Day = p.Day, Hour = p.Hour, UserSid = p.UserSid, Path = p.Path, Title = p.Title, Used = p.UsedMs / 1000, Open = p.OpenMs / 1000,
                }).ToList(),
                Sites = sites.Select(w => new SiteTimeRow
                {
                    Day = w.Day, Hour = w.Hour, UserSid = w.UserSid, UserName = w.UserName, Host = w.Host, Pages = w.Pages, Seconds = w.Seconds, Blocked = w.Blocked,
                    Last = w.Last,
                }).ToList(),
                Searches = searches.Select(q => new SearchRow
                {
                    Id = q.Id, Time = q.Time, Day = q.Day, UserSid = q.UserSid, UserName = q.UserName, Engine = q.Engine, Query = q.Query,
                }).ToList(),
                Videos = videos.Select(v => new VideoTimeRow
                {
                    Day = v.Day, UserSid = v.UserSid, UserName = v.UserName, Kind = v.Kind, VideoId = v.VideoId, Title = v.Title, Channel = v.Channel,
                    Artist = v.Artist, Album = v.Album, Seconds = v.Seconds, Last = v.Last,
                }).ToList(),
            };
            try { await link.PutUsageAsync(report, ct); }
            catch (ServerRejectedException ex) when (ex.Status is 404 or 405)
            {
                // The server lacks the usage endpoint: keep counting, and offer the totals again later.
                Interlocked.Exchange(ref _usageRefusedUntilMs, _options.Time.GetUtcNow().AddHours(1).ToUnixTimeMilliseconds());
                _log.LogInformation("The server doesn't take screen-time reports (it is older than this agent); trying again in an hour");
                return;
            }
            catch (ServerRejectedException ex) when (ex.Status is >= 400 and < 500 and not 401 and not 426 and not 429)
            {
                // The server will never take these rows, so they must not hold up the newer ones.
                _log.LogWarning("Server refused a usage report: {Error}", ex.Message);
            }
            _store.MarkUsageSent(screen, programs);
            _store.MarkWebSent(sites, searches);
            _store.MarkVideosSent(videos);
            if (screen.Count < MaxUsageRows && programs.Count < MaxUsageRows && sites.Count < MaxUsageRows && searches.Count < MaxUsageRows
                && videos.Count < MaxUsageRows) return;
        }
    }

    // ------------------------------------------------------------------ installs the parent allowed

    const string InstallKind = "install";
    readonly object _installLock = new();

    /// <summary>
    /// The rules the agent applies itself (DESIGN.md §5, "What an allowed installer installs"): those of installs that the
    /// policy in force does not carry yet.
    /// </summary>
    public List<ProgramRule> LocalInstallRules() => _store.Installs().Where(i => i.RulesInForce).SelectMany(i => i.Report.Rules).ToList();

    /// <summary>What it installed so far, or that it is over. Queued for the server.</summary>
    public void ReportInstall(LocalInstall install)
    {
        lock (_installLock)
        {
            install.Sent = false;
            install.InPolicy = false;
            _store.SaveInstall(install);
            _store.Enqueue(InstallKind, install.Report.Id);
        }
        _syncSignal.Set();
    }

    async Task SendInstall(ServerLink link, string id, CancellationToken ct)
    {
        var install = _store.GetInstall(id);
        if (install is null || install.Sent) return; // an earlier queued copy already sent this state
        var sent = KcJson.Serialize(install.Report);
        InstallAccepted accepted;
        try { accepted = await link.PostInstallAsync(install.Report, ct); }
        catch (ServerRejectedException ex) when (ex.Status is 404 or 405)
        {
            // The server lacks the installs endpoint: the agent's own copy of the rules keeps the install allowed.
            lock (_installLock)
            {
                if (_store.GetInstall(id) is { } i) { i.Sent = true; i.ServerRefused = true; _store.SaveInstall(i); }
            }
            _log.LogWarning("The server doesn't take installs (it is older than this agent); what {Installer} installed stays allowed on this PC only",
                install.Report.Installer.FileName);
            return;
        }
        bool changed;
        lock (_installLock)
        {
            var now = _store.GetInstall(id);
            if (now is null || KcJson.Serialize(now.Report) != sent) return; // it changed meanwhile: that copy is queued too
            now.Sent = true;
            now.Revision = accepted.Revision;
            _store.SaveInstall(now);
            changed = Policy is { } p && MarkInstallsInPolicy(p);
        }
        if (accepted.Revision is long rev && rev > Revision)
        {
            Interlocked.Exchange(ref _wantRevision, Math.Max(Interlocked.Read(ref _wantRevision), rev));
            _syncSignal.Set();
        }
        if (changed) _host.InstallsChanged();
    }

    /// <summary>
    /// Installs that are over, whose last report the server took, and whose rules the policy in force carries. From now on
    /// the policy decides, and the agent's own copy is not used.
    /// </summary>
    bool MarkInstallsInPolicy(Policy policy)
    {
        bool changed = false;
        lock (_installLock)
        {
            foreach (var i in _store.Installs().Where(i => !i.InPolicy && i.Ended && i.Sent && !i.ServerRefused && i.Revision is long r && policy.Revision >= r))
            {
                i.InPolicy = true;
                _store.SaveInstall(i);
                changed = true;
                _log.LogInformation("The policy now carries what {Installer} installed (revision {Revision})", i.Report.Installer.FileName, policy.Revision);
            }
        }
        return changed;
    }

    async Task SendRequest(ServerLink link, string requestId, CancellationToken ct)
    {
        var req = _store.GetRequest(requestId);
        if (req is null) return;
        var state = await link.PostRequestAsync(req.Request, ct);
        LocalRequest? changed = null;
        lock (_stateLock)
        {
            req = _store.GetRequest(requestId)!;
            if (req.State == LocalRequestState.Sending)
            {
                req.State = LocalRequestState.Waiting;
                _store.SaveRequest(req);
                changed = req;
            }
        }
        if (changed != null) _host.RequestChanged(changed);
        // A retry after a lost answer can find the request already decided.
        if (state.Status != RequestStatus.Pending) Decided(requestId, state.Status, state.PolicyRevision, state.Message, state.Scope, state.Until);
    }

    void FailRequest(string requestId, string error)
    {
        LocalRequest? req;
        lock (_stateLock)
        {
            req = _store.GetRequest(requestId);
            // Allowed on the PC with the password: it stays allowed here even if the server can't record it.
            if (req is null || req.State == LocalRequestState.Approved) return;
            req.State = LocalRequestState.Failed;
            // The server does not know this request kind: tell the child something they can act on.
            req.Message = !req.Request.IsProgram ? "the KidsCtrl server couldn't take it. Ask your parents in person." : error;
            _store.SaveRequest(req);
        }
        _host.RequestChanged(req);
    }

    async Task PollRequests(ServerLink link, CancellationToken ct)
    {
        foreach (var req in _store.OpenRequests().Where(r => r.State == LocalRequestState.Waiting))
        {
            var state = await link.GetRequestAsync(req.Id, ct);
            if (state is { Status: not RequestStatus.Pending })
                Decided(req.Id, state.Status, state.PolicyRevision, state.Message, state.Scope, state.Until);
        }
        foreach (var req in _store.RequestsAwaitingPolicy())
            if (req.Revision is long rev && rev > Revision)
                Interlocked.Exchange(ref _wantRevision, Math.Max(Interlocked.Read(ref _wantRevision), rev));
        if (Interlocked.Read(ref _wantRevision) > Revision) await FetchPolicy(link, ct);
    }

    async Task SendStatus(ServerLink link, CancellationToken ct)
    {
        var status = BuildStatus();
        _statusDirty = false;
        try
        {
            if (_socket is { State: WebSocketState.Open } ws)
            {
                await SendSocket(ws, new WsMessage { Type = WsMessage.Status, AgentStatus = status }, ct);
                return;
            }
        }
        catch (Exception) { /* fall back to REST */ }
        try { await link.PutStatusAsync(status, ct); }
        catch { _statusDirty = true; throw; }
    }
}

/// <summary>An auto-reset signal for async code: Set() wakes one waiter, or the next one to wait.</summary>
public sealed class AsyncSignal
{
    readonly SemaphoreSlim _s = new(0, 1);

    public void Set()
    {
        try { if (_s.CurrentCount == 0) _s.Release(); }
        catch (SemaphoreFullException) { }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _s.WaitAsync(timeout, ct);
}
