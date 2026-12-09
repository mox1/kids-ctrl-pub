using KidsCtrl.Server.Storage;
using KidsCtrl.Shared;

namespace KidsCtrl.Server;

/// <summary>
/// Turns a PC's settings, accounts and rules into a signed policy. Every change becomes a new revision: stored,
/// kept in the history, and announced to the agent over its WebSocket.
/// </summary>
public sealed partial class PolicyService(Store store, ServerKeys keys, AgentHub hub, ServerOptions options, ILogger<PolicyService> log)
{
    readonly SemaphoreSlim _lock = new(1, 1);

    DateTimeOffset Now => options.Time.GetUtcNow();

    /// <summary>
    /// Applies <paramref name="change"/> and publishes the policy in one transaction, then tells the agent.
    /// <paramref name="afterPublish"/> runs in the same transaction with the new revision. With synced settings, every
    /// other PC that the change touched gets a new revision too.
    /// </summary>
    public async Task<long> PublishAsync(string deviceId, string reason, Action<Tx>? change = null, Action<Tx, long>? afterPublish = null)
    {
        long revision;
        List<(string Id, long Revision)> others;
        await _lock.WaitAsync();
        try
        {
            using var tx = store.Begin();
            change?.Invoke(tx);
            revision = PublishIn(tx, deviceId, reason);
            afterPublish?.Invoke(tx, revision);
            others = PublishChanged(tx, deviceId, reason);
            tx.Commit();
        }
        finally { _lock.Release(); }
        log.LogInformation("Device {Device}: policy revision {Revision} ({Reason})", deviceId, revision, reason);
        await hub.SendAsync(deviceId, new WsMessage { Type = WsMessage.PolicyChanged, Revision = revision });
        await AnnounceAsync(others, reason);
        return revision;
    }

    long PublishIn(Tx tx, string deviceId, string reason)
    {
        var dev = store.GetDevice(deviceId, tx) ?? throw new InvalidOperationException($"No device {deviceId}");
        var revision = store.LatestRevision(deviceId, tx) + 1;
        var policy = Build(dev, revision, tx);
        var envelope = PolicySigning.Sign(policy, keys.PolicyKey);
        store.AddRevision(deviceId, revision, reason, envelope.ToJson(), Now, tx);
        return revision;
    }

    public Policy Build(DeviceRow dev, long revision, Tx? tx = null)
    {
        // With synced settings, the store returns the family's shared rules and Websites, YouTube and Downtime sections.
        var rules = store.GetRules(dev.Id, tx);
        var policy = InitialPolicyBuilder.Compose(
            dev.Id, revision, dev.Mode, dev.DefaultAction,
            store.GetUsers(dev.Id, tx).Where(u => u.IsChild).Select(u => u.Sid),
            rules, dev.Web, dev.YouTube, dev.Utilities, DowntimeFor(dev, tx), FamilyFor(dev, tx), dev.Logging);
        // Set once the PC's rule is in place at Cloudflare (GatewaySync).
        policy.Categories = store.GetGatewayDevice(dev.Id, tx)?.Filter;
        policy.Off = IsOff(dev) ? dev.Off : null;
        policy.Update = dev.Update;
        policy.Limits = LimitsFor(dev, tx);
        policy.AiChat = AiChat.Status(store, tx).IsOn ? true : null;
        policy.AiRedirect = AiChat.Redirect(store, tx);
        policy.HashPrograms = AppCategorizer.HashPrograms(options, store, tx) ? true : null;
        policy.InstallFirefoxAt = dev.InstallFirefoxAt;
        return policy;
    }

    // ------------------------------------------------------------------ time limits

    /// <summary>
    /// The downtime schedule's time zone, else the family's, else the PC's (as in the agent's <see cref="LimitRules.Zone"/>).
    /// </summary>
    public TimeZoneInfo LimitZone(DeviceRow dev, Tx? tx = null)
    {
        var pc = TimeZoneInfo.Utc;
        if (dev.Status?.TimeZone is { } z)
            foreach (var id in new[] { z.Iana, z.Id })
                if (!string.IsNullOrEmpty(id))
                    try { pc = TimeZoneInfo.FindSystemTimeZoneById(id); break; }
                    catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        return LimitRules.Zone(new Policy { Downtime = DowntimeFor(dev, tx), Family = new FamilySettings { TimeZone = FamilyTimeZone(tx) } }, pc);
    }

    /// <summary>yyyy-MM-dd.</summary>
    public string LimitToday(DeviceRow dev, Tx? tx = null) => LimitRules.Today(Now, LimitZone(dev, tx));

    /// <summary>
    /// The categories that hold something, and the extra time of today and yesterday (the PC's day can lag).
    /// </summary>
    public LimitSettings? LimitsFor(DeviceRow dev, Tx? tx = null)
    {
        if (dev.Limits is not { Categories.Count: > 0 } l) return null;
        var limits = l.CategoriesOnly();
        limits.Categories.RemoveAll(c => c.Apps.Count == 0 && c.Sites.Count == 0);
        if (limits.Categories.Count == 0) return null;
        var yesterday = LimitRules.Today(Now.AddDays(-1), LimitZone(dev, tx));
        limits.Extra = dev.LimitExtra.Where(e => string.CompareOrdinal(e.Day, yesterday) >= 0).ToList();
        return limits;
    }

    /// <summary>Also forgets extra time older than yesterday.</summary>
    void AddExtra(string deviceId, ExtraTime extra, Tx tx)
    {
        var fresh = store.GetDevice(deviceId, tx) ?? throw AdminException.NotFound("PC");
        var yesterday = LimitRules.Today(Now.AddDays(-1), LimitZone(fresh, tx));
        store.SetLimitExtra(deviceId, [.. fresh.LimitExtra.Where(e => string.CompareOrdinal(e.Day, yesterday) >= 0 && e.Id != extra.Id), extra], tx);
    }

    static string ExtraText(int minutes, string category) =>
        minutes >= LimitRules.RestOfDay ? $"no limit for {category} for the rest of the day" : $"{LimitRules.Minutes(minutes)} more of {category}";

    async Task<long> ApproveTimeAsync(RequestRow req, int minutes, string? message)
    {
        var dev = Device(req.DeviceId);
        var limit = req.Request.Limit ?? throw AdminException.BadRequest("This request names no time limit.");
        var category = dev.Limits?.Categories.FirstOrDefault(c => c.Id == limit.CategoryId)
                       ?? throw AdminException.Conflict($"The time limit {limit.Name} doesn't exist any more.");
        if (req.Request.UserSid is not { Length: > 0 } sid) throw AdminException.BadRequest("This request names no child.");
        // The child's card says what the parent gave, unless the parent wrote a note.
        var answer = message ?? char.ToUpperInvariant(ExtraText(minutes, category.Name)[0]) + ExtraText(minutes, category.Name)[1..] + " today.";
        var decision = KcJson.Serialize(new StoredDecision("approve", Minutes: minutes));
        long revision;
        try
        {
            revision = await PublishAsync(dev.Id, $"Time limits: {ExtraText(minutes, category.Name)} today for {req.Request.UserName ?? "the child"} (asked)",
                tx => AddExtra(dev.Id, new ExtraTime { Id = req.AgentId, UserSid = sid, CategoryId = category.Id, Day = LimitToday(dev, tx), Minutes = minutes }, tx),
                (tx, rev) => { if (!store.DecideRequest(req.Id, RequestStatus.Approved, decision, rev, answer, Now, tx)) throw new AlreadyDecidedException(); });
        }
        catch (AlreadyDecidedException) { throw AdminException.Conflict("This request was already answered."); }
        await hub.SendAsync(dev.Id, new WsMessage { Type = WsMessage.RequestDecided, RequestId = req.AgentId, RequestStatus = RequestStatus.Approved, Revision = revision, Message = answer });
        return revision;
    }

    /// <summary>The Time limits tab's "Add time…": more of a category today, without an ask.</summary>
    public async Task<long> AddTimeAsync(string deviceId, string userSid, string categoryId, int minutes)
    {
        var dev = Device(deviceId);
        if (minutes is < 1 or > LimitRules.RestOfDay) throw AdminException.BadRequest("Add 1 to 1440 minutes.");
        var category = dev.Limits?.Categories.FirstOrDefault(c => c.Id == categoryId) ?? throw AdminException.NotFound("Time limit");
        var user = store.GetUsers(deviceId).FirstOrDefault(u => u.Sid.Equals(userSid, StringComparison.OrdinalIgnoreCase) && u.IsChild)
                   ?? throw AdminException.NotFound("Child account");
        return await PublishAsync(deviceId, $"Time limits: {ExtraText(minutes, category.Name)} today for {user.Name}",
            tx => AddExtra(deviceId, new ExtraTime { Id = Store.NewId("x"), UserSid = user.Sid, CategoryId = category.Id, Day = LimitToday(dev, tx), Minutes = minutes }, tx));
    }

    /// <summary>The request is recorded as answered. The PC counts the time itself.</summary>
    public bool RecordTimeAddedOnPc(RequestRow req, int minutes)
    {
        var decision = KcJson.Serialize(new StoredDecision("approve", Minutes: minutes, OnPc: true));
        return store.DecideRequest(req.Id, RequestStatus.Approved, decision, null, $"Added on the PC with the unlock password: {ExtraText(minutes, req.Request.Limit?.Name ?? "it")}", Now);
    }

    /// <summary>The first agent version that updates itself when a parent asks (<see cref="Policy.Update"/>).</summary>
    public static readonly Version UpdateAgentVersion = new(0, 24, 0);

    public static bool UpdateSupported(DeviceRow dev) => Version.TryParse(dev.AgentVersion, out var v) && v >= UpdateAgentVersion;

    /// <summary>Null once the PC runs the version asked for.</summary>
    public static ClientUpdate? PendingUpdate(DeviceRow dev) =>
        dev.Update is { } u && Version.TryParse(dev.AgentVersion, out var v) && u.DueFor(v, downtime: true) ? u : null;

    /// <summary>
    /// The PC downloads <paramref name="setup"/>, checks its SHA-256 and runs it quietly, now or once downtime locks it.
    /// A new request replaces the last.
    /// </summary>
    public async Task<long> UpdateClientAsync(string id, ClientUpdate? setup, bool atDowntime)
    {
        var dev = Device(id);
        if (!UpdateSupported(dev))
            throw AdminException.Conflict($"Cannot auto-update from older version {dev.AgentVersion ?? "(unknown)"}, run setup manually.");
        if (setup is null) throw AdminException.Conflict("Error:  Cannot find update file, contact support.");
        if (!Version.TryParse(dev.AgentVersion, out var running) || !setup.DueFor(running, downtime: true))
            throw AdminException.Conflict($"{dev.Name} already running latest version, no update needed.");
        if (atDowntime && DowntimeNow(dev).State is not { Enabled: true })
            throw AdminException.Conflict($"Downtime is off on {dev.Name}: update it now instead.");
        var update = new ClientUpdate { Version = setup.Version, Url = setup.Url, Sha256 = setup.Sha256, AtDowntime = atDowntime, RequestedAt = Now };
        return await PublishAsync(id, $"Update to KidsCtrl {update.Version} {(atDowntime ? "at the next downtime" : "now")}", tx => store.SetUpdate(id, update, tx));
    }

    /// <summary>Takes back the server's update requests that PCs have not carried out yet.</summary>
    public async Task WithdrawAutoUpdatesAsync()
    {
        foreach (var dev in store.ListDevices())
            if (PendingUpdate(dev) is { WhenIdle: true } u)
                await PublishAsync(dev.Id, $"Automatic update to KidsCtrl {u.Version} taken back: automatic updates are off", tx => store.SetUpdate(dev.Id, null, tx));
    }

    /// <summary>The first agent version that can be turned off from the parent page (<see cref="Policy.Off"/>).</summary>
    public static readonly Version OffAgentVersion = new(0, 20, 0);

    public static bool OffSupported(DeviceRow dev) => Version.TryParse(dev.AgentVersion, out var v) && v >= OffAgentVersion;

    public bool IsOff(DeviceRow dev) => dev.Off is { } o && (o.Until is null || Now < o.Until);

    /// <summary>
    /// Nothing is blocked on the PC until <paramref name="until"/> (null: until a parent turns it back on). The PC
    /// applies its policy with every restriction lifted and turns back on by itself at the end.
    /// </summary>
    public async Task<long> TurnOffAsync(string id, DateTimeOffset? until, PcTurnOff? atPc = null)
    {
        var dev = Device(id);
        if (!OffSupported(dev))
            throw AdminException.Conflict($"{dev.Name} runs KidsCtrl {dev.AgentVersion ?? "(unknown)"}. Turning it off needs {OffAgentVersion} or later.");
        var off = new TurnedOff { Since = Now, Until = until };
        var how = atPc is null ? "Turned off" : "Turned off at the PC with the unlock password" + InAccount(atPc);
        return await PublishAsync(id, how + (until is { } u ? $" until {PcTime(dev, u)}" : " until a parent turns it back on"),
            tx => store.SetOff(id, off, tx));
    }

    /// <summary>From the PC's tray (<paramref name="atPc"/>), nothing changes when KidsCtrl is not off.</summary>
    public async Task<long> TurnOnAsync(string id, PcTurnOff? atPc = null)
    {
        var dev = Device(id);
        if (!IsOff(dev)) return atPc != null ? store.LatestRevision(id) : throw AdminException.Conflict("KidsCtrl isn't turned off on this PC.");
        return await PublishAsync(id, atPc is null ? "Turned back on" : "Turned back on at the PC" + InAccount(atPc), tx => store.SetOff(id, null, tx));
    }

    static string InAccount(PcTurnOff atPc) => atPc.UserName is { Length: > 0 } user ? $" (in {user.Split('\\').Last()}'s account)" : "";

    /// <summary>The first agent version that sends a debugging log.</summary>
    public static readonly Version LogsAgentVersion = new(0, 9, 0);

    /// <summary>
    /// The first agent version that follows <see cref="ProgramRule.AllowChildren"/>. An older one allows only the programs
    /// themselves (stricter), and the Rules tab says so.
    /// </summary>
    public static readonly Version ChildrenAgentVersion = new(0, 21, 0);

    public static bool KnowsChildren(DeviceRow dev) => Version.TryParse(dev.AgentVersion, out var v) && v >= ChildrenAgentVersion;

    /// <summary>Rules that this PC's agent follows only in part, because it is too old for "and any program it starts".</summary>
    public List<ProgramRule> PartlyFollowed(DeviceRow dev) =>
        KnowsChildren(dev) ? [] : store.GetRules(dev.Id).Where(r => r.AllowsChildren).ToList();

    /// <summary>For a change to the server's own settings that each PC acts on.</summary>
    public async Task PublishAllAsync(string reason, Action<Tx>? change = null)
    {
        var published = new List<(string Id, long Revision)>();
        await _lock.WaitAsync();
        try
        {
            using var tx = store.Begin();
            change?.Invoke(tx);
            foreach (var d in store.ListDevices(tx)) published.Add((d.Id, PublishIn(tx, d.Id, reason)));
            tx.Commit();
        }
        finally { _lock.Release(); }
        await AnnounceAsync(published, reason);
    }

    // ------------------------------------------------------------------ the server's own settings

    public const string TimeZoneSetting = "family_time_zone";
    public const string HostnameSetting = "server_hostname";
    public const string OnboardingSetting = "onboarding_done";

    /// <summary>IANA ID: the parent's choice, else the server machine's time zone.</summary>
    public string FamilyTimeZone(Tx? tx = null) => store.GetSetting(TimeZoneSetting, tx) ?? ServerTimeZone();

    /// <summary>For notifications: "9:00 PM", "tomorrow 6:00 AM", or "Tue 9:00 PM".</summary>
    public string FamilyTime(DateTimeOffset t)
    {
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(FamilyTimeZone(), out var z) ? z : TimeZoneInfo.Utc;
        var local = TimeZoneInfo.ConvertTime(t, zone);
        var today = TimeZoneInfo.ConvertTime(Now, zone).Date;
        var en = System.Globalization.CultureInfo.InvariantCulture;
        var day = local.Date == today ? "" : local.Date == today.AddDays(1) ? "tomorrow " : local.ToString("ddd ", en);
        return day + local.ToString("h:mm tt", en);
    }

    /// <summary>As an IANA ID. UTC when it cannot be named.</summary>
    public static string ServerTimeZone()
    {
        var id = TimeZoneInfo.Local.Id;
        if ((id is "" or "Local") && File.Exists("/etc/timezone"))
            try { id = File.ReadAllText("/etc/timezone").Trim(); } catch (IOException) { }
        if (!IsIanaZone(id) && TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana)) id = iana;
        return IsIanaZone(id) ? id : "UTC";
    }

    /// <summary>For example "America/Chicago" or "UTC".</summary>
    public static bool IsIanaZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64 || !(id.Contains('/') || id is "UTC" or "Etc/UTC")) return false;
        try { TimeZoneInfo.FindSystemTimeZoneById(id); return true; }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { return false; }
    }

    /// <summary>"host" or "host:port", or null.</summary>
    public string? Hostname(Tx? tx = null) => store.GetSetting(HostnameSetting, tx);

    /// <summary>The parent's server name, with this server's port unless it names one.</summary>
    public string? ServerAddress(Tx? tx = null) => Hostname(tx) is { } host ? WithPort(host, options.Port) : null;

    /// <summary>"name" -> "name:9000". "name:443" and "[::1]:9000" stay as they are.</summary>
    public static string WithPort(string host, int port) =>
        host.EndsWith(']') || !host.Contains(':') ? $"{host}:{port}" : host;

    /// <summary>"name:443" -> "name", "[::1]:9000" -> "::1". "name" stays.</summary>
    public static string HostOf(string address) =>
        address.StartsWith('[') && address.IndexOf(']') is var end and > 0 ? address[1..end]
        : address.LastIndexOf(':') is var c and > 0 && !address[..c].Contains(':') ? address[..c] : address;

    public FamilySettings FamilyFor(DeviceRow dev, Tx? tx = null) => new()
    {
        ServerAddress = ServerAddress(tx),
        TimeZone = FamilyTimeZone(tx),
        FixTimeZoneAt = dev.TimeZoneFix,
        UnlockPasswordHash = store.GetSetting(UnlockPasswordSetting, tx),
    };

    // ------------------------------------------------------------------ Firefox

    /// <summary>The PC (or, with synced settings, the family) has the Safety rules.</summary>
    public bool BlocksOtherBrowsers(string? deviceId, Tx? tx = null) => store.GetRules(deviceId, tx).Any(r => r.Source == RuleSource.Safety);

    /// <summary>On adds the missing rules. Off deletes them all. Returns whether anything changed.</summary>
    bool SetOtherBrowsersBlocked(string? deviceId, bool on, Tx tx)
    {
        var rules = store.GetRules(deviceId, tx);
        if (!on)
        {
            var safety = rules.Where(r => r.Source == RuleSource.Safety).ToList();
            foreach (var r in safety) store.DeleteRule(deviceId, r.Id!, tx);
            return safety.Count > 0;
        }
        var have = rules.Select(r => r.MatchKey).ToHashSet();
        var add = SafetyDefaults.Rules().Where(r => !have.Contains(r.MatchKey)).ToList();
        store.AddRules(deviceId, add, Now, tx);
        return add.Count > 0;
    }

    /// <summary>
    /// The PC installs Firefox once it gets this. Firefox is allowed (<see cref="SafetyDefaults.FirefoxRule"/>), and
    /// "Block non-Firefox browsers" is turned on, which the PC applies once Firefox is there.
    /// </summary>
    public void AskForFirefox(string deviceId, Tx tx)
    {
        store.SetInstallFirefox(deviceId, Now, tx);
        var firefox = SafetyDefaults.FirefoxRule();
        if (!store.GetRules(deviceId, tx).Any(r => r.MatchKey == firefox.MatchKey)) store.AddRules(deviceId, [firefox], Now, tx);
        SetOtherBrowsersBlocked(deviceId, true, tx);
    }

    public Task<long> InstallFirefoxAsync(string deviceId)
    {
        var dev = Device(deviceId);
        if (dev.Status?.FirefoxInstalling == true) throw AdminException.Conflict($"KidsCtrl is installing Firefox on {dev.Name} already.");
        return PublishAsync(deviceId, "Install Firefox, and block the other browsers once it is there", tx => AskForFirefox(deviceId, tx));
    }

    /// <summary>The PC sets Windows' time zone to the family's when it gets this revision.</summary>
    public Task<long> FixTimeZoneAsync(string deviceId) =>
        PublishAsync(deviceId, $"Set Windows' time zone to {FamilyTimeZone()}", tx => store.SetTimeZoneFix(deviceId, Now, tx));

    // ------------------------------------------------------------------ downtime

    public const string UnlockPasswordSetting = "unlock_password";

    /// <summary>The schedule, the parent's unlock and the family's unlock password.</summary>
    public DowntimeSettings? DowntimeFor(DeviceRow dev, Tx? tx = null)
    {
        if (dev.Downtime is null) return null;
        var d = Schedule(dev.Downtime, tx);
        d.UnlockedUntil = dev.Unlock?.Until;
        d.UnlockNote = dev.Unlock?.Until is null ? null : dev.Unlock.Note;
        d.GrantsRevokedAt = dev.Unlock?.RevokedAt;
        d.LockFrom = dev.Unlock?.LockFrom;
        d.LockUntil = dev.Unlock?.LockFrom is null ? null : dev.Unlock.LockUntil;
        d.UnlockPasswordHash = store.GetSetting(UnlockPasswordSetting, tx);
        return d;
    }

    /// <summary>The first agent version that locks when a parent says so.</summary>
    public static readonly Version LockAgentVersion = new(0, 15, 0);

    public static bool LockSupported(DeviceRow dev) => Version.TryParse(dev.AgentVersion, out var v) && v >= LockAgentVersion;

    /// <summary>
    /// What the PC reports while connected (it knows about password unlocks), otherwise worked out from the schedule.
    /// </summary>
    public (DowntimeState? State, bool FromPc) DowntimeNow(DeviceRow dev)
    {
        var settings = DowntimeFor(dev);
        if (settings is null) return (null, false);
        if (hub.IsOnline(dev.Id) && dev.Status?.Downtime is { } reported && dev.AppliedRevision >= store.LatestRevision(dev.Id))
            return (reported, true);
        return (DowntimeRules.Evaluate(settings, Now, TimeZoneInfo.Utc), false);
    }

    /// <summary>On the schedule's clock, for change descriptions: "16:15".</summary>
    public string PcTime(DeviceRow dev, DateTimeOffset t)
    {
        var zone = dev.Downtime is { } d ? DowntimeRules.Zone(Schedule(d), TimeZoneInfo.Utc) : TimeZoneInfo.Utc;
        var local = TimeZoneInfo.ConvertTime(t, zone);
        var day = local.Date == TimeZoneInfo.ConvertTime(Now, zone).Date ? "" : local.ToString("ddd ", System.Globalization.CultureInfo.InvariantCulture);
        return day + local.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) + (zone == TimeZoneInfo.Utc ? " UTC" : "");
    }

    public async Task<long> UnlockAsync(string id, DateTimeOffset until, string? note)
    {
        var dev = Device(id);
        if (dev.Downtime is not { Enabled: true }) throw AdminException.Conflict("Downtime is off on this PC, so there is nothing to unlock.");
        var unlock = (dev.Unlock ?? new()).WithUnlock(until, note, null);
        return await PublishAsync(id, $"Unlocked until {PcTime(dev, until)}" + (note is null ? "" : $": {note}"), tx => store.SetUnlock(id, unlock, tx));
    }

    /// <summary>
    /// A parent's Lock: the PC locks at <paramref name="from"/> whatever the schedule says, until the downtime then ends,
    /// or else the next one (none within a week: until a parent ends it). Every unlock that runs then ends when the lock
    /// starts. A new lock replaces one that has not started yet.
    /// </summary>
    public async Task<long> LockAsync(string id, DateTimeOffset from)
    {
        var dev = Device(id);
        if (dev.Downtime is not { Enabled: true }) throw AdminException.Conflict("Downtime is off. Turn it on first.");
        if (!LockSupported(dev))
            throw AdminException.Conflict($"{dev.Name} runs KidsCtrl {dev.AgentVersion ?? "(unknown)"}. Locking it needs {LockAgentVersion} or later.");
        var now = Now;
        if (from < now) from = now;
        var until = DowntimeRules.LockEnd(Schedule(dev.Downtime), from, TimeZoneInfo.Utc);
        var old = dev.Unlock ?? new();
        bool replacesComing = old.LockFrom > now;
        var unlock = new DowntimeUnlock
        {
            Until = old.Until > from ? from : old.Until,
            Note = old.Note, RequestId = old.RequestId,
            RevokedAt = from,
            LockFrom = from, LockUntil = until,
            UntilBeforeLock = replacesComing ? old.UntilBeforeLock : old.Until,
            RevokedBeforeLock = replacesComing ? old.RevokedBeforeLock : old.RevokedAt,
        };
        var start = from - now < TimeSpan.FromSeconds(30) ? "Locked now" : $"Locks at {PcTime(dev, from)}";
        return await PublishAsync(id, start + (until is { } u ? $" until {PcTime(dev, u)}" : " until a parent ends the lock"), tx => store.SetUnlock(id, unlock, tx));
    }

    /// <summary>
    /// A lock that has not started is cancelled. A running lock ends now, and the unlocks it ended stay ended.
    /// </summary>
    public async Task<long> EndLockAsync(string id)
    {
        var dev = Device(id);
        var now = Now;
        if (dev.Unlock is not { LockFrom: { } from } old || old.LockUntil <= now) throw AdminException.Conflict("This PC isn't locked by a parent.");
        bool coming = from > now;
        var unlock = new DowntimeUnlock
        {
            Until = coming ? old.UntilBeforeLock : old.Until,
            Note = old.Note, RequestId = old.RequestId,
            RevokedAt = coming ? old.RevokedBeforeLock : old.RevokedAt,
        };
        return await PublishAsync(id, coming ? "Lock cancelled" : "Lock ended", tx => store.SetUnlock(id, unlock, tx));
    }

    /// <summary>Null removes it. Sent to every PC.</summary>
    public async Task<int> SetUnlockPasswordAsync(string? password)
    {
        if (password is null) store.DeleteSetting(UnlockPasswordSetting);
        else store.SetSetting(UnlockPasswordSetting, PasswordHash.Create(AdminValidation.UnlockPassword(password)));
        // Every PC: the downtime screen and the YouTube extension's "allow it now" both use it.
        int n = store.ListDevices().Count;
        await PublishAllAsync(password is null ? "Removed the unlock password" : "Changed the unlock password");
        return n;
    }

    async Task<long> ApproveUnlockAsync(RequestRow req, DateTimeOffset until, string? message)
    {
        var dev = Device(req.DeviceId);
        var unlock = (dev.Unlock ?? new()).WithUnlock(until, message, req.Id);
        var decision = KcJson.Serialize(new StoredDecision("approve", Until: until));
        long revision;
        try
        {
            revision = await PublishAsync(dev.Id, $"Unlocked until {PcTime(dev, until)}: {req.Request.UserName ?? "the child"} asked",
                tx => store.SetUnlock(dev.Id, unlock, tx),
                (tx, rev) => { if (!store.DecideRequest(req.Id, RequestStatus.Approved, decision, rev, message, Now, tx)) throw new AlreadyDecidedException(); });
        }
        catch (AlreadyDecidedException) { throw AdminException.Conflict("This request was already answered."); }
        await hub.SendAsync(dev.Id, new WsMessage { Type = WsMessage.RequestDecided, RequestId = req.AgentId, RequestStatus = RequestStatus.Approved, Revision = revision, Message = message });
        return revision;
    }

    /// <summary>
    /// The video goes on the allowed list, or the channel on the allowed list (allowlist mode) or off the blocked list
    /// (blocklist mode). <paramref name="onPc"/>: a parent already allowed it on the PC with the unlock password.
    /// </summary>
    public async Task<DecisionOutcome> ApproveYouTubeAsync(RequestRow req, string scope, string? message, bool onPc = false)
    {
        var ask = req.Request.YouTube ?? throw AdminException.BadRequest("This request names no video.");
        scope = scope == YouTubeAsk.ScopeChannel ? YouTubeAsk.ScopeChannel : YouTubeAsk.ScopeVideo;
        if (scope == YouTubeAsk.ScopeChannel && ask.ChannelKey is null)
            throw AdminException.Conflict("The video's channel isn't known, so only the video can be allowed.");
        var dev = Device(req.DeviceId);
        var decision = KcJson.Serialize(new StoredDecision("approve", Scope: scope, OnPc: onPc));
        var probe = KcJson.Deserialize<YouTubeSettings>(KcJson.Serialize(dev.YouTube))!;
        var what = ask.AllowIn(probe, scope);
        long? revision = null;
        try
        {
            if (what is null)
            {
                // Already allowed (or channel rules are off): nothing to send, only the answer.
                if (!store.DecideRequest(req.Id, RequestStatus.Approved, decision, null, message, Now)) throw new AlreadyDecidedException();
            }
            else
                revision = await PublishAsync(dev.Id, $"YouTube: {what} ({(onPc ? "with the unlock password on the PC" : (req.Request.UserName ?? "the child") + " asked")})",
                    tx =>
                    {
                        var fresh = store.GetDevice(dev.Id, tx)!;
                        ask.AllowIn(fresh.YouTube, scope);
                        store.SaveDeviceSettings(fresh, tx);
                    },
                    (tx, rev) => { if (!store.DecideRequest(req.Id, RequestStatus.Approved, decision, rev, message, Now, tx)) throw new AlreadyDecidedException(); });
        }
        catch (AlreadyDecidedException) { throw AdminException.Conflict("This request was already answered."); }
        await hub.SendAsync(dev.Id, new WsMessage
        {
            Type = WsMessage.RequestDecided, RequestId = req.AgentId, RequestStatus = RequestStatus.Approved, Revision = revision, Message = message, Scope = scope,
        });
        return new DecisionOutcome(RequestStatus.Approved, revision);
    }

    /// <summary>
    /// The PC's rules, evaluated as if a child started the program. Like the PC, it leaves out "Block non-Firefox
    /// browsers" while the PC says that Firefox is not installed.
    /// </summary>
    public ProgramMatcher ChildMatcher(DeviceRow dev, IEnumerable<ProgramRule>? rules = null) =>
        new(new ProgramSettings
            {
                AllUsers = true, DefaultAction = dev.DefaultAction,
                Rules = (rules ?? store.GetRules(dev.Id)).Where(r => r.Source != RuleSource.Safety || dev.Status?.FirefoxInstalled != false).ToList(),
                Utilities = BuiltInRules.Current.EffectiveUtilities(dev.Utilities),
            },
            new MatcherOptions { OwnPaths = [InitialPolicyBuilder.KidsCtrlFolder], WindowsPackages = dev.WindowsPackages });

    /// <param name="startedBy">The parent process, when known (a request), so that rules on it can match.</param>
    public Decision Evaluate(ProgramMatcher m, InventoryItem item, InventoryItem? startedBy = null)
    {
        var facts = item.ToProgramFacts(PolicyDefaults.ChildPlaceholderSid);
        if (startedBy != null)
            facts.Ancestors = new(() => [new ProgramAncestor(startedBy.ToProgramFacts(PolicyDefaults.ChildPlaceholderSid), new Lazy<FileFacts>(startedBy.ToFileFacts))]);
        var d = m.Evaluate(facts, item.ToFileFacts);
        // Only the PC knows a listed program's parent process: the PC tagged the rule that allowed it, and nothing else decides it here.
        return d.Level == DecisionLevel.Default && item.StartedByRuleId is { } id && m.Rule(id) is { AllowsChildren: true } r
            ? new(false, r, $"allowed by {r} when it last ran on the PC (its program started it)",
                DecisionLevel.Program, [new RuleMatch(r, "what started it, on the PC", Above: true)])
            : d;
    }

    /// <summary>
    /// Whether a program belongs on the parent's Programs list. What KidsCtrl's built-in policy decides is not listed
    /// (Windows parts, protected processes, KidsCtrl's own files, the built-in utilities), unless a parent's own rule
    /// decides it.
    /// </summary>
    public static bool ShownToParent(Decision d) =>
        d.Level is not (DecisionLevel.Protected or DecisionLevel.Own or DecisionLevel.BuiltIn or DecisionLevel.Utility)
        && d.Rule?.Source != RuleSource.Baseline;

    /// <summary>
    /// <see cref="ShownToParent(Decision)"/>, and not listed either when an allow rule decides what the built-in list
    /// allows anyway (a first scan's rule from before the list covered it, or a broad one such as "Microsoft.*"): the
    /// child gets the same. A block rule on it still lists it.
    /// </summary>
    public static bool ShownToParent(Decision d, ProgramMatcher m, InventoryItem item) =>
        ShownToParent(d) && !(d is { Block: false, Level: DecisionLevel.Program }
                              && m.BuiltInAllows(item.ToProgramFacts(PolicyDefaults.ChildPlaceholderSid), item.ToFileFacts));

    /// <summary>
    /// "New" means listed and decided by nothing but the default. Updates of a program that a rule decides, provisioned
    /// Store apps, and what an allowed installer installed (<see cref="InventoryItem.InstallId"/>) are not new.
    /// </summary>
    public static bool IsNewForParent(Decision d, InventoryItem item) => ShownToParent(d) && d.Level == DecisionLevel.Default && item.InstallId is null;

    /// <summary>What to tell a parent whose rule cannot change a program's fate because KidsCtrl itself decides it.</summary>
    static string? DecidedByKidsCtrl(IEnumerable<Decision> decisions) =>
        decisions.FirstOrDefault(d => d.Level is DecisionLevel.Utility) is { } u
            ? $"{u.BuiltIn} is blocked by the Built-in utilities setting. To allow it, uncheck it under PC settings › Built-in utilities."
        : decisions.Any(d => d.Level is DecisionLevel.Protected or DecisionLevel.Own)
            ? "This program keeps Windows or KidsCtrl running, so it is never closed."
        : null;

    /// <summary>
    /// Stores an inventory report. The first full report also creates the initial policy (<see cref="InitialPolicyBuilder"/>).
    /// </summary>
    public async Task<(int NewPrograms, long? Revision, List<InventoryItem> Shown, List<InventoryItem> Arrived)> ApplyInventoryAsync(DeviceRow dev, InventoryReport report)
    {
        string? reason = null;
        int added = 0;
        long? revision = null;
        var shownAsNew = new List<InventoryItem>();   // the parent's "new programs" (for the notification)
        var arrived = new List<InventoryItem>();      // every program new since the first scan that the Programs list shows
        void Change(Tx tx)
        {
            if (report.WindowsPackages != null) store.SetWindowsPackages(dev.Id, report.WindowsPackages, tx);
            var fresh = store.GetDevice(dev.Id, tx)!;
            bool childrenChanged = report.Users != null && store.SyncUsers(dev.Id, report.Users, tx);
            Func<InventoryItem, bool>? showAsNew = null;
            shownAsNew.Clear();
            arrived.Clear();
            if (fresh.InitialPolicy)
            {
                var matcher = ChildMatcher(fresh, store.GetRules(dev.Id, tx));
                showAsNew = item =>
                {
                    var decision = Evaluate(matcher, item);
                    if (ShownToParent(decision, matcher, item)) arrived.Add(item);
                    bool shown = IsNewForParent(decision, item);
                    if (shown) shownAsNew.Add(item);
                    return shown;
                };
            }
            added = store.ApplyInventory(dev.Id, report, Now, showAsNew, tx);
            // Programs listed as new that something decides by now (a rule from this report's install, or provisioned
            // Store apps the PC just reported) are not new any more.
            if (fresh.InitialPolicy) ClearDecidedNew(fresh, tx);
            store.SetDeviceInventoryInfo(dev.Id, report.Os, report.Browsers, report.Full ? report.ScannedAt : null, tx);
            if (!fresh.InitialPolicy && report.Full)
            {
                // The stored IsChild choice, so that a child on an administrator account gets their own programs allowed too.
                var users = store.GetUsers(dev.Id, tx).Select(u => new DeviceUser { Sid = u.Sid, Name = u.Name, IsAdmin = u.IsAdmin, Disabled = u.Disabled, IsChild = u.IsChild });
                var (toAdd, kept) = JoinRules(fresh, report.Programs, users, tx);
                store.AddRules(dev.Id, toAdd, Now, tx);
                foreach (var (rule, why) in kept)
                {
                    store.AddRules(dev.Id, [rule], Now, tx);
                    store.SetRuleKept(rule.Id!, why, tx);
                }
                var safety = AddSafetyDefaults(fresh, tx);
                fresh.InitialPolicy = true;
                store.SaveDeviceSettings(fresh, tx);
                reason = $"Initial policy from the first scan: {toAdd.Count} rules for {report.Programs.Count} programs (audit mode)" +
                         (safety > 0 ? $", and {safety} safety defaults (other browsers blocked)" : "") +
                         (kept.Count > 0 ? $"; {kept.Count} block rule{(kept.Count == 1 ? "" : "s")} added to keep what another PC had blocked" : "");
            }
            else if (childrenChanged) reason = "Accounts on the PC changed";
        }

        // Only publish when the policy content changes.
        using (var probe = store.Begin())
        {
            Change(probe);
            if (reason is null) { probe.Commit(); return (added, null, shownAsNew.ToList(), arrived.ToList()); }
        } // rolled back: redo inside the publishing transaction
        revision = await PublishAsync(dev.Id, reason!, Change);
        return (added, revision, shownAsNew.ToList(), arrived.ToList());
    }

    /// <summary>
    /// Adds the safety defaults a PC does not have yet. A PC gets each version's rules once, so a rule the parent deleted
    /// does not come back. Returns how many were added.
    /// </summary>
    int AddSafetyDefaults(DeviceRow dev, Tx tx)
    {
        if (dev.SafetyDefaults >= SafetyDefaults.Version) return 0;
        var existing = store.GetRules(dev.Id, tx).Select(r => r.MatchKey).ToHashSet();
        var toAdd = SafetyDefaults.Rules().Where(r => !existing.Contains(r.MatchKey)).ToList();
        store.AddRules(dev.Id, toAdd, Now, tx);
        store.SetSafetyDefaults(dev.Id, SafetyDefaults.Version, tx);
        dev.SafetyDefaults = SafetyDefaults.Version;
        return toAdd.Count;
    }

    /// <summary>
    /// Clears the "new" mark of programs that something other than the default now decides (<see cref="IsNewForParent"/>),
    /// and updates the PC's "new programs" notification to match.
    /// </summary>
    public int ClearDecidedNew(DeviceRow dev, Tx tx)
    {
        var matcher = ChildMatcher(dev, store.GetRules(dev.Id, tx));
        var decided = store.GetNewInventory(dev.Id, tx).Where(r => !IsNewForParent(Evaluate(matcher, r.Item), r.Item))
            .Select(r => r.Item.Path).ToList();
        return decided.Count == 0 ? 0 : store.MarkProgramsSeen(dev.Id, decided, tx);
    }

    /// <summary>
    /// An allowed install's report: its allow rules become <see cref="RuleSource.Installer"/> rules and replace those of
    /// an earlier report of the same install. The installer and what it installed stop counting as new. Returns the
    /// revision that carries them, and whether the install is new to the server.
    /// </summary>
    public async Task<(long? Revision, bool First)> ApplyInstallAsync(DeviceRow dev, InstallReport report)
    {
        var rules = report.Rules.Where(r => r.Action == RuleAction.Allow && r.IsSupported && r.IsProgramLevel)
            .Select(r => new ProgramRule
            {
                Action = RuleAction.Allow, Type = r.Type, Value = r.Type == RuleType.Conditions ? "" : r.Value.Trim(),
                Conditions = r.Type == RuleType.Conditions ? r.Conditions?.Clean() : null,
                Description = string.IsNullOrWhiteSpace(r.Description) ? $"What {report.Installer.FileName} installed" : r.Description,
                Source = RuleSource.Installer, InstallId = report.Id,
            })
            .Where(r => r.Type != RuleType.Conditions || RuleCheck.Check(r).All(i => i.Level != RuleIssue.Error))
            // Synced settings: what was installed into one account's profile is allowed in any account's.
            .Select(r => store.Synced() ? AnyAccount(r) : r)
            .DistinctBy(r => r.MatchKey).ToList();
        bool first = store.GetInstall(dev.Id, report.Id) is null;
        var before = store.GetRules(dev.Id).Where(r => r.InstallId == report.Id).Select(r => r.MatchKey).Order().ToList();
        bool same = before.SequenceEqual(rules.Select(r => r.MatchKey).Order());
        void Change(Tx tx)
        {
            store.SaveInstall(dev.Id, report, Now, tx);
            if (!same)
            {
                store.DeleteInstallRules(dev.Id, report.Id, tx);
                store.AddRules(dev.Id, rules, Now, tx);
            }
            store.MarkProgramsSeen(dev.Id, report.Programs.Append(report.Installer.Path), tx);
        }
        if (same)
        {
            using var tx = store.Begin();
            Change(tx);
            ClearDecidedNew(store.GetDevice(dev.Id, tx)!, tx);
            tx.Commit();
            return (store.LatestRevision(dev.Id), first);
        }
        var what = report.Folders.Count == 1 ? report.Folders[0] : $"{report.Folders.Count} folders";
        var revision = await PublishAsync(dev.Id, $"Allowed what {report.Installer.FileName} installed ({what})", Change,
            (tx, _) => ClearDecidedNew(store.GetDevice(dev.Id, tx)!, tx));
        return (revision, first);
    }

    /// <summary>
    /// At start: paired PCs whose first scan is done get this version's safety defaults in a new revision. PCs that wait
    /// for their first scan get them with the initial policy.
    /// </summary>
    public async Task EnsureSafetyDefaultsAsync()
    {
        foreach (var dev in store.ListDevices().Where(d => d.InitialPolicy && d.SafetyDefaults < SafetyDefaults.Version))
        {
            int added = 0;
            await PublishAsync(dev.Id, "Added KidsCtrl's safety defaults: every browser except Firefox is blocked",
                tx => added = AddSafetyDefaults(store.GetDevice(dev.Id, tx)!, tx));
            log.LogInformation("Device {Device}: {Count} safety default rules added", dev.Id, added);
            if (store.Synced()) break;   // one shared list: every PC has them now
        }
    }

    public sealed record DecisionResult(bool Ok, long? Revision, string? Error, List<ProgramRule>? BlockedBy);

    /// <summary>
    /// Adds an allow rule, after it checks that the program would really be allowed. If a more specific block rule still
    /// wins, the parent is told which one and can remove it.
    /// </summary>
    public async Task<DecisionResult> ApproveAsync(RequestRow req, ProgramRule rule, IReadOnlyCollection<string> removeRuleIds, string? message)
    {
        var dev = store.GetDevice(req.DeviceId) ?? throw new InvalidOperationException("device gone");
        var rules = store.GetRules(dev.Id).Where(r => r.Id is null || !removeRuleIds.Contains(r.Id)).Append(rule).ToList();
        var d = Evaluate(ChildMatcher(dev, rules), req.Request.Program, req.Request.StartedBy);
        if (d.Block)
        {
            var blockers = d.Rule != null ? new List<ProgramRule> { d.Rule } : new List<ProgramRule>();
            var why = DecidedByKidsCtrl([d]) ?? (d.ByDefault
                ? "The chosen rule doesn't match this program, so it stays blocked."
                : $"Another rule still blocks this program: {d.RuleText}.");
            return new DecisionResult(false, null, why, blockers);
        }

        var decision = KcJson.Serialize(new StoredDecision("approve", Rule: rule, Removed: removeRuleIds));
        long revision;
        try
        {
            revision = await PublishAsync(dev.Id, $"Approved request for {req.Request.Program.Title}",
                tx =>
                {
                    foreach (var id in removeRuleIds) store.DeleteRule(dev.Id, id, tx);
                    store.AddRules(dev.Id, [rule], Now, tx);
                    store.MarkProgramsSeen(dev.Id, [req.Request.Program.Path], tx);
                },
                // Someone answered it first (another tab or parent): undo everything, nothing is published.
                (tx, rev) => { if (!store.DecideRequest(req.Id, RequestStatus.Approved, decision, rev, message, Now, tx)) throw new AlreadyDecidedException(); });
        }
        catch (AlreadyDecidedException) { return new DecisionResult(false, null, "The request was already decided.", null); }
        await hub.SendAsync(dev.Id, new WsMessage { Type = WsMessage.RequestDecided, RequestId = req.AgentId, RequestStatus = RequestStatus.Approved, Revision = revision, Message = message });
        return new DecisionResult(true, revision, null, null);
    }

    sealed class AlreadyDecidedException : Exception;

    /// <summary>The request is recorded as answered until a time, without a rule.</summary>
    public bool RecordAllowedOnPc(RequestRow req, DateTimeOffset until)
    {
        var decision = KcJson.Serialize(new StoredDecision("approve", Temporary: true, Until: until, OnPc: true));
        return store.DecideRequest(req.Id, RequestStatus.Approved, decision, null, "Allowed on the PC with the parent password", Now);
    }

    public async Task<bool> DenyAsync(RequestRow req, string? message)
    {
        var decision = KcJson.Serialize(new StoredDecision("deny"));
        if (!store.DecideRequest(req.Id, RequestStatus.Denied, decision, null, message, Now)) return false;
        if (req.Request.IsProgram) store.MarkProgramsSeen(req.DeviceId, [req.Request.Program.Path]);
        await hub.SendAsync(req.DeviceId, new WsMessage { Type = WsMessage.RequestDecided, RequestId = req.AgentId, RequestStatus = RequestStatus.Denied, Message = message });
        return true;
    }

    // ------------------------------------------------------------------ the parent's changes (from the parent page)

    public DeviceRow Device(string id) => store.GetDevice(id) ?? throw AdminException.NotFound("PC");

    /// <summary>
    /// Returns the new policy revision, or null when no setting changed (a rename alone does not change the policy).
    /// With synced settings, the Websites, YouTube and Downtime sections change for every PC.
    /// </summary>
    public async Task<long?> ChangeSettingsAsync(string id, DevicePatch patch)
    {
        var d = Device(id);
        var changes = new List<string>();
        // Applied to the row as read again inside the transaction, so that a change to another section meanwhile is not lost.
        var apply = new List<Action<DeviceRow>>();
        if (patch.Name is { } name)
        {
            name = name.Trim();
            if (name.Length is 0 or > 100) throw AdminException.BadRequest("The name must be 1 to 100 characters.");
            apply.Add(f => f.Name = name);
        }
        if (patch.Mode is { } mode && mode != d.Mode) { apply.Add(f => f.Mode = mode); changes.Add($"mode {KcJson.EnumName(mode)}"); }
        if (patch.DefaultAction is { } da && da != d.DefaultAction)
        {
            if (da == RuleAction.Unknown) throw AdminException.BadRequest("defaultAction must be allow or block.");
            apply.Add(f => f.DefaultAction = da);
            changes.Add(da == RuleAction.Block ? "newly installed programs blocked" : "newly installed programs allowed");
        }
        if (patch.Logging is { } logging)
        {
            var level = LogLevels.Normalize(logging.MinLevel) ?? throw AdminException.BadRequest("minLevel must be info, warn or error.");
            var after = new LogSettings { Enabled = logging.Enabled, MinLevel = level };
            if (!after.SameAs(d.Logging ?? LogSettings.Default))
            {
                apply.Add(f => f.Logging = after);
                changes.Add(after.Enabled ? $"debugging log: {level} and above" : "debugging log off");
            }
        }
        if (patch.Utilities is { } utilities)
        {
            var before = BuiltInRules.Current.EffectiveUtilities(d.Utilities);
            var after = BuiltInRules.Current.EffectiveUtilities(AdminValidation.Utilities(d.Utilities, utilities));
            apply.Add(f => f.Utilities = AdminValidation.Utilities(f.Utilities, utilities));
            var changed = BuiltInRules.Current.Utilities.Where(u => before[u.Id] != after[u.Id])
                .Select(u => $"{u.Label} {(after[u.Id] ? "blocked" : "allowed")}").ToList();
            if (changed.Count > 0) changes.Add(string.Join(", ", changed));
        }
        var (web, youTube, downtime, limits) = SectionChanges(patch, d.Web, d.YouTube, d.Downtime, d.Limits, d.Status?.TimeZone, changes);
        var browsers = BrowsersChange(id, patch, changes);
        apply.Add(f =>
        {
            if (web != null) f.Web = web;
            if (youTube != null) f.YouTube = youTube;
            if (downtime != null) f.Downtime = downtime;
            if (limits != null) f.Limits = limits;
        });
        void Save(Tx tx)
        {
            var fresh = store.GetDevice(id, tx) ?? throw AdminException.NotFound("PC");
            foreach (var a in apply) a(fresh);
            store.SaveDeviceSettings(fresh, tx);
            if (browsers is { } on) SetOtherBrowsersBlocked(id, on, tx);
        }
        if (changes.Count == 0)
        {
            using var tx = store.Begin();
            Save(tx);
            tx.Commit();
            return null;
        }
        return await PublishAsync(id, "Changed " + string.Join(", ", changes), Save);
    }

    /// <summary>The new state of "Block non-Firefox browsers" if it changed, else null.</summary>
    bool? BrowsersChange(string? deviceId, DevicePatch patch, List<string> changes)
    {
        if (patch.BlockOtherBrowsers is not { } on || on == BlocksOtherBrowsers(deviceId)) return null;
        changes.Add(on ? "browsers other than Firefox blocked" : "browsers other than Firefox allowed");
        return on;
    }

    static bool SameCategories(WebSettings a, WebSettings b)
    {
        static bool Same(List<int> x, List<int> y) => x.Distinct().Order().SequenceEqual(y.Distinct().Order());
        return Same(a.BlockedCategories, b.BlockedCategories) && Same(a.AllowedCategories, b.AllowedCategories)
            && Same(a.AlwaysBlockedCategories, b.AlwaysBlockedCategories);
    }

    /// <summary>
    /// The page sends every section on Save. Only a section whose values differ is a change: it comes back (null = as it
    /// was) and is described on <paramref name="changes"/>.
    /// </summary>
    (WebSettings? Web, YouTubeSettings? YouTube, DowntimeSettings? Downtime, LimitSettings? Limits) SectionChanges(DevicePatch patch, WebSettings webNow,
        YouTubeSettings youTubeNow, DowntimeSettings? downtimeNow, LimitSettings? limitsNow, ZoneInfo? pcZone, List<string> changes)
    {
        LimitSettings? newLimits = null;
        if (patch.Limits is { } limits)
        {
            var after = AdminValidation.Limits(limits);
            if (KcJson.Serialize(after) != KcJson.Serialize(limitsNow?.CategoriesOnly() ?? new LimitSettings()))
            {
                newLimits = after;
                changes.Add(after.Categories.Count == 0 ? "time limits removed" : "time limits (" + string.Join(", ", after.Categories.Select(c => c.Name)) + ")");
            }
        }
        WebSettings? newWeb = null;
        YouTubeSettings? newYouTube = null;
        DowntimeSettings? newDowntime = null;
        if (patch.Web is { } web)
        {
            AdminValidation.Web(web);
            // Categories work only through Cloudflare. While it does not work they cannot change, and the PCs keep theirs.
            if (!SameCategories(web, webNow) && GatewaySync.Status(store) is { IsOn: false } cloudflare)
                throw AdminException.Conflict(GatewaySync.CategoriesOffMessage(cloudflare));
            if (KcJson.Serialize(web) != KcJson.Serialize(webNow)) { newWeb = web; changes.Add("web settings"); }
        }
        if (patch.YouTube is { } yt)
        {
            AdminValidation.YouTube(yt);
            if (KcJson.Serialize(yt) != KcJson.Serialize(youTubeNow)) { newYouTube = yt; changes.Add("YouTube settings"); }
        }
        // The YouTube extension turned on: allow youtube.com too, unless the website lists have a rule for it.
        if (newYouTube is { InstallExtension: true } && !youTubeNow.InstallExtension)
        {
            var webAfter = newWeb ?? KcJson.Deserialize<WebSettings>(KcJson.Serialize(webNow))!;
            if (webAfter.AllowUnlisted(YouTubeSettings.Site))
            {
                if (newWeb is null) changes.Add(YouTubeSettings.Site + " allowed for the YouTube extension");
                newWeb = webAfter;
            }
        }
        if (patch.Downtime is { } downtime)
        {
            var before = downtimeNow;
            var after = AdminValidation.Downtime(downtime, store.Synced() ? null : pcZone);
            // Synced settings: one schedule on the family's time zone, so it pins none of its own.
            if (store.Synced()) (after.TimeZone, after.TimeZoneIana, after.TimeZoneName) = (null, null, null);
            if (KcJson.Serialize(after) != KcJson.Serialize(before))
            {
                newDowntime = after;
                var week = DowntimeRules.Describe(after.Week);
                if (after.Enabled != (before?.Enabled ?? false)) changes.Add(after.Enabled ? $"downtime on (can use {week})" : "downtime off");
                else if (after.Enabled)
                {
                    if (KcJson.Serialize(after.Week) != KcJson.Serialize(before!.Week)) changes.Add($"downtime hours (can use {week})");
                    if (after.TimeZone != before.TimeZone || after.TimeZoneIana != before.TimeZoneIana)
                        changes.Add($"downtime time zone {after.TimeZoneName ?? after.TimeZone ?? after.TimeZoneIana}");
                }
                // A change while downtime is off still goes to the PC, so that it is ready.
                if (changes.Count == 0) changes.Add("downtime schedule (off)");
            }
        }
        return (newWeb, newYouTube, newDowntime, newLimits);
    }

    /// <summary>The parent's choice survives later scans.</summary>
    public async Task<long> SetChildAsync(string id, string sid, bool isChild)
    {
        Device(id);
        var user = store.GetUsers(id).FirstOrDefault(u => u.Sid.Equals(sid, StringComparison.OrdinalIgnoreCase))
                   ?? throw AdminException.NotFound("Account");
        return await PublishAsync(id, $"{user.Name} {(isChild ? "is now a child account" : "is no longer a child account")}",
            tx => store.SetChild(id, user.Sid, isChild, tx));
    }

    /// <summary>
    /// Adds a parent's rule. It replaces a rule on the same name, path, package or certificate. If another rule would
    /// still decide a listed program the other way, nothing changes and the 409 answer names that rule
    /// (<see cref="RuleBody.RemoveRuleIds"/>). <paramref name="id"/> null = the family's shared rules (synced settings).
    /// </summary>
    public async Task<RuleChange> AddRuleAsync(string? id, RuleBody body)
    {
        var pcs = PcsOf(id);
        var rule = AdminValidation.Rule(body);
        var rules = store.GetRules(id);
        var replaced = rules.Where(r => r.MatchKey == rule.MatchKey).ToList();
        var remove = replaced.Select(r => r.Id!).Concat(body.RemoveRuleIds ?? []).ToHashSet();
        var paths = body.ForPrograms ?? [];
        if (paths.Count > 0)
        {
            var after = rules.Where(r => !remove.Contains(r.Id!)).Append(rule).ToList();
            var blocking = rule.Action == RuleAction.Block;
            var others = pcs.SelectMany(pc =>
            {
                var matcher = ChildMatcher(pc, after);
                return paths.Select(p => store.GetInventoryItem(pc.Id, p)?.Item).OfType<InventoryItem>().Select(item => Evaluate(matcher, item));
            }).Where(d => d.Block != blocking).ToList();
            if (others.Count > 0)
            {
                var winners = others.Select(d => d.Rule).OfType<ProgramRule>().Where(r => r.Id != null).DistinctBy(r => r.Id).ToList();
                var why = winners.Count > 0 ? $"Another rule still {(blocking ? "allows" : "blocks")} this program: {string.Join("; ", winners)}."
                    : DecidedByKidsCtrl(others) ?? "This rule doesn't match the program, so it would change nothing.";
                throw AdminException.Conflict(why, new Dictionary<string, object?>
                {
                    ["blockedBy"] = winners.Select(b => new BlockerView(b.Id, b.ToString(), b.Description)).ToList(),
                });
            }
        }
        var reason = $"Added rule {rule}" + (replaced.Count > 0 ? $" (replacing {string.Join(", ", replaced)})" : "");
        var revision = await PublishForAsync(id, reason, tx =>
        {
            foreach (var ruleId in remove) store.DeleteRule(id, ruleId, tx);
            store.AddRules(id, [rule], Now, tx);
            if (paths.Count > 0) foreach (var pc in pcs) store.MarkProgramsSeen(pc.Id, paths, tx);
        });
        return new RuleChange(rule, revision);
    }

    public async Task<RuleChange> UpdateRuleAsync(string? id, string ruleId, RuleBody body)
    {
        PcsOf(id);
        var rule = store.GetRule(id, ruleId) ?? throw AdminException.NotFound("Rule");
        var changed = AdminValidation.Rule(body, rule.Source);
        changed.Id = rule.Id;
        var what = rule.ToString() == changed.ToString() && rule.IsMuted != changed.IsMuted
            ? $"{(changed.IsMuted ? "Muted" : "Unmuted")} notifications for rule {rule}" : $"Changed rule {rule} to {changed}";
        var revision = await PublishForAsync(id, what, tx =>
        {
            store.UpdateRule(id, changed, Now, tx);
            // Editing a block that was kept when a PC joined counts as a review.
            if (store.GetRuleOrigin(ruleId, tx)?.Kept is { ReviewedAt: null } kept)
            {
                kept.ReviewedAt = Now;
                store.SetRuleKept(ruleId, kept, tx);
            }
        });
        return new RuleChange(changed, revision);
    }

    // ------------------------------------------------------------------ the Allow/Block dialog and the rule builder

    /// <summary>The dialog's choices, each with how many programs on the PC it covers.</summary>
    /// <param name="startedBy">The parent process, when known (a request): everything it starts is a choice too.</param>
    /// <param name="current">Also offer the rule that decides the program the other way now (the Programs tab's dialog).</param>
    public ChoicesView Choices(string id, InventoryItem item, RuleAction action, InventoryItem? startedBy = null, bool current = false)
    {
        bool synced = store.Synced();
        // Synced settings: a rule covers every PC, so it is counted on all of them.
        var inventory = PcsOf(id).SelectMany(pc => store.GetInventory(pc.Id)).Select(r => r.Item).ToList();
        var choices = RuleChoicesFor(item, action, startedBy).Select(c => new ChoiceView(c.Kind, c.Label, c.Rule, c.Recommended, c.Warning,
            RuleText.Sentence(c.Rule), inventory.Count(i => Matches(c.Rule, i)))).ToList();
        // A program from an allowed install: the whole install as one choice (the recommended one for Block).
        if (InstallOf(id, item) is { } install && install.Folders.Count > 0)
        {
            var paths = install.Folders.Select(f => f.TrimEnd('\\') + "\\*").Append(install.Installer.Path)
                .Select(x => synced ? WinPath.AnyAccount(x) : x).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var signers = install.Rules.SelectMany(r => r.Conditions?.Signers ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var rule = new ProgramRule
            {
                Action = action, Type = RuleType.Conditions,
                Conditions = action == RuleAction.Block || signers.Count == 0 ? new RuleConditions { Paths = paths } : new RuleConditions { Paths = paths, Signers = signers },
                Description = $"{(action == RuleAction.Block ? "Block" : "Allow")} everything {install.Installer.FileName} installed ({install.Name ?? install.Installer.Title})",
            };
            bool block = action == RuleAction.Block;
            if (block) choices = choices.Select(c => c with { Recommended = false }).ToList();
            choices.Insert(0, new ChoiceView("install",
                $"Everything {install.Installer.FileName} installed{(block ? ", whoever signed it" : "")}: {string.Join(", ", install.Folders)}, and the installer",
                rule, block, null, RuleText.Sentence(rule), inventory.Count(i => Matches(rule, i))));
        }
        // Changing the rule that decides it now beats adding a second one, unless that rule covers other programs too.
        ChoiceView? now = null;
        if (current && Evaluate(ChildMatcher(Device(id)), item) is { Rule: { Id: not null } decides } d && d.Block != (action == RuleAction.Block))
        {
            var self = WinPath.AnyAccount(item.Path);
            var covered = inventory.Where(i => Matches(decides, i)).ToList();
            bool onlyThis = covered.All(i => string.Equals(WinPath.AnyAccount(i.Path), self, StringComparison.OrdinalIgnoreCase));
            now = new ChoiceView("current", (d.Block ? "Blocked" : "Allowed") + " now by this rule", decides, onlyThis, null, RuleText.Sentence(decides), covered.Count);
            if (onlyThis) choices = choices.Select(c => c with { Recommended = false }).ToList();
        }
        var facts = item.ToFileFacts();
        var app = AppFolders.Of(item.Path, item.PackageFamilyName, item.DisplayName);
        return new ChoicesView(choices,
            RuleSuggestions.For(item.ToProgramFacts(PolicyDefaults.ChildPlaceholderSid), facts)
                .Select(x => synced && x.Type == RuleType.Path ? x with { Value = WinPath.AnyAccount(x.Value) } : x).ToList(),
            RuleSuggestions.WhyNoPublisherRule(facts),
            new RuleProgramView(item.Path, item.Title, facts.Signer?.DisplayName, facts.IsSigned ? facts.Signer?.RuleValue() : null,
                facts.IsSigned ? facts.Issuer?.RuleValue() : null, item.PackageFamilyName, app.Folder, app.RuleFolder,
                WinPath.IsAdminOnlyFolder(item.Path), item.SignatureStatus), now);
    }

    /// <summary>The allowed install that brought the program, or the installer itself.</summary>
    InstallReport? InstallOf(string deviceId, InventoryItem item)
    {
        var installs = store.GetInstalls(deviceId);
        if (installs.Count == 0) return null;
        var d = Evaluate(ChildMatcher(Device(deviceId)), item);
        var id = d.Rule?.Source == RuleSource.Installer ? d.Rule.InstallId : item.InstallId;
        return installs.Select(i => i.Report).LastOrDefault(r => r.Id == id || id is null && string.Equals(r.Installer.Path, item.Path, StringComparison.OrdinalIgnoreCase));
    }

    static bool Matches(ProgramRule rule, InventoryItem item) =>
        rule.IsSupported && ProgramMatcher.Matches(rule, item.ToProgramFacts(PolicyDefaults.ChildPlaceholderSid), new Lazy<FileFacts>(item.ToFileFacts), out _);

    /// <summary>
    /// Checks a draft rule: the static problems (<see cref="RuleCheck"/>), how many programs it matches and changes, and
    /// where another rule or KidsCtrl itself would still decide otherwise. <paramref name="editing"/> is the rule it replaces.
    /// </summary>
    public RuleCheckView CheckRule(string? id, RuleBody body, string? editing)
    {
        var pcs = PcsOf(id);
        var rule = RuleChoices.Simplify(new ProgramRule
        {
            Action = body.Action, Type = body.Type, Value = (body.Value ?? "").Trim(), Source = RuleSource.Parent,
            Conditions = body.Type == RuleType.Conditions ? (body.Conditions ?? new RuleConditions()) : null, Description = body.Description,
            AllowChildren = body.AllowChildren == true ? true : null,
        });
        var issues = RuleCheck.Check(rule);
        int matches = 0, allowed = 0, blocked = 0, changes = 0;
        var examples = new List<RuleEffectView>();
        string? replaces = null;
        if (rule.IsSupported && !issues.Any(i => i.Level == RuleIssue.Error))
        {
            var rules = store.GetRules(id);
            var same = rules.Where(r => r.Id == editing || r.MatchKey == rule.MatchKey).ToList();
            if (same.FirstOrDefault(r => r.Id != editing) is { } dup) replaces = dup.ToString() + (dup.Description is { } d ? $" ({d})" : "");
            var rest = rules.Where(r => !same.Contains(r)).Append(rule).ToList();
            var lost = new Dictionary<string, int>();
            foreach (var pc in pcs)
            {
                var before = ChildMatcher(pc, rules);
                var after = ChildMatcher(pc, rest);
                foreach (var item in store.GetInventory(pc.Id).Select(r => r.Item))
                {
                    if (!Matches(rule, item)) continue;
                    matches++;
                    var now = Evaluate(before, item);
                    var then = Evaluate(after, item);
                    if (then.Block) blocked++; else allowed++;
                    if (now.Block != then.Block) changes++;
                    bool wins = then.Rule == rule || then.Block == (rule.Action == RuleAction.Block);
                    if (!wins)
                    {
                        var by = then.Level is DecisionLevel.Protected or DecisionLevel.Own ? "KidsCtrl (it keeps Windows and itself running)"
                            : then.Level == DecisionLevel.Utility ? "the Built-in utilities setting" : then.RuleText;
                        lost[by] = lost.GetValueOrDefault(by) + 1;
                    }
                    if ((now.Block != then.Block || !wins) && examples.Count < 8 || examples.Count < 3)
                        examples.Add(new RuleEffectView(item.Path, item.Title, now.Block, then.Block, then.Rule == rule ? "this rule" : ShortDecider(then),
                            pcs.Count > 1 ? pc.Name : null));
                }
            }
            foreach (var (by, n) in lost)
                issues.Add(new(RuleIssue.Warning, $"{n} of the programs it matches stay {(rule.Action == RuleAction.Allow ? "blocked" : "allowed")}: {by} decides them."));
            if (rule.AllowsChildren)
                issues.Add(new(RuleIssue.Info, "Only the PC knows what started a program, so what these programs start isn't counted here." +
                    (PcsOf(id).Where(pc => !KnowsChildren(pc)).Select(pc => pc.Name).ToList() is { Count: > 0 } old
                        ? $" Until KidsCtrl is updated to {ChildrenAgentVersion} on {string.Join(", ", old)}, only the programs themselves are allowed there." : "")));
            if (matches == 0)
                issues.Add(new(RuleIssue.Info, $"It matches no program on {(store.Synced() ? "your PCs" : "this PC")} right now. It still applies to programs installed later."));
            if (replaces != null) issues.Add(new(RuleIssue.Info, $"It replaces the rule {replaces}."));
        }
        return new RuleCheckView(issues, RuleText.Sentence(rule), rule, matches, allowed, blocked, changes, examples, replaces);
    }

    static string ShortDecider(Decision d) => d.Level switch
    {
        DecisionLevel.BuiltIn => "KidsCtrl's built-in rules (Windows)",
        DecisionLevel.Default => d.Block ? "the setting for newly installed programs" : "nothing (allowed)",
        DecisionLevel.Protected or DecisionLevel.Own => "KidsCtrl (always allowed)",
        DecisionLevel.Utility => "Built-in utilities setting",
        _ => d.RuleText,
    };

    public async Task<long> DeleteRuleAsync(string? id, string ruleId)
    {
        PcsOf(id);
        var rule = store.GetRule(id, ruleId) ?? throw AdminException.NotFound("Rule");
        return await PublishForAsync(id, $"Removed rule {rule}", tx => store.DeleteRule(id, ruleId, tx));
    }

    /// <summary>
    /// Approving adds an allow rule of the parent's choice. If a more specific rule would still block the program, nothing
    /// changes and the 409 answer names that rule.
    /// </summary>
    public async Task<DecisionOutcome> DecideAsync(string requestId, DecisionBody body)
    {
        var req = store.GetRequest(requestId) ?? throw AdminException.NotFound("Request");
        if (req.Status != RequestStatus.Pending) throw AdminException.Conflict("This request was already answered.");
        var message = AdminValidation.Message(body.Message);
        if (req.Request.IsYouTube)
        {
            switch (body.Decision.ToLowerInvariant())
            {
                case "deny":
                    if (!await DenyAsync(req, message)) throw AdminException.Conflict("This request was already answered.");
                    return new DecisionOutcome(RequestStatus.Denied);
                case "approve":
                    return await ApproveYouTubeAsync(req, body.Scope ?? req.Request.YouTube?.Scope ?? YouTubeAsk.ScopeVideo, message);
                default:
                    throw AdminException.BadRequest("decision must be approve or deny.");
            }
        }
        if (req.Request.IsTime)
        {
            switch (body.Decision.ToLowerInvariant())
            {
                case "deny":
                    if (!await DenyAsync(req, message)) throw AdminException.Conflict("This request was already answered.");
                    return new DecisionOutcome(RequestStatus.Denied);
                case "approve":
                    if (body.Minutes is not { } minutes || minutes is < 1 or > LimitRules.RestOfDay) throw AdminException.BadRequest("Say how many minutes to add (1 to 1440).");
                    return new DecisionOutcome(RequestStatus.Approved, await ApproveTimeAsync(req, minutes, message));
                default:
                    throw AdminException.BadRequest("decision must be approve or deny.");
            }
        }
        if (req.Request.IsUnlock)
        {
            switch (body.Decision.ToLowerInvariant())
            {
                case "deny":
                    if (!await DenyAsync(req, message)) throw AdminException.Conflict("This request was already answered.");
                    return new DecisionOutcome(RequestStatus.Denied);
                case "approve":
                    if (Device(req.DeviceId).Downtime is not { Enabled: true }) throw AdminException.Conflict("Downtime is off on this PC now, so there is nothing to unlock.");
                    var until = AdminValidation.UnlockUntil(body.Minutes, body.Until, Now);
                    return new DecisionOutcome(RequestStatus.Approved, await ApproveUnlockAsync(req, until, message));
                default:
                    throw AdminException.BadRequest("decision must be approve or deny.");
            }
        }
        switch (body.Decision.ToLowerInvariant())
        {
            case "deny":
                if (!await DenyAsync(req, message)) throw AdminException.Conflict("This request was already answered.");
                return new DecisionOutcome(RequestStatus.Denied);

            case "approve":
                var choice = body.Rule ?? new RuleBody { Type = body.RuleType, Value = body.RuleValue ?? "" };
                choice.Action = RuleAction.Allow;
                var p = req.Request.Program;
                var rule = AdminValidation.Rule(choice, RuleSource.Request);
                rule.Description = $"Allowed when {req.Request.UserName ?? "the child"} asked for {p.Title} ({p.Path})";
                var result = await ApproveAsync(req, rule, body.RemoveRuleIds ?? [], message);
                if (!result.Ok)
                    throw AdminException.Conflict(result.Error!, new Dictionary<string, object?>
                    {
                        ["blockedBy"] = result.BlockedBy?.Select(b => new BlockerView(b.Id, b.ToString(), b.Description)).ToList(),
                    });
                return new DecisionOutcome(RequestStatus.Approved, result.Revision, rule);

            default:
                throw AdminException.BadRequest("decision must be approve or deny.");
        }
    }
}

/// <summary>A parent's answer as stored with the request (decision_json). Only the fields that apply are written.</summary>
sealed record StoredDecision(string Decision, bool? Temporary = null, int? Minutes = null, DateTimeOffset? Until = null, string? Scope = null,
    bool? OnPc = null, ProgramRule? Rule = null, IReadOnlyCollection<string>? Removed = null);
